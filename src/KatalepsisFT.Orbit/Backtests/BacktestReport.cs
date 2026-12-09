// Copied from Katalepsis Horizen.Ria/Backtests/BacktestReport.cs at commit 9847e4f.
using System.Text.Json.Serialization;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>
/// Content of <c>RiaBacktestRun.ResultJson</c>: the <c>GET backtests/{id}</c> body without <c>id</c> and <c>status</c>
/// (design §3 and §6). Serialised with <see cref="RiaJson"/>. Dates are "yyyy-MM-dd" (UTC days).
/// </summary>
public sealed class BacktestReport
{
    public bool IsApproximate { get; set; }
    public string EngineVersion { get; set; } = BacktestConstants.EngineVersion;
    public List<string> Notes { get; set; } = new();
    public BacktestMetrics Metrics { get; set; } = new();
    public List<BenchmarkReport> Benchmarks { get; set; } = new();
    public BacktestSeriesSet Equity { get; set; } = new();
    public BacktestSeriesSet Drawdown { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Error { get; set; }
}

/// <summary>
/// Performance metrics on daily returns (365-day year, risk-free rate 0), as in Tools/StrategyResearch/research/metrics.py.
/// Fractions, not percentages. <see cref="MaxDrawdown"/> is negative (−0.25 = 25% below the peak).
/// Null when undefined (e.g. Sharpe of a flat series).
/// </summary>
public sealed class BacktestMetrics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Cagr { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Volatility { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Sharpe { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Sortino { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? MaxDrawdown { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Calmar { get; set; }

    /// <summary>Annualised one-way turnover, excluding the initial allocation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Turnover { get; set; }

    /// <summary>Annualised trading costs as a fraction of NAV (initial allocation included).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? CostDrag { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? TotalReturn { get; set; }
}

public sealed class BenchmarkReport
{
    public string Name { get; set; } = string.Empty;
    public BacktestMetrics Metrics { get; set; } = new();
}

/// <summary>Aligned series for a chart: every <see cref="BacktestSeries.Values"/> has one value per date.</summary>
public sealed class BacktestSeriesSet
{
    public List<string> Dates { get; set; } = new();
    public List<BacktestSeries> Series { get; set; } = new();
}

public sealed class BacktestSeries
{
    public string Name { get; set; } = string.Empty;
    public List<decimal> Values { get; set; } = new();
}

/// <summary>Content of <c>RiaBacktestRun.RequestJson</c>, written by the API (A1) when a run is queued.</summary>
public sealed class BacktestRequest
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public decimal InitialNavUsd { get; set; } = 1_000_000m;

    /// <summary>Optional override of the fee + half-spread per side, in basis points (default 10).</summary>
    public decimal? CostBpsPerSide { get; set; }

    /// <summary>Optional square-root impact coefficient (default 0 = off).</summary>
    public decimal? ImpactCoefficient { get; set; }

    /// <summary>Optional fixed average daily volume assumption for the impact model, in USD.</summary>
    public decimal? AssumedAdvUsd { get; set; }
}

public static class BacktestConstants
{
    public const string EngineVersion = "ria-backtest 1.0";
    public const int MaxChartPoints = 400;
    public const int DaysPerYear = 365;
}
