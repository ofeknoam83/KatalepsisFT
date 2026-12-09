// Copied from Katalepsis Horizen.Ria/DependencyInjection.Backtests.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Backtests;
using Microsoft.Extensions.DependencyInjection;

namespace KatalepsisFT.Orbit;

public static partial class DependencyInjection
{
    /// <summary>Backtest runner and simulator. Registered in every host; nothing here runs on its own.</summary>
    static partial void AddBacktests(IServiceCollection services)
    {
        services.AddScoped<BacktestSimulator>();
        services.AddScoped<IBacktestRunner, BacktestRunner>();
    }

    /// <summary>RiaExecutionWorker only: the queue poller that runs Queued backtests one at a time.</summary>
    static partial void AddWorkerBacktests(IServiceCollection services)
    {
        services.AddHostedService<BacktestWorker>();
    }
}
