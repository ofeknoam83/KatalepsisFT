// Copied from Katalepsis Horizen.Ria/Hosting/RiaHosting.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Hosting;

/// <summary>Process-wide state of the module (is its database ready?).</summary>
public sealed class RiaRuntimeState
{
    private volatile bool _databaseReady;
    private volatile string? _lastError;

    public bool DatabaseReady => _databaseReady;

    public string? LastError => _lastError;

    public void MarkReady() => _databaseReady = true;

    public void MarkFailed(string error)
    {
        _databaseReady = false;
        _lastError = error;
    }
}

/// <summary>
/// Applies RiaDbContext migrations (own history table) at startup. Never throws: a failure disables the module
/// (API answers 503) and is logged, so the host and every existing feature keep running.
/// </summary>
public sealed class RiaMigrationHostedService(
    IServiceProvider serviceProvider,
    RiaRuntimeState state,
    ILogger<RiaMigrationHostedService> logger
) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using IServiceScope scope = serviceProvider.CreateScope();
            RiaDbContext db = scope.ServiceProvider.GetRequiredService<RiaDbContext>();
            await db.Database.MigrateAsync(cancellationToken);
            state.MarkReady();
        }
        catch (Exception ex)
        {
            state.MarkFailed(ex.Message);
            logger.LogError(ex, "RIA platform: migrations failed; the module is disabled until the next start.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Applied to every RIA controller: 404 when the module is disabled, 503 when its database is not ready.
/// When migrations are disabled by configuration the database is assumed ready.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RiaEnabledAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        RiaPlatformOptions options = context.HttpContext.RequestServices.GetRequiredService<IOptions<RiaPlatformOptions>>().Value;
        if (!options.Enabled)
        {
            context.Result = new NotFoundResult();
            return;
        }

        RiaRuntimeState state = context.HttpContext.RequestServices.GetRequiredService<RiaRuntimeState>();
        if (options.ApplyMigrationsOnStartup && !state.DatabaseReady)
        {
            // The reason (connection string, SQL, host names) stays in the log.
            context.Result = new ObjectResult("RIA platform database is not ready; see the server log.") { StatusCode = 503 };
            return;
        }

        await next();
    }
}
