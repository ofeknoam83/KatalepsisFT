// Copied from Katalepsis Horizen.Ria/Backtests/BacktestContracts.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Backtests;

/// <summary>Runs a queued RiaBacktestRun on the live <c>ITargetEngine</c> (BacktestSimulator) and stores its results.</summary>
public interface IBacktestRunner
{
    Task RunAsync(int backtestRunId, CancellationToken cancellationToken);
}
