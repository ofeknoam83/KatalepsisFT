// Copied from Katalepsis Horizen.Ria/DependencyInjection.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Hosting;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace KatalepsisFT.Orbit;

/// <summary>
/// Registration of the RIA module. Called by the web service, the core worker and the jobs (<c>AddRiaPlatform</c>).
/// Only adds new service types; never replaces an existing registration. Each area registers its own services
/// in its own partial file (see Docs/RiaPlatform/design.md, "Ownership").
/// </summary>
public static partial class DependencyInjection
{
    public static IServiceCollection AddRiaPlatform(this IServiceCollection services, IConfiguration configuration)
    {
        RiaPlatformOptions options = RiaPlatformOptions.From(configuration);
        services.AddOptions<RiaPlatformOptions>().Configure(o => RiaPlatformOptions.Apply(configuration, o));

        // The web service registers the signed-in user before this call; every other host acts as the system.
        services.TryAddScoped<Host.IUserAccessor, Host.SystemUserAccessor>();
        services.AddSingleton<RiaRuntimeState>();
        // The same Postgres database as the rest of the system, through the data source the host has already registered.
        services.AddDbContext<RiaDbContext>((provider, builder) => RiaDbContext.Configure(builder, provider.GetRequiredService<NpgsqlDataSource>()));

        // Handlers of this assembly only. MediatR uses TryAdd for its core services, so the existing
        // registration (and its pipeline behaviours) is left as it is. Covered by RegistrationIsolationTests.
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(DependencyInjection).Assembly));

        AddEngine(services);
        AddIntegrationWallets(services);
        AddIntegrationMarketData(services);
        AddIntegrationVenues(services);
        AddExecution(services);
        AddFeatures(services);
        AddBacktests(services);

        if (options.Enabled && options.ApplyMigrationsOnStartup)
        {
            services.AddHostedService<RiaMigrationHostedService>();
        }

        return services;
    }

    static partial void AddEngine(IServiceCollection services);

    static partial void AddIntegrationWallets(IServiceCollection services);

    static partial void AddIntegrationMarketData(IServiceCollection services);

    static partial void AddIntegrationVenues(IServiceCollection services);

    static partial void AddExecution(IServiceCollection services);

    static partial void AddFeatures(IServiceCollection services);

    static partial void AddBacktests(IServiceCollection services);
}
