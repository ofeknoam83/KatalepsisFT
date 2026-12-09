using KatalepsisFT.Application.Alerts;
using KatalepsisFT.Application.Demo;
using KatalepsisFT.Application.Risk;
using KatalepsisFT.Application.Prices;
using KatalepsisFT.Infrastructure;
using KatalepsisFT.Infrastructure.MarketData;
using KatalepsisFT.Infrastructure.Health;
using KatalepsisFT.Persistence;
using KatalepsisFT.Persistence.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;

// One-shot commands, run by hand, by Render's pre-deploy step or by a cron job.
//   check    verifies that Postgres and Key Value answer
//   migrate  brings the database schema up to date, creates the roles and, when the system has no user, the first Admin
//   demo     loads daily prices, brings the demo fund up to the latest day with prices and evaluates its alert rules
//   deploy   migrate, then demo; run by Render before each deploy. A failure of the demo step does not stop the deploy.
//   reset-password <email>   gives that account a temporary password and prints it; for when nobody can sign in to do it
//   make-admin <email>       makes an existing account an administrator; for when only one administrator is left
//   approve-alone <email> [off]   lets that administrator approve their own trading requests, or with "off" takes it away
const string Usage = "Usage: KatalepsisFT.Jobs check | migrate | demo | deploy | reset-password <email> | make-admin <email> | approve-alone <email> [off]";
string command = args.Length > 0 ? args[0] : string.Empty;
if (command is not ("check" or "migrate" or "demo" or "deploy" or "reset-password" or "make-admin" or "approve-alone") || (command is "reset-password" or "make-admin" && args.Length != 2) || (command is "approve-alone" && !(args.Length == 2 || (args.Length == 3 && args[2] == "off"))))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

