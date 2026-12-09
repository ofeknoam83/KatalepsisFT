// Copied from Katalepsis Horizen.Ria/Engine/Catalogue/ModelCatalogue.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Common;
using KatalepsisFT.Orbit.Engine.Sleeves;

namespace KatalepsisFT.Orbit.Engine.Catalogue;

/// <summary>
/// The 26 platform models of Docs/RiaPlatform/design.md §4. Every call returns fresh definition objects, so callers may
/// change them freely. Venue names are existing <c>Domain.Enums.MarketCode</c> names.
/// </summary>
public sealed class ModelCatalogue : IModelCatalogue
{
    public const string Cash = "USDC";

    public static readonly IReadOnlyList<string> SpotVenues =
    [
        "CoinbasePrime",
        "CoinbaseExchange",
        "Binance",
        "OKX",
        "Bybit",
        "Kucoin",
        "BinanceTestnet",
        "OKXDemo",
        "BybitDemo",
        "BybitTestnet",
    ];

    public static readonly IReadOnlyList<string> PerpVenues =
    [
        "Binance",
        "Bybit",
        "OKX",
        "Kucoin",
        "BinanceTestnet",
        "OKXDemo",
        "BybitDemo",
        "BybitTestnet",
    ];

    public static readonly IReadOnlyList<string> OptionVenues = ["DeribitTestnet"];

    private static readonly string[] Majors = ["BTC", "ETH", "SOL", "LINK", "AVAX"];

