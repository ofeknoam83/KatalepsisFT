// Copied from Katalepsis Horizen.Ria.Tests/Backtests/BacktestTestData.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Backtests;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Tests.Backtests;

/// <summary>Synthetic histories and a fake target engine for backtest tests.</summary>
internal static class BacktestTestData
{
    public static readonly DateTime Day0 = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static List<DateTime> Days(int count) => Enumerable.Range(0, count).Select(k => Day0.AddDays(k)).ToList();

    /// <summary>Deterministic random walk (daily σ ≈ 3%) starting at <paramref name="start"/>.</summary>
    public static decimal?[] RandomWalk(int count, decimal start, int seed)
    {
        var random = new Random(seed);
        var values = new decimal?[count];
        decimal price = start;
        for (int k = 0; k < count; k++)
        {
            values[k] = Math.Round(price, 4);
            double shock = (random.NextDouble() - 0.5) * 0.1;
            price *= 1m + (decimal)shock;
        }

        return values;
    }

    public static decimal?[] Constant(int count, decimal value) => Enumerable.Repeat<decimal?>(value, count).ToArray();

    public static decimal?[] Linear(int count, decimal from, decimal to, int rampDays)
    {
        var values = new decimal?[count];
        for (int k = 0; k < count; k++)
        {
            values[k] = k >= rampDays ? to : from + (to - from) * k / rampDays;
        }

        return values;
    }

    public static HistoricalDataset Dataset(
        int days,
        Dictionary<string, decimal?[]> closes,
        Dictionary<string, decimal?[]>? funding = null,
        Dictionary<string, decimal?[]>? volIndex = null,
        IReadOnlyList<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)>? caps = null,
        IReadOnlyList<string>? notes = null,
        bool approximateCaps = false
    ) =>
        new()
        {
            Dates = Days(days),
            Closes = closes,
            FundingAnnualized = funding ?? new Dictionary<string, decimal?[]>(),
            VolatilityIndex = volIndex ?? new Dictionary<string, decimal?[]>(),
            MarketCaps = caps ?? Array.Empty<(DateTime, IReadOnlyList<AssetMarketCap>)>(),
            MarketCapsAreApproximate = approximateCaps,
            Notes = notes ?? Array.Empty<string>(),
        };

    public static ModelDefinition Static(params (string Asset, decimal Weight)[] weights) =>
        new()
        {
            Rule = ModelRules.Static,
            Weights = weights.ToDictionary(w => w.Asset, w => w.Weight),
            Rebalance = new RebalancePolicy { Calendar = "daily", MinTradeUsd = 10m },
        };

    public static BacktestSimulationInput Input(
        ModelDefinition definition,
        HistoricalDataset data,
        decimal nav = 1_000_000m,
        decimal costBps = 10m,
        Func<string, ModelDefinition?>? resolver = null
    ) =>
        new()
        {
            Definition = definition,
            Data = data,
            Start = data.Dates[0],
            End = data.Dates[^1],
            InitialNavUsd = nav,
            Costs = new BacktestCostModel { CostBpsPerSide = costBps },
            BaseDefinitionResolver = resolver,
        };

    public static decimal Relative(decimal actual, decimal expected) => Math.Abs(actual - expected) / Math.Abs(expected);
}

/// <summary>Returns whatever the test function decides and records every call.</summary>
internal sealed class FakeEngine(Func<MarketSnapshot, AccountState, TargetPortfolio> decide) : ITargetEngine
{
    public List<(MarketSnapshot Market, AccountState Account, Func<string, ModelDefinition?>? Resolver)> Calls { get; } = new();

    public IReadOnlyCollection<string> SupportedKeys { get; } = [ModelRules.Static];

    public TargetPortfolio Calculate(
        ModelDefinition definition,
        MarketSnapshot market,
        AccountState account,
        Func<string, ModelDefinition?>? baseDefinitionResolver = null
    )
    {
        Calls.Add((market, account, baseDefinitionResolver));
        return decide(market, account);
    }

    /// <summary>Fixed spot (and perp) weights; due on the first call only, or on every call.</summary>
    public static FakeEngine Fixed(
        Dictionary<string, decimal> spot,
        Dictionary<string, decimal>? perp = null,
        bool everyDay = false
    ) =>
        new(
            (_, account) =>
                new TargetPortfolio
                {
                    SpotWeights = new Dictionary<string, decimal>(spot),
                    PerpWeights = perp is null ? new Dictionary<string, decimal>() : new Dictionary<string, decimal>(perp),
                    RebalanceDue = everyDay || account.LastRebalanceAt is null,
                }
        );

    public static OptionLegTarget Leg(string underlying, OptionRight right, decimal strike, DateTime expiry, decimal quantity) =>
        new(underlying, right, strike, expiry, quantity, null, "test");
}
