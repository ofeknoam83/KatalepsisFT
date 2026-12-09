// Copied from Katalepsis Horizen.Ria/Backtests/BacktestSimulation.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>Trading-cost assumptions of a backtest.</summary>
public sealed class BacktestCostModel
{
    /// <summary>Fee + half-spread per side, in basis points of traded notional (spot and perps; options see <see cref="OptionFeeCapOfPremium"/>).</summary>
    public decimal CostBpsPerSide { get; init; } = 10m;

    /// <summary>Square-root impact: cost fraction = coefficient × σ_daily × √(notional / ADV). 0 turns it off.</summary>
    public decimal ImpactCoefficient { get; init; }

    /// <summary>Fixed average daily volume assumed for every asset by the impact model, in USD.</summary>
    public decimal AssumedAdvUsd { get; init; } = 50_000_000m;

    /// <summary>Option trades pay <see cref="CostBpsPerSide"/> on the underlying notional, capped at this fraction of the premium (Deribit-style fee cap).</summary>
    public decimal OptionFeeCapOfPremium { get; init; } = 0.125m;

    public static BacktestCostModel From(BacktestRequest request) =>
        new()
        {
            CostBpsPerSide = request.CostBpsPerSide ?? 10m,
            ImpactCoefficient = request.ImpactCoefficient ?? 0m,
            AssumedAdvUsd = request.AssumedAdvUsd ?? 50_000_000m,
        };
}

/// <summary>Everything one simulation needs. Pure data: the simulator does no I/O.</summary>
public sealed class BacktestSimulationInput
{
    public required ModelDefinition Definition { get; init; }

    /// <summary>Resolves <see cref="ModelDefinition.BaseModelCode"/> for overlays; passed through to the target engine.</summary>
    public Func<string, ModelDefinition?>? BaseDefinitionResolver { get; init; }

    public required HistoricalDataset Data { get; init; }
    public required DateTime Start { get; init; }
    public required DateTime End { get; init; }
    public decimal InitialNavUsd { get; init; } = 1_000_000m;
    public BacktestCostModel Costs { get; init; } = new();

    /// <summary>Name of the model series on the charts.</summary>
    public string ModelName { get; init; } = "Model";
}

/// <summary>A daily NAV path with its per-day turnover and costs (model or benchmark).</summary>
public sealed class SimulatedPath
{
    public required string Name { get; init; }

    /// <summary>NAV in USD at each close of <see cref="BacktestSimulationResult.Dates"/>.</summary>
    public required IReadOnlyList<decimal> Equity { get; init; }

    /// <summary>One-way turnover (fraction of NAV) executed at each close; the initial allocation is excluded.</summary>
    public required IReadOnlyList<decimal> Turnover { get; init; }

    /// <summary>Trading costs (fraction of the NAV before the trade) paid at each close.</summary>
    public required IReadOnlyList<decimal> Costs { get; init; }

    public required BacktestMetrics Metrics { get; init; }
}

public sealed class BacktestSimulationResult
{
    public required IReadOnlyList<DateTime> Dates { get; init; }
    public required SimulatedPath Model { get; init; }
    public required IReadOnlyList<SimulatedPath> Benchmarks { get; init; }
    public bool IsApproximate { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }

    /// <summary>Number of executed rebalances (the initial allocation included).</summary>
    public int Rebalances { get; init; }
    public decimal TotalCostsUsd { get; init; }

    /// <summary>The UI document: metrics plus equity and drawdown series downsampled to at most <paramref name="maxPoints"/> points.</summary>
    public BacktestReport ToReport(int maxPoints = BacktestConstants.MaxChartPoints)
    {
        List<SimulatedPath> paths = [Model, .. Benchmarks];
        List<IReadOnlyList<decimal>> drawdowns = paths.Select(p => BacktestMetricsCalculator.DrawdownSeries(p.Equity)).ToList();
        int trough = ArgMin(drawdowns[0]);
        IReadOnlyList<int> keep = SeriesDownsampler.Indices(Dates.Count, maxPoints, trough);
        List<string> dates = keep.Select(i => Dates[i].ToString("yyyy-MM-dd")).ToList();

        return new BacktestReport
        {
            IsApproximate = IsApproximate,
            EngineVersion = BacktestConstants.EngineVersion,
            Notes = Notes.ToList(),
            Metrics = Model.Metrics,
            Benchmarks = Benchmarks.Select(b => new BenchmarkReport { Name = b.Name, Metrics = b.Metrics }).ToList(),
            Equity = new BacktestSeriesSet
            {
                Dates = dates,
                Series = paths
                    .Select(p => new BacktestSeries { Name = p.Name, Values = keep.Select(i => Math.Round(p.Equity[i], 2)).ToList() })
                    .ToList(),
            },
            Drawdown = new BacktestSeriesSet
            {
                Dates = dates.ToList(),
                Series = paths
                    .Select((p, k) => new BacktestSeries { Name = p.Name, Values = keep.Select(i => Math.Round(drawdowns[k][i], 6)).ToList() })
                    .ToList(),
            },
            Error = null,
        };
    }

    private static int ArgMin(IReadOnlyList<decimal> values)
    {
        int best = 0;
        for (int i = 1; i < values.Count; i++)
        {
            if (values[i] < values[best])
            {
                best = i;
            }
        }

        return best;
    }
}

/// <summary>The dataset cannot support the requested backtest (too short, no prices...).</summary>
public sealed class BacktestDataException(string message) : Exception(message);