    public IReadOnlyList<CatalogueModel> GetModels() =>
        [
            Model("core-balanced", "Core Balanced", ModelKind.Static,
                "Strategic mix of BTC 50%, ETH 25%, SOL 10% and USDC 15%, rebalanced monthly or when a weight drifts more than 2 points.",
                CoreBalanced()),
            Model("core-conservative", "Core Conservative", ModelKind.Static,
                "BTC 45%, ETH 20% and USDC 35%, rebalanced monthly or outside a 2-point band.",
                Static(Weights(("BTC", 0.45m), ("ETH", 0.20m), (Cash, 0.35m)), 0.02m, RebalanceCalendar.Monthly)),
            Model("bitcoin-first", "Bitcoin First", ModelKind.Threshold,
                "BTC 80% / ETH 20%, checked daily and rebalanced only when a weight drifts more than 5 points.",
                Static(Weights(("BTC", 0.80m), ("ETH", 0.20m)), 0.05m, RebalanceCalendar.Daily, ModelRules.Threshold)),
            Model("btc-eth-70-30", "BTC/ETH 70/30", ModelKind.Static,
                "BTC 70% / ETH 30%, rebalanced monthly or outside a 3-point band.",
                Static(Weights(("BTC", 0.70m), ("ETH", 0.30m)), 0.03m, RebalanceCalendar.Monthly)),
            Model("vol-targeted-core", "Volatility-Targeted Core", ModelKind.RuleBased,
                "Core Balanced weights scaled down so the 30-day basket volatility stays at or below 40% a year; the rest is held in USDC.",
                Rule(ModelRules.VolTarget, CoreBalancedWeights(), [], RebalanceCalendar.Weekly, ("targetVol", 0.40m), ("window", 30m))),
            Model("crypto-trend", "Crypto Trend", ModelKind.RuleBased,
                "Dual momentum over BTC, ETH, SOL, LINK and AVAX: the two best 90-day performers with a positive return get 35% each; empty slots stay in USDC.",
                Rule(ModelRules.DualMomentum, [], Majors, RebalanceCalendar.Weekly, ("lookback", 90m), ("topN", 2m), ("slot", 0.35m))),
            Model("trend-filtered-bitcoin", "Trend-Filtered Bitcoin", ModelKind.RuleBased,
                "Holds BTC while its 20-day average is above its 100-day average, otherwise USDC.",
                Rule(ModelRules.TrendMa, Weights(("BTC", 1m)), ["BTC"], RebalanceCalendar.Weekly, ("fast", 20m), ("slow", 100m))),
            Model("risk-parity-majors", "Risk Parity Majors", ModelKind.RuleBased,
                "Inverse 30-day volatility weights across BTC, ETH, SOL, LINK and AVAX for 70% of the account; 30% USDC.",
                Rule(ModelRules.RiskParity, [], Majors, RebalanceCalendar.Weekly, ("window", 30m), ("riskyWeight", 0.70m))),
            Model("min-variance-majors", "Minimum Variance Majors", ModelKind.RuleBased,
                "Long-only minimum-variance weights (Ledoit-Wolf covariance over 60 days, 50% cap) across the majors for 70% of the account; 30% USDC.",
                Rule(ModelRules.MinVariance, [], Majors, RebalanceCalendar.Weekly, ("window", 60m), ("cap", 0.50m), ("riskyWeight", 0.70m))),
            Model("top10-cap", "Digital Asset Top 10", ModelKind.Index,
                "The ten largest eligible digital assets by market cap, 25% cap per asset, reconstituted monthly with a 3-rank buffer.",
                Top10Cap()),
            Model("top20-equal", "Digital Asset Top 20 Equal-Weight", ModelKind.Index,
                "The twenty largest eligible digital assets, equal weight, reconstituted quarterly.",
                Index(new IndexRules { Count = 20, Weighting = "equal", CapWeight = 0.25m, Reconstitution = RebalanceCalendar.Quarterly }, RebalanceCalendar.Quarterly)),
            Model("top10-sqrt", "Top 10 Square-Root Weighted", ModelKind.Index,
                "The ten largest eligible assets weighted by the square root of market cap (less BTC-heavy), 25% cap, monthly.",
                Index(new IndexRules { Count = 10, Weighting = "sqrt_cap", CapWeight = 0.25m }, RebalanceCalendar.Monthly)),
            Model("smart-contract-platforms", "Smart-Contract Platforms", ModelKind.Index,
                "The six largest of ETH, SOL, AVAX, SUI, APT, ADA, NEAR and DOT by market cap, 35% cap, monthly.",
                Index(new IndexRules { Count = 6, Weighting = "cap", CapWeight = 0.35m, Include = ["ETH", "SOL", "AVAX", "SUI", "APT", "ADA", "NEAR", "DOT"] }, RebalanceCalendar.Monthly)),
            Model("defi-blue-chips", "DeFi Blue Chips", ModelKind.Index,
                "The six largest of UNI, AAVE, LINK, MKR, LDO and CRV by market cap, 30% cap, monthly.",
                Index(new IndexRules { Count = 6, Weighting = "cap", CapWeight = 0.30m, Include = ["UNI", "AAVE", "LINK", "MKR", "LDO", "CRV"] }, RebalanceCalendar.Monthly)),
            Model("ex-btc-large-caps", "Ex-BTC Large Caps", ModelKind.Index,
                "The ten largest eligible assets excluding BTC, 25% cap, monthly.",
                Index(new IndexRules { Count = 10, Weighting = "cap", CapWeight = 0.25m, Exclude = ["BTC"] }, RebalanceCalendar.Monthly)),
            Model("btc-basis-yield", "BTC Basis Yield", ModelKind.SpotPerp,
                "Long 95% spot BTC, short the same notional in BTC perpetuals: delta-neutral, earns funding; 5% USDC margin buffer.",
                WithPerp(Static(Weights(("BTC", 0.95m), (Cash, 0.05m)), 0.02m, RebalanceCalendar.Weekly), Perp(PerpModes.Basis, ["BTC"], 1m))),
            Model("eth-basis-yield", "ETH Basis Yield", ModelKind.SpotPerp,
                "Long 95% spot ETH, short the same notional in ETH perpetuals: delta-neutral, earns funding; 5% USDC margin buffer.",
                WithPerp(Static(Weights(("ETH", 0.95m), (Cash, 0.05m)), 0.02m, RebalanceCalendar.Weekly), Perp(PerpModes.Basis, ["ETH"], 1m))),
            Model("hedged-core", "Hedged Core", ModelKind.SpotPerp,
                "Core Balanced plus a BTC and ETH perp short for 75% of each position while its close is below the 30-day average.",
                WithPerp(Overlay("core-balanced", RebalanceCalendar.Weekly), Perp(PerpModes.TrendHedge, ["BTC", "ETH"], 0.75m, ("window", 30m)))),
            Model("top10-funding-overlay", "Top 10 Index + Funding Overlay", ModelKind.SpotPerp,
                "Digital Asset Top 10 plus a perp short for 50% of each constituent whose 7-day funding is above 15% a year.",
                WithPerp(Overlay("top10-cap", RebalanceCalendar.Weekly), Perp(PerpModes.FundingOverlay, [], 0.5m, ("fundingThreshold", 0.15m)))),
            Model("drawdown-protected-bitcoin", "Drawdown-Protected Bitcoin", ModelKind.SpotPerp,
                "Spot BTC with a perp short for 75% of the position once BTC is 15% below its 60-day high, removed within 5% of the high.",
                WithPerp(Static(Weights(("BTC", 1m)), 0.02m, RebalanceCalendar.Weekly),
                    Perp(PerpModes.DrawdownHedge, ["BTC"], 0.75m, ("drawdownTrigger", 0.15m), ("drawdownRelease", 0.05m), ("lookback", 60m)))),
            Model("btc-covered-call", "BTC Covered Call", ModelKind.Options,
                "Spot BTC with a monthly call sold about 10% out of the money on the full position, rolled before expiry.",
                WithOptions(Static(Weights(("BTC", 1m)), 0.02m, RebalanceCalendar.Monthly),
                    new OptionSleeve { Strategy = OptionStrategies.CoveredCall, Underlying = "BTC", CallMoneyness = 1.10m, TenorDays = 30 })),
            Model("eth-covered-call", "ETH Covered Call", ModelKind.Options,
                "Spot ETH with a monthly call sold about 10% out of the money on the full position, rolled before expiry.",
                WithOptions(Static(Weights(("ETH", 1m)), 0.02m, RebalanceCalendar.Monthly),
                    new OptionSleeve { Strategy = OptionStrategies.CoveredCall, Underlying = "ETH", CallMoneyness = 1.10m, TenorDays = 30 })),
            Model("bitcoin-collar", "Bitcoin Collar", ModelKind.Options,
                "Spot BTC with a 3-month put about 20% below spot, paid for by a call sold about 20% above.",
                WithOptions(Static(Weights(("BTC", 1m)), 0.02m, RebalanceCalendar.Quarterly),
                    new OptionSleeve { Strategy = OptionStrategies.Collar, Underlying = "BTC", PutMoneyness = 0.80m, CallMoneyness = 1.20m, TenorDays = 90 })),
            Model("buffered-bitcoin", "Buffered Bitcoin", ModelKind.Options,
                "Spot BTC with a quarterly put spread (long at spot, short 15% below) that absorbs the first 15% of losses, financed by a sold call that caps the upside.",
                WithOptions(Static(Weights(("BTC", 1m)), 0.02m, RebalanceCalendar.Quarterly),
                    new OptionSleeve { Strategy = OptionStrategies.Buffer, Underlying = "BTC", PutMoneyness = 1.00m, BufferFloorMoneyness = 0.85m, TenorDays = 90 })),
            Model("cash-secured-put-btc", "Cash-Secured Put — Accumulate BTC", ModelKind.Options,
                "Holds USDC and sells monthly BTC puts about 10% below spot, fully secured by the cash; BTC is bought if a put is exercised.",
                WithOptions(Static(Weights((Cash, 1m)), 0.02m, RebalanceCalendar.Monthly),
                    new OptionSleeve { Strategy = OptionStrategies.CashSecuredPut, Underlying = "BTC", PutMoneyness = 0.90m, TenorDays = 30 })),
            Model("core-tail-hedge", "Core Balanced + Tail Hedge", ModelKind.Options,
                "Core Balanced plus 3-month BTC puts about 25% below spot, with a premium budget of 1% of the account a year.",
                WithOptions(Overlay("core-balanced", RebalanceCalendar.Monthly),
                    new OptionSleeve { Strategy = OptionStrategies.TailHedge, Underlying = "BTC", PutMoneyness = 0.75m, TenorDays = 90, BudgetPerYear = 0.01m })),
        ];

