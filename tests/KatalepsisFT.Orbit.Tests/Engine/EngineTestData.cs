// Copied from Katalepsis Horizen.Ria.Tests/Engine/EngineTestData.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Tests.Engine;

/// <summary>Deterministic synthetic market data for engine tests.</summary>
internal static class EngineTestData
{
    public static readonly DateTime AsOf = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    public static readonly Dictionary<string, decimal> BasePrices = new()
    {
        ["BTC"] = 100_000m,
        ["ETH"] = 4_000m,
        ["SOL"] = 200m,
        ["LINK"] = 20m,
        ["AVAX"] = 40m,
        ["XRP"] = 2.5m,
        ["BNB"] = 600m,
        ["ADA"] = 0.8m,
        ["DOT"] = 7m,
        ["SUI"] = 3.5m,
        ["APT"] = 9m,
        ["NEAR"] = 5m,
        ["UNI"] = 10m,
        ["AAVE"] = 250m,
        ["MKR"] = 1_500m,
        ["LDO"] = 1.5m,
        ["CRV"] = 0.6m,
        ["TRX"] = 0.3m,
        ["TON"] = 5m,
        ["LTC"] = 90m,
        ["BCH"] = 450m,
        ["XLM"] = 0.35m,
        ["HBAR"] = 0.2m,
        ["ATOM"] = 6m,
        ["ICP"] = 8m,
        ["DOGE"] = 0.2m,
        ["SHIB"] = 0.00002m,
    };

    /// <summary>Geometric random walk ending exactly at <paramref name="last"/>.</summary>
    public static List<decimal> Walk(decimal last, int days, double drift, double vol, int seed)
    {
        var random = new Random(seed);
        var logs = new double[days];
        double level = 0d;
        for (int i = 0; i < days; i++)
        {
            double u1 = 1d - random.NextDouble();
            double u2 = random.NextDouble();
            double z = Math.Sqrt(-2d * Math.Log(u1)) * Math.Cos(2d * Math.PI * u2);
            level += drift + vol * z;
            logs[i] = level;
        }

        double shift = Math.Log((double)last) - logs[^1];
        return logs.Select(l => Math.Round((decimal)Math.Exp(l + shift), 8)).ToList();
    }

    /// <summary>Straight line from <paramref name="first"/> to <paramref name="last"/>.</summary>
    public static List<decimal> Line(decimal first, decimal last, int days) =>
        Enumerable.Range(0, days).Select(i => first + (last - first) * i / Math.Max(1, days - 1)).ToList();

