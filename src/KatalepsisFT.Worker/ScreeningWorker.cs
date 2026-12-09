using KatalepsisFT.Application.Screening;

namespace KatalepsisFT.Worker;

/// <summary>
/// Keeps screening current without anyone asking: loads the sanctions list again once a day, runs again the stored
/// checks that involve an address listed since, and checks every connected wallet once a day. A wallet that was not
/// listed when it was connected is found here on the day it is.
/// </summary>
public sealed class ScreeningWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ScreeningWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    /// <summary>The most wallets checked in one round, so one round never holds the others up for long.</summary>
    private const int WalletsPerRound = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(Interval, clock);
        do
        {
            try
            {
                await RefreshListAsync(stoppingToken);
                await RescreenAsync(stoppingToken);
                await CheckWalletsAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "A round of screening upkeep failed.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RefreshListAsync(CancellationToken stoppingToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        SanctionsListStore lists = scope.ServiceProvider.GetRequiredService<SanctionsListStore>();
        DateTimeOffset now = clock.GetUtcNow();
        if ((await lists.StateAsync(stoppingToken))?.LoadedAt is { } loaded && now - loaded < SanctionsListStore.RefreshAfter)
        {
            return;
        }

        ListRefresh refresh = await lists.RefreshAsync(stoppingToken);
        if (refresh.Loaded)
        {
            logger.LogInformation("The {List} list was loaded: {New} addresses it did not name before.", lists.Name, refresh.NewKeys.Count);
        }
        else
        {
            logger.LogWarning("The {List} list could not be loaded: {Error}", lists.Name, refresh.Error);
        }
    }

    /// <summary>
    /// Every round, not only after a load here: the web service loads the list too when a check finds none, and a
    /// round that was cut short leaves its work waiting.
    /// </summary>
    private async Task RescreenAsync(CancellationToken stoppingToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        if (await scope.ServiceProvider.GetRequiredService<ListChangeRescreening>().RunAsync(stoppingToken) is { } done)
        {
            logger.LogInformation("{Found} stored checks newly found to involve a listed address; {Again} run again, {Failed} of them could not be and wait for the next round.", done.Found, done.Again, done.Failed);
        }
    }

    private async Task CheckWalletsAsync(CancellationToken stoppingToken)
    {
        List<int> due;
        await using (AsyncServiceScope scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<ScreeningService>().DueWalletsAsync(stoppingToken);
        }

        // Each wallet in a scope of its own, so one that fails leaves the others their check.
        foreach (int connectionId in due.Take(WalletsPerRound))
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ScreeningService>().ScreenConnectionAsync(connectionId, stoppingToken);
        }
    }
}