    /// <summary>The catalogue model with this code, or null.</summary>
    public CatalogueModel? Find(string code) =>
        GetModels().FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>Resolver for overlays (<see cref="ITargetEngine.Calculate"/>) backed by the catalogue.</summary>
    public ModelDefinition? ResolveDefinition(string code) => Find(code)?.Definition;

    private static CatalogueModel Model(string code, string name, ModelKind kind, string description, ModelDefinition definition)
    {
        IReadOnlyList<string> venues = definition.Options is not null ? OptionVenues : definition.Perp is not null ? PerpVenues : SpotVenues;
        return new CatalogueModel(code, name, kind, description, definition, venues, definition.Perp is not null, definition.Options is not null);
    }

    private static Dictionary<string, decimal> CoreBalancedWeights() =>
        Weights(("BTC", 0.50m), ("ETH", 0.25m), ("SOL", 0.10m), (Cash, 0.15m));

    private static ModelDefinition CoreBalanced() => Static(CoreBalancedWeights(), 0.02m, RebalanceCalendar.Monthly);

    private static ModelDefinition Top10Cap() =>
        Index(new IndexRules { Count = 10, Weighting = "cap", CapWeight = 0.25m, BufferRanks = 3 }, RebalanceCalendar.Monthly);

    private static Dictionary<string, decimal> Weights(params (string Asset, decimal Weight)[] weights)
    {
        var result = weights.ToDictionary(w => w.Asset, w => w.Weight);
        decimal risky = weights.Where(w => w.Asset != Cash).Sum(w => w.Weight);
        result.TryAdd(Cash, 1m - risky);
        return result;
    }

