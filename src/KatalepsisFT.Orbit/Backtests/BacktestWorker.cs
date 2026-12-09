// Copied from Katalepsis Horizen.Ria/Backtests/BacktestWorker.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Hosting;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>
/// RiaExecutionWorker only. Every 15 s: claims the oldest Queued backtest (Queued → Running atomically), runs it, then looks for
/// the next one; one run at a time. With one sequential worker nothing is Running between polls, so a Running row found at a
/// poll was orphaned (a crash, or a Failed mark that could not be written) and is marked Failed.
/// Catches everything: a failing run or database never stops the host.
/// </summary>
public sealed class BacktestWorker(
    IServiceScopeFactory scopeFactory,
    RiaRuntimeState runtimeState,
    IOptions<RiaPlatformOptions> options,
    ILogger<BacktestWorker> logger
) : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    internal const string InterruptedError = "Interrupted by a worker restart; queue the backtest again.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "RIA backtest worker: poll failed; retrying in {Seconds} s.", PollInterval.TotalSeconds);
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One poll: recover interrupted runs (first time only), then drain the queue.</summary>
    internal async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        if (options.Value.ApplyMigrationsOnStartup && !runtimeState.DatabaseReady)
        {
            return;
        }

        await FailInterruptedRunsAsync(cancellationToken);

        while (!cancellationToken.IsCancellationRequested && await ProcessNextAsync(cancellationToken))
        {
            // Keep draining the queue.
        }
    }

    /// <returns>False when no Queued run was left.</returns>
    internal async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        int runId;
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            RiaDbContext db = scope.ServiceProvider.GetRequiredService<RiaDbContext>();
            int? next = await db
                .BacktestRuns.AsNoTracking()
                .Where(r => r.Status == BacktestStatus.Queued)
                .OrderBy(r => r.Id)
                .Select(r => (int?)r.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (next is null)
            {
                return false;
            }

            runId = next.Value;
            DateTime now = DateTime.UtcNow;
            int claimed = await db
                .BacktestRuns.Where(r => r.Id == runId && r.Status == BacktestStatus.Queued)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(r => r.Status, BacktestStatus.Running).SetProperty(r => r.StartedAt, (DateTime?)now),
                    cancellationToken
                );
            if (claimed == 0)
            {
                return true;
            }
        }

        try
        {
            using IServiceScope runScope = scopeFactory.CreateScope();
            IBacktestRunner runner = runScope.ServiceProvider.GetRequiredService<IBacktestRunner>();
            await runner.RunAsync(runId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RIA backtest worker: run {RunId} crashed.", runId);
            await MarkFailedAsync(runId, ex.Message);
        }

        return true;
    }

    private async Task FailInterruptedRunsAsync(CancellationToken cancellationToken)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        RiaDbContext db = scope.ServiceProvider.GetRequiredService<RiaDbContext>();
        DateTime now = DateTime.UtcNow;
        int count = await db
            .BacktestRuns.Where(r => r.Status == BacktestStatus.Running)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(r => r.Status, BacktestStatus.Failed)
                        .SetProperty(r => r.Error, InterruptedError)
                        .SetProperty(r => r.FinishedAt, (DateTime?)now),
                cancellationToken
            );
        if (count > 0)
        {
            logger.LogWarning("RIA backtest worker: {Count} interrupted run(s) marked Failed.", count);
        }
    }

    private async Task MarkFailedAsync(int runId, string error)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            RiaDbContext db = scope.ServiceProvider.GetRequiredService<RiaDbContext>();
            string message = error.Length <= 4000 ? error : error[..4000];
            DateTime now = DateTime.UtcNow;
            await db
                .BacktestRuns.Where(r => r.Id == runId && r.Status == BacktestStatus.Running)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(r => r.Status, BacktestStatus.Failed)
                            .SetProperty(r => r.Error, message)
                            .SetProperty(r => r.FinishedAt, (DateTime?)now),
                    CancellationToken.None
                );
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RIA backtest worker: could not mark run {RunId} as failed.", runId);
        }
    }
}
