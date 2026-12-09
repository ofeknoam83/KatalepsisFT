// Copied from Katalepsis Horizen.Ria/Execution/Worker/ExecutionHostedServices.cs at commit 9847e4f.
using System.Collections.Concurrent;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KatalepsisFT.Orbit.Execution.Worker;

/// <summary>
/// RiaExecutionWorker only. Every <see cref="RiaPlatformOptions.ExecutorPollSeconds"/> picks up Approved proposals and
/// resumes Executing ones (after a restart), each in its own DI scope. Everything is caught: the loop never stops the host.
/// Assumes a single worker replica (proposals are also claimed atomically, Approved → Executing).
/// </summary>
public sealed class RiaExecutorHostedService(
    IServiceScopeFactory scopes,
    IOptions<RiaPlatformOptions> options,
    ExecutionTimings timings,
    ILogger<RiaExecutorHostedService> logger
) : BackgroundService
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

    /// <summary>Proposals being worked right now, with their account: two proposals of one account never run at the same time.</summary>
    private readonly ConcurrentDictionary<int, (Task Task, int AccountId)> _running = new();

    /// <summary>Proposals whose last run threw: consecutive failures and when they may run again (exponential backoff).</summary>
    private readonly ConcurrentDictionary<int, (int Failures, DateTime RetryAt)> _backoff = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.ExecutorPollSeconds));
        logger.LogInformation("RIA executor started (poll every {Seconds}s).", interval.TotalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "RIA executor poll failed.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        try
        {
            await Task.WhenAll(_running.Values.Select(r => r.Task));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "RIA executor: a proposal stopped with an error during shutdown.");
        }
    }

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        foreach ((int finishedId, (Task task, int _)) in _running)
        {
            if (task.IsCompleted)
            {
                _running.TryRemove(finishedId, out _);
            }
        }

        List<(int Id, int AccountId)> candidates;
        using (IServiceScope scope = scopes.CreateScope())
        {
            RiaDbContext db = scope.ServiceProvider.GetRequiredService<RiaDbContext>();
            var open = await db
                .Proposals.AsNoTracking()
                .Where(p => p.Status == ProposalStatus.Approved || p.Status == ProposalStatus.Executing)
                .Select(p => new { p.Id, p.AccountId })
                .ToListAsync(stoppingToken);
            // Finished proposals whose child order is still open on the venue (a cancel that could not be confirmed): they
            // are reconciled until the child reaches a final state, so a late fill is never lost.
            var unsettled = await db
                .Orders.AsNoTracking()
                .Where(o =>
                    o.VenueOrderId != null
                    && (o.Status == RiaOrderStatus.Pending || o.Status == RiaOrderStatus.Working || o.Status == RiaOrderStatus.PartiallyFilled)
                )
                .Select(o => new { Id = o.ProposalOrder!.ProposalId, o.ProposalOrder.Proposal!.AccountId })
                .Distinct()
                .ToListAsync(stoppingToken);
            candidates = open.Concat(unsettled).Select(p => (p.Id, p.AccountId)).Distinct().OrderBy(p => p.Id).ToList();
        }

        foreach ((int id, int accountId) in candidates)
        {
            if (_running.Count >= Math.Max(1, timings.MaxConcurrentProposals))
            {
                break;
            }

            if (_running.ContainsKey(id) || _running.Values.Any(r => r.AccountId == accountId))
            {
                continue;
            }

            if (_backoff.TryGetValue(id, out var backoff) && backoff.RetryAt > DateTime.UtcNow)
            {
                continue;
            }

            _running[id] = (Task.Run(() => RunOneAsync(id, stoppingToken), CancellationToken.None), accountId);
        }
    }

    /// <summary>
    /// Added here; Katalepsis waits for the hourly valuation. Once a proposal has ended the account is valued at once,
    /// so its page shows the holdings, the drift and the tax lots the trades left behind. A failure here is logged and nothing more:
    /// the trades are done and the hourly valuation will catch up.
    /// </summary>
    private async Task ValueAfterAsync(int proposalId, ProposalStatus? ended, CancellationToken stoppingToken)
    {
        if (ended is not (ProposalStatus.Completed or ProposalStatus.PartiallyCompleted or ProposalStatus.Failed or ProposalStatus.Cancelled or ProposalStatus.Halted))
        {
            return;
        }

        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            int accountId = await scope.ServiceProvider.GetRequiredService<RiaDbContext>().Proposals.AsNoTracking().Where(p => p.Id == proposalId).Select(p => p.AccountId).FirstAsync(stoppingToken);
            // The fills become tax lots and realised gains first, so the tax page is right as soon as the trades are.
            await scope.ServiceProvider.GetRequiredService<Tax.TaxService>().SyncFillsAsync(accountId, stoppingToken);
            await scope.ServiceProvider.GetRequiredService<IAccountValuationService>().ValueAccountAsync(accountId, stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "RIA executor: the account of proposal {ProposalId} could not be valued after execution.", proposalId);
        }
    }

    private async Task RunOneAsync(int proposalId, CancellationToken stoppingToken)
    {
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            ProposalExecutor executor = scope.ServiceProvider.GetRequiredService<ProposalExecutor>();
            ProposalStatus? ended = await executor.ExecuteAsync(proposalId, stoppingToken);
            _backoff.TryRemove(proposalId, out _);
            await ValueAfterAsync(proposalId, ended, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("RIA executor: proposal {ProposalId} paused for shutdown; it resumes on the next start.", proposalId);
        }
        catch (Exception ex)
        {
            // The proposal stays Executing; the next run reconciles its open child orders before placing anything.
            int failures = _backoff.TryGetValue(proposalId, out var previous) ? previous.Failures + 1 : 1;
            TimeSpan wait = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, Math.Pow(2, Math.Min(failures, 10)) * 5));
            _backoff[proposalId] = (failures, DateTime.UtcNow + wait);
            logger.LogError(
                ex,
                "RIA executor: proposal {ProposalId} failed ({Failures} in a row); retried in {Seconds}s.",
                proposalId,
                failures,
                (int)wait.TotalSeconds
            );
        }
        finally
        {
            _running.TryRemove(proposalId, out _);
        }
    }
}

/// <summary>RiaExecutionWorker only. Periodically values every live (non-demo) account into RiaPositionSnapshots.</summary>
public sealed class RiaValuationHostedService(IServiceScopeFactory scopes, ExecutionTimings timings, ILogger<RiaValuationHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(timings.ValuationStartDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                int written = await scope.ServiceProvider.GetRequiredService<ValuationService>().RunAsync(stoppingToken);
                logger.LogInformation("RIA valuation: {Count} snapshots written.", written);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "RIA valuation run failed.");
            }

            try
            {
                await Task.Delay(timings.ValuationInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