    private static ModelDefinition Static(Dictionary<string, decimal> weights, decimal band, string calendar, string rule = ModelRules.Static) =>
        new()
        {
            Rule = rule,
            CashAsset = Cash,
            Weights = weights,
            Universe = weights.Keys.Where(a => a != Cash).ToList(),
            Rebalance = new RebalancePolicy { Calendar = calendar, Band = band },
        };

    private static ModelDefinition Rule(
        string rule,
        Dictionary<string, decimal> weights,
        IReadOnlyList<string> universe,
        string calendar,
        params (string Name, decimal Value)[] parameters
    ) =>
        new()
        {
            Rule = rule,
            CashAsset = Cash,
            Weights = weights,
            Universe = universe.Count > 0 ? universe.ToList() : weights.Keys.Where(a => a != Cash).ToList(),
            Parameters = parameters.ToDictionary(p => p.Name, p => p.Value),
            Rebalance = new RebalancePolicy { Calendar = calendar, Band = 0.02m },
        };

    private static ModelDefinition Index(IndexRules rules, string calendar) =>
        new()
        {
            Rule = ModelRules.Index,
            CashAsset = Cash,
            Index = rules,
            Rebalance = new RebalancePolicy { Calendar = calendar, Band = 0.02m },
        };

    private static ModelDefinition Overlay(string baseCode, string calendar) =>
        new()
        {
            Rule = ModelRules.Overlay,
            CashAsset = Cash,
            BaseModelCode = baseCode,
            Rebalance = new RebalancePolicy { Calendar = calendar, Band = 0.02m },
        };

    private static PerpSleeve Perp(string mode, IReadOnlyList<string> assets, decimal hedgeRatio, params (string Name, decimal Value)[] parameters) =>
        new()
        {
            Mode = mode,
            Assets = assets.ToList(),
            HedgeRatio = hedgeRatio,
            MaxGrossPerAsset = 1m,
            MinMarginHeadroom = 0.30m,
            Parameters = parameters.ToDictionary(p => p.Name, p => p.Value),
        };

    private static ModelDefinition WithPerp(ModelDefinition definition, PerpSleeve sleeve)
    {
        definition.Perp = sleeve;
        return definition;
    }

    private static ModelDefinition WithOptions(ModelDefinition definition, OptionSleeve sleeve)
    {
        definition.Options = sleeve;
        return definition;
    }
}
