// Copied from Katalepsis Horizen.Ria/Demo/DemoMarket.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Demo;

/// <summary>SplitMix64: a tiny, fully deterministic generator (System.Random's seeded output is not a documented contract).</summary>
internal sealed class DemoRandom(ulong seed)
{
    private ulong _state = seed;

    public double NextDouble() => (Next() >> 11) * (1.0 / (1UL << 53));

    /// <summary>Standard normal via Box-Muller.</summary>
    public double NextGaussian()
    {
        double u1 = Math.Max(NextDouble(), 1e-12);
        double u2 = NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    private ulong Next()
    {
        ulong z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>FNV-1a of a string: a stable seed (string.GetHashCode is randomised per process).</summary>
    public static ulong Seed(string text)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }

        return hash;
    }
}

/// <summary>Illustrative asset profile for demo data only (fictional "current" levels, not market data).</summary>
internal sealed record DemoAsset(
    string Symbol,
    decimal AnchorPrice,
    double AnnualVol,
    double Correlation,
    double AnnualDrift,
    decimal MarketCapUsd,
    decimal FundingAnnualized,
    string Category
);

/// <summary>Weekly synthetic price paths with BTC-like volatility and a shared market factor. No network calls.</summary>
internal sealed class DemoMarket
{
    public static readonly IReadOnlySet<string> CashAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "USDC", "USDT", "USD", "DAI" };

    public static readonly IReadOnlyList<DemoAsset> Assets =
    [
        new("BTC", 104_000m, 0.55, 1.00, 0.35, 2_050_000_000_000m, 0.09m, "layer1"),
        new("ETH", 3_900m, 0.70, 0.85, 0.30, 470_000_000_000m, 0.11m, "layer1"),
        new("XRP", 2.40m, 0.85, 0.65, 0.20, 140_000_000_000m, 0.08m, "payments"),
        new("BNB", 690m, 0.55, 0.70, 0.20, 100_000_000_000m, 0.06m, "exchange"),
        new("SOL", 185m, 0.90, 0.80, 0.30, 90_000_000_000m, 0.17m, "layer1"),
        new("TRX", 0.27m, 0.60, 0.55, 0.15, 25_000_000_000m, 0.05m, "layer1"),
        new("ADA", 0.85m, 0.85, 0.75, 0.15, 30_000_000_000m, 0.07m, "layer1"),
        new("AVAX", 32m, 0.95, 0.78, 0.15, 13_000_000_000m, 0.10m, "layer1"),
        new("LINK", 19m, 0.90, 0.75, 0.20, 12_000_000_000m, 0.09m, "oracle"),
        new("SUI", 3.60m, 1.05, 0.70, 0.30, 11_000_000_000m, 0.19m, "layer1"),
        new("TON", 5.20m, 0.80, 0.55, 0.10, 13_000_000_000m, 0.06m, "layer1"),
        new("DOT", 6.50m, 0.85, 0.75, 0.05, 10_000_000_000m, 0.06m, "layer0"),
        new("LTC", 95m, 0.75, 0.75, 0.10, 7_000_000_000m, 0.05m, "payments"),
        new("BCH", 480m, 0.80, 0.72, 0.10, 9_500_000_000m, 0.05m, "payments"),
        new("NEAR", 4.80m, 0.95, 0.75, 0.15, 6_000_000_000m, 0.08m, "layer1"),
        new("APT", 9.50m, 1.00, 0.72, 0.10, 5_000_000_000m, 0.09m, "layer1"),
        new("UNI", 9.20m, 0.95, 0.72, 0.10, 5_500_000_000m, 0.08m, "defi"),
        new("AAVE", 260m, 0.95, 0.70, 0.25, 4_000_000_000m, 0.10m, "defi"),
        new("XLM", 0.38m, 0.80, 0.65, 0.10, 11_500_000_000m, 0.05m, "payments"),
        new("HBAR", 0.24m, 0.95, 0.65, 0.15, 9_000_000_000m, 0.07m, "layer1"),
        new("ICP", 9.80m, 1.00, 0.65, 0.05, 4_600_000_000m, 0.06m, "layer1"),
        new("ETC", 26m, 0.80, 0.70, 0.05, 3_900_000_000m, 0.05m, "layer1"),
        new("MKR", 1_850m, 0.85, 0.65, 0.10, 1_700_000_000m, 0.07m, "defi"),
        new("LDO", 1.60m, 1.05, 0.70, 0.05, 1_400_000_000m, 0.08m, "defi"),
        new("CRV", 0.75m, 1.10, 0.65, 0.05, 1_000_000_000m, 0.09m, "defi"),
        new("DOGE", 0.21m, 1.00, 0.70, 0.10, 31_000_000_000m, 0.12m, "meme"),
        new("WBTC", 104_000m, 0.55, 1.00, 0.35, 13_000_000_000m, 0m, "wrapped"),
        new("USDT", 1m, 0, 0, 0, 140_000_000_000m, 0m, "stablecoin"),
        new("USDC", 1m, 0, 0, 0, 60_000_000_000m, 0m, "stablecoin"),
    ];

    private static readonly Dictionary<string, DemoAsset> BySymbol = Assets.ToDictionary(a => a.Symbol, StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, decimal[]> _prices = new(StringComparer.OrdinalIgnoreCase);
    private readonly double[] _factor;

    // Changed from Katalepsis: the market can be given real weekly prices and market caps (see DemoMarketSource).
    // An asset it has no real prices for keeps its invented path, and is then left out of index models.
    private readonly DemoMarketData? _real;

    public DemoMarket(int points, DemoMarketData? real = null)
    {
        _real = real is not null && real.WeeklyPrices.Values.All(p => p.Length == points) ? real : null;
        Points = points;
        var rng = new DemoRandom(20_261_027UL);
        _factor = Enumerable.Range(0, Math.Max(points - 1, 0)).Select(_ => rng.NextGaussian()).ToArray();
    }

    public int Points { get; }

    /// <summary>True when the prices are real ones.</summary>
    public bool IsReal => _real is not null;

    /// <summary>True when this asset's path is a real one (cash always is: it is worth one).</summary>
    public bool HasRealPrices(string symbol) => CashAssets.Contains(symbol) || (_real is not null && _real.WeeklyPrices.ContainsKey(symbol));

    /// <summary>
    /// The assets an index model chooses from. On real data: every asset with real prices, at its real market cap,
    /// in the categories the engine uses. Otherwise the invented list.
    /// </summary>
    public IReadOnlyList<DemoAsset> IndexUniverse()
    {
        if (_real is null)
        {
            return Assets;
        }

        return _real
            .MarketCaps.Values.Select(c =>
            {
                DemoAsset profile = Profile(c.Symbol);
                string category = c.Categories.Count > 0 ? c.Categories[0] : profile.Category is "stablecoin" or "wrapped" or "meme" ? "other" : profile.Category;
                return profile with { MarketCapUsd = c.MarketCapUsd, Category = category };
            })
            .ToList();
    }

    public static DemoAsset Profile(string symbol) =>
        BySymbol.TryGetValue(symbol, out DemoAsset? a) ? a : new DemoAsset(symbol.ToUpperInvariant(), 10m, 0.95, 0.65, 0.10, 500_000_000m, 0.08m, "other");

    /// <summary>Weekly USD prices, oldest first; the last point is the asset's anchor price.</summary>
    public decimal[] Prices(string symbol)
    {
        if (_prices.TryGetValue(symbol, out decimal[]? cached))
        {
            return cached;
        }

        if (_real is not null && _real.WeeklyPrices.TryGetValue(symbol, out decimal[]? real))
        {
            _prices[symbol] = real;
            return real;
        }

        DemoAsset asset = Profile(symbol);
        var path = new decimal[Points];
        if (CashAssets.Contains(symbol) || asset.AnnualVol <= 0)
        {
            Array.Fill(path, 1m);
            _prices[symbol] = path;
            return path;
        }

        var rng = new DemoRandom(DemoRandom.Seed(asset.Symbol));
        double weeklyVol = asset.AnnualVol / Math.Sqrt(52);
        double weeklyDrift = asset.AnnualDrift / 52 - asset.AnnualVol * asset.AnnualVol / 104;
        double rho = Math.Clamp(asset.Correlation, 0, 1);
        double price = (double)asset.AnchorPrice;
        path[Points - 1] = asset.AnchorPrice;
        for (int t = Points - 2; t >= 0; t--)
        {
            double shock = rho * _factor[t] + Math.Sqrt(1 - rho * rho) * rng.NextGaussian();
            double logReturn = weeklyDrift + weeklyVol * shock;
            price /= Math.Exp(logReturn);
            path[t] = RoundPrice((decimal)price);
        }

        _prices[symbol] = path;
        return path;
    }

    public decimal Price(string symbol, int week) => Prices(symbol)[week];

    /// <summary>Simple return from week t-1 to week t (0 for t = 0).</summary>
    public decimal Return(string symbol, int week)
    {
        if (week <= 0)
        {
            return 0m;
        }

        decimal[] p = Prices(symbol);
        return p[week - 1] == 0 ? 0m : p[week] / p[week - 1] - 1m;
    }

    /// <summary>Simple moving average of the weekly closes ending at <paramref name="week"/>.</summary>
    public decimal MovingAverage(string symbol, int week, int length)
    {
        decimal[] p = Prices(symbol);
        int from = Math.Max(0, week - length + 1);
        return p[from..(week + 1)].Average();
    }

    public static decimal RoundPrice(decimal price) =>
        price >= 1000m ? Math.Round(price, 2)
        : price >= 1m ? Math.Round(price, 4)
        : Math.Round(price, 6);
}