    public static MarketSnapshot Snapshot(
        IReadOnlyDictionary<string, List<decimal>>? closes = null,
        IReadOnlyList<AssetMarketCap>? caps = null,
        IReadOnlyDictionary<string, decimal>? funding = null,
        IReadOnlyList<OptionQuote>? chain = null,
        IReadOnlyDictionary<string, decimal>? vol = null,
        DateTime? asOf = null
    )
    {
        Dictionary<string, IReadOnlyList<decimal>> history = closes?.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<decimal>)kv.Value)
            ?? DefaultCloses();
        var prices = BasePrices.ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach ((string asset, IReadOnlyList<decimal> series) in history)
        {
            prices[asset] = series[^1];
        }

        prices["USDC"] = 1m;
        return new MarketSnapshot
        {
            AsOf = asOf ?? AsOf,
            Prices = prices,
            DailyCloses = history,
            MarketCaps = caps ?? Caps(),
            FundingAnnualized = funding ?? new Dictionary<string, decimal>(),
            OptionChain = chain ?? [],
            VolatilityIndex = vol ?? new Dictionary<string, decimal> { ["BTC"] = 0.55m, ["ETH"] = 0.70m },
        };
    }

    public static Dictionary<string, IReadOnlyList<decimal>> DefaultCloses(int days = 200) =>
        BasePrices
            .Select((kv, i) => (kv.Key, Series: (IReadOnlyList<decimal>)Walk(kv.Value, days, 0.0005, 0.03 + 0.005 * (i % 5), 100 + i)))
            .ToDictionary(x => x.Key, x => x.Series);

    /// <summary>A CMC-like ranking: stablecoins, wrapped and meme coins mixed in, as on the real list.</summary>
    public static List<AssetMarketCap> Caps() =>
        [
            Cap("BTC", 2_000_000_000_000m, 1),
            Cap("ETH", 480_000_000_000m, 2),
            Cap("USDT", 180_000_000_000m, 3, "stablecoin"),
            Cap("XRP", 150_000_000_000m, 4),
            Cap("BNB", 90_000_000_000m, 5),
            Cap("SOL", 95_000_000_000m, 6),
            Cap("USDC", 75_000_000_000m, 7, "stablecoin"),
            Cap("DOGE", 30_000_000_000m, 8, "meme"),
            Cap("TRX", 28_000_000_000m, 9),
            Cap("ADA", 27_000_000_000m, 10),
            Cap("STETH", 26_000_000_000m, 11, "wrapped"),
            Cap("WBTC", 14_000_000_000m, 12, "wrapped"),
            Cap("LINK", 13_000_000_000m, 13),
            Cap("AVAX", 12_000_000_000m, 14),
            Cap("SUI", 11_000_000_000m, 15),
            Cap("TON", 10_000_000_000m, 16),
            Cap("XLM", 9_500_000_000m, 17),
            Cap("HBAR", 9_000_000_000m, 18),
            Cap("BCH", 8_800_000_000m, 19),
            Cap("LTC", 7_000_000_000m, 20),
            Cap("DOT", 6_500_000_000m, 21),
            Cap("SHIB", 6_000_000_000m, 22, "meme"),
            Cap("UNI", 5_500_000_000m, 23),
            Cap("NEAR", 5_000_000_000m, 24),
            Cap("APT", 4_500_000_000m, 25),
            Cap("ICP", 4_000_000_000m, 26),
            Cap("AAVE", 3_800_000_000m, 27),
            Cap("ATOM", 3_000_000_000m, 28),
            Cap("MKR", 1_400_000_000m, 29),
            Cap("LDO", 1_300_000_000m, 30),
            Cap("CRV", 800_000_000m, 31),
        ];

    public static AssetMarketCap Cap(string symbol, decimal cap, int rank, params string[] categories) =>
        new(symbol, cap, rank, 500_000_000m, categories);

    /// <summary>A Deribit-like chain for one underlying: several expiries, strikes every <paramref name="step"/>, BS marks and deltas.</summary>
    public static List<OptionQuote> Chain(string underlying, decimal spot, decimal step, double vol, DateTime asOf, params int[] daysToExpiry)
    {
        var quotes = new List<OptionQuote>();
        foreach (int days in daysToExpiry)
        {
            DateTime expiry = asOf.Date.AddDays(days).AddHours(8);
            double years = (expiry - asOf).TotalDays / 365d;
            for (decimal strike = Math.Round(spot * 0.5m / step) * step; strike <= spot * 2m; strike += step)
            {
                foreach (OptionRight right in new[] { OptionRight.Call, OptionRight.Put })
                {
                    double price = KatalepsisFT.Orbit.Engine.Sleeves.BlackScholes.Price(right, (double)spot, (double)strike, years, vol);
                    double delta = KatalepsisFT.Orbit.Engine.Sleeves.BlackScholes.Delta(right, (double)spot, (double)strike, years, vol);
                    string name = KatalepsisFT.Orbit.Engine.Sleeves.OptionChainTools.InstrumentName(underlying, expiry, strike, right);
                    quotes.Add(new OptionQuote(name, underlying, right, strike, expiry, (decimal)price, (decimal)vol, (decimal)delta, null, null));
                }
            }
        }

        return quotes;
    }

    public static AccountState Account(
        decimal nav = 1_000_000m,
        IReadOnlyDictionary<string, decimal>? spot = null,
        IReadOnlyDictionary<string, decimal>? perp = null,
        IReadOnlyList<OptionPositionState>? options = null,
        IReadOnlyList<string>? constituents = null,
        DateTime? lastRebalance = null
    ) =>
        new()
        {
            NavUsd = nav,
            SpotWeights = spot ?? new Dictionary<string, decimal>(),
            PerpWeights = perp ?? new Dictionary<string, decimal>(),
            Options = options ?? [],
            CurrentConstituents = constituents ?? [],
            LastRebalanceAt = lastRebalance,
            PeakNavUsd = nav,
        };

    public static ModelDefinition StaticDefinition(params (string Asset, decimal Weight)[] weights) =>
        new()
        {
            Rule = ModelRules.Static,
            Weights = weights.ToDictionary(w => w.Asset, w => w.Weight),
        };

    public static void ShouldSumToOne(this TargetPortfolio target) =>
        Shouldly.ShouldBeTestExtensions.ShouldBe(target.SpotWeights.Values.Sum(), 1m);

    public static void ShouldBeValid(this TargetPortfolio target)
    {
        target.ShouldSumToOne();
        foreach (decimal weight in target.SpotWeights.Values)
        {
            Shouldly.ShouldBeTestExtensions.ShouldBeGreaterThanOrEqualTo(weight, 0m);
        }
    }

    public static decimal Weight(this TargetPortfolio target, string asset) => target.SpotWeights.GetValueOrDefault(asset);

    public static decimal Truncate(decimal value) => WeightMath.Truncate(value);
}
