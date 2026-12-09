// Copied from Katalepsis Horizen.Ria/Execution/Worker/WorkerHeartbeat.cs at commit 9847e4f.
using System.Reflection;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Execution.Worker;

/// <summary>
/// Liveness of RiaExecutionWorker. The API and the worker share no channel but the Ria* tables, so the worker writes a
/// heartbeat row and the API reports a stale one as "worker offline" (approved proposals would otherwise just wait).
/// </summary>
public static class WorkerHeartbeats
{
    public const string Executor = "executor";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Several missed beats, so one slow write or a short database hiccup does not flag the worker as offline.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    public static bool IsOnline(DateTime? lastSeenAt, DateTime now) => lastSeenAt is { } seen && now - seen <= StaleAfter;
}

/// <summary>Upserts the heartbeat row of one worker.</summary>
public sealed class WorkerHeartbeatWriter(RiaDbContext db)
{
    public async Task BeatAsync(string worker, string instance, string version, DateTime startedAt, DateTime now, CancellationToken cancellationToken)
    {
        RiaWorkerHeartbeat? row = await db.WorkerHeartbeats.FirstOrDefaultAsync(h => h.Worker == worker, cancellationToken);
        if (row is null)
        {
            row = new RiaWorkerHeartbeat { Worker = worker };
            db.WorkerHeartbeats.Add(row);
        }

        row.Instance = instance;
        row.Version = version;
        row.StartedAt = startedAt;
        row.LastSeenAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>RiaExecutionWorker only. Writes the executor heartbeat every <see cref="WorkerHeartbeats.Interval"/>; never stops the host.</summary>
public sealed class RiaWorkerHeartbeatService(IServiceScopeFactory scopes, TimeProvider time, ILogger<RiaWorkerHeartbeatService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTime startedAt = time.GetUtcNow().UtcDateTime;
        string instance = Truncate(Environment.MachineName, 128);
        string version = Truncate(
            typeof(WorkerHeartbeats).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
            64
        );

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                await scope
                    .ServiceProvider.GetRequiredService<WorkerHeartbeatWriter>()
                    .BeatAsync(WorkerHeartbeats.Executor, instance, version, startedAt, time.GetUtcNow().UtcDateTime, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Before the API has applied the migrations the table does not exist yet; the next beat retries.
                logger.LogWarning(ex, "RIA worker heartbeat could not be written.");
            }

            try
            {
                await Task.Delay(WorkerHeartbeats.Interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