IConfiguration configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
ServiceCollection services = new();
services.AddLogging(logging => logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
(bool hasPostgres, bool _) = services.AddStores(configuration);

if (command == "check")
{
    await using ServiceProvider checkProvider = services.BuildServiceProvider();
    ReadinessProbe probe = new(new HeartbeatRegistry(), checkProvider.GetService<NpgsqlDataSource>(), checkProvider.GetService<IConnectionMultiplexer>());
    ReadinessReport report = await probe.CheckAsync(CancellationToken.None);
    Console.WriteLine($"Postgres: {report.Postgres}");
    Console.WriteLine($"Key Value: {report.KeyValue}");
    return report.Postgres == ReadinessReport.Ok && report.KeyValue == ReadinessReport.Ok ? 0 : 1;
}

if (!hasPostgres)
{
    Console.Error.WriteLine($"{KatalepsisFT.Infrastructure.DependencyInjection.PostgresUrlKey} is not set; there is no database to migrate.");
    return 2;
}

services.AddPersistence();
services.AddFtIdentityCore();
services.AddScoped<InitialAdminSeeder>();
services.AddScoped<PasswordRecovery>();
services.AddMarketData();
services.AddScoped<PriceBackfillService>();
services.AddScoped<DemoFundSeeder>();
services.AddScoped<RiskService>();
services.AddScoped<KatalepsisFT.Application.Risk.VenueExposureService>();
services.AddScoped<AlertEvaluator>();
services.AddScoped<KatalepsisFT.Application.Live.IntradayService>();
services.AddSingleton(TimeProvider.System);
KatalepsisFT.Orbit.DependencyInjection.AddRiaPlatform(services, configuration);
// Every service is checked when the job starts, whatever the job: a registration that is missing must stop the
// build's own run of this program, not the release it would otherwise break half way through.
await using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
await using AsyncServiceScope scope = provider.CreateAsyncScope();

if (command == "reset-password")
{
    string? temporary = await scope.ServiceProvider.GetRequiredService<PasswordRecovery>().ResetAsync(args[1], CancellationToken.None);
    Console.WriteLine(temporary is null ? "There is no account with that email." : $"Temporary password: {temporary}  It must be changed at the next sign-in.");
    return temporary is null ? 1 : 0;
}

if (command == "approve-alone")
{
    bool allow = args.Length < 3;
    string? refused = await scope.ServiceProvider.GetRequiredService<PasswordRecovery>().SetApprovesAloneAsync(args[1], allow, CancellationToken.None);
    Console.WriteLine(refused ?? (allow ? "That administrator can now approve their own trading requests. It takes effect at once." : "That account needs a second administrator again."));
    return refused is null ? 0 : 1;
}

if (command == "make-admin")
{
    bool made = await scope.ServiceProvider.GetRequiredService<PasswordRecovery>().MakeAdminAsync(args[1], CancellationToken.None);
    Console.WriteLine(made ? "That account is now an administrator." : "There is no account with that email. Add the person on the Users page first, as a Viewer.");
    return made ? 0 : 1;
}

if (command == "demo")
{
    await RunDemoAsync(scope.ServiceProvider);
    return 0;
}

FtDbContext database = scope.ServiceProvider.GetRequiredService<FtDbContext>();
List<string> pending = (await database.Database.GetPendingMigrationsAsync()).ToList();
await database.Database.MigrateAsync();
Console.WriteLine(pending.Count == 0 ? "Schema already up to date." : $"Applied {pending.Count} migration(s): {string.Join(", ", pending)}");

InitialAdminSeeder seeder = scope.ServiceProvider.GetRequiredService<InitialAdminSeeder>();
await seeder.EnsureRolesAsync();
InitialAdminOutcome outcome = await seeder.EnsureInitialAdminAsync(configuration["INITIAL_ADMIN_EMAIL"], configuration["INITIAL_ADMIN_PASSWORD"], CancellationToken.None);
Console.WriteLine(outcome switch
{
    InitialAdminOutcome.Created => "Created the first Admin account. It must change its password at first sign-in.",
    InitialAdminOutcome.UsersAlreadyExist => "Accounts already exist; no account was created.",
    _ => "No account exists and INITIAL_ADMIN_EMAIL / INITIAL_ADMIN_PASSWORD are not both set; no account was created.",
});

await RunOrbitAsync(scope.ServiceProvider, configuration);

if (command == "deploy")
{
    try
    {
        await RunDemoAsync(scope.ServiceProvider);
    }
    catch (Exception e) when (e is MarketDataUnavailableException or HttpRequestException or TaskCanceledException)
    {
        // The price feed being down must not block a release; the next run catches up.
        Console.WriteLine($"Demo fund not updated: {e.Message}");
    }
}

return 0;

// Orbit keeps its own tables and migration history. With ORBIT_ENABLED off nothing is touched. A failure here is
// reported and does not stop the release: Orbit then answers with errors while everything else runs.
static async Task RunOrbitAsync(IServiceProvider services, IConfiguration configuration)
{
    if (!KatalepsisFT.Orbit.RiaPlatformOptions.From(configuration).Enabled)
    {
        return;
    }

    try
    {
        KatalepsisFT.Orbit.Persistence.RiaDbContext orbit = services.GetRequiredService<KatalepsisFT.Orbit.Persistence.RiaDbContext>();
        List<string> pending = (await orbit.Database.GetPendingMigrationsAsync()).ToList();
        await orbit.Database.MigrateAsync();
        Console.WriteLine(pending.Count == 0 ? "Orbit: schema already up to date." : $"Orbit: applied {pending.Count} migration(s): {string.Join(", ", pending)}");
        KatalepsisFT.Orbit.Features.Common.DemoResultDto seeded = await services.GetRequiredService<KatalepsisFT.Orbit.Demo.DemoSeeder>().SeedAsync(DateTime.UtcNow.Date, 0, CancellationToken.None);
        Console.WriteLine($"Orbit: example data holds {seeded.Firms} firm(s), {seeded.Accounts} account(s) and {seeded.Models} model(s).");
    }
    catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
    {
        // Whatever it was. Orbit is one part of the system and a release of the rest must not wait for it.
        Console.WriteLine($"Orbit: not brought up to date: {e.GetType().Name}: {e.Message}");
    }
}

static async Task RunDemoAsync(IServiceProvider services)
{
    DemoFundSeeder seeder = services.GetRequiredService<DemoFundSeeder>();
    await seeder.EnsureAssetsAsync(CancellationToken.None);
    PriceBackfillResult prices = await services.GetRequiredService<PriceBackfillService>().RunAsync(DemoFundDefinition.HistoryStart, CancellationToken.None);
    Console.WriteLine($"Prices: {prices.BarsAdded} daily bars added." + (prices.AssetsWithoutData.Count > 0 ? $" No data for {string.Join(", ", prices.AssetsWithoutData)}." : string.Empty));
    DemoSeedResult demo = await seeder.EnsureFundAsync(CancellationToken.None);
    Console.WriteLine(demo.WaitingFor is not null
        ? $"Demo fund: waiting for {demo.WaitingFor}."
        : $"Demo fund: {(demo.FundCreated ? "created, " : string.Empty)}{demo.DaysAdded} day(s) and {demo.PositionRowsAdded} position rows added.");
    int pruned = await services.GetRequiredService<KatalepsisFT.Application.Live.IntradayService>().PruneAsync(CancellationToken.None);
    if (pruned > 0)
    {
        Console.WriteLine($"Intraday samples: {pruned} removed (older than 90 days, or thinned to one per five minutes after a day).");
    }

    if (demo.WaitingFor is null)
    {
        FtDbContext db = services.GetRequiredService<FtDbContext>();
        foreach (int fundId in await db.Funds.Select(f => f.Id).ToListAsync())
        {
            EvaluationResultDto alerts = await services.GetRequiredService<AlertEvaluator>().EvaluateAsync(fundId, CancellationToken.None);
            Console.WriteLine($"Alerts: {alerts.Raised} raised, {alerts.Recovered} recovered, {alerts.Active} active.");
        }
    }
}
