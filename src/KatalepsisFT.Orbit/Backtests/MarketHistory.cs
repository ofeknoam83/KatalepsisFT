// Copied from Katalepsis Horizen.Ria/Backtests/MarketHistory.cs at commit 9847e4f.
using System.Collections;
using System.Globalization;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>
/// Point-in-time view of a <see cref="HistoricalDataset"/>: forward-filled prices, zero-copy close windows, trailing funding,
/// volatility (index or realised fallback) and the latest market-cap ranking at or before a day. Nothing after day i is visible.
/// </summary>
internal sealed class MarketHistory
{
    private const int RealisedVolWindow = 30;
    private const int FundingWindow = 7;
    private const int VolIndexStaleDays = 3;

    private static readonly HashSet<string> Stablecoins = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "USDC", "USDT", "DAI", "FDUSD", "TUSD", "BUSD", "PYUSD", "USDE", "USDP",
    };

    private static readonly OptionRight[] Rights = [OptionRight.Call, OptionRight.Put];

    private readonly HistoricalDataset _data;
    private readonly string _cashAsset;
    private readonly Dictionary<string, decimal?[]> _filled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, decimal?[]> _raw = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, decimal[]> _compact = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int[]> _compactCount = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(DateTime AsOf, IReadOnlyList<AssetMarketCap> Ranking)> _caps;

    public MarketHistory(HistoricalDataset data, string cashAsset)
    {
        _data = data;
        _cashAsset = cashAsset;
        Dates = data.Dates;
        foreach ((string asset, decimal?[] closes) in data.Closes)
        {
            if (IsCash(asset))
            {
                continue;
            }

            int n = Dates.Count;
            var raw = new decimal?[n];
            var filled = new decimal?[n];
            var counts = new int[n];
            var compact = new List<decimal>(n);
            decimal? last = null;
            for (int i = 0; i < n; i++)
            {
                decimal? value = i < closes.Length && closes[i] is > 0m ? closes[i] : null;
                raw[i] = value;
                if (value is not null)
                {
                    last = value;
                    compact.Add(value.Value);
                }

                filled[i] = last;
                counts[i] = compact.Count;
            }

            _raw[asset] = raw;
            _filled[asset] = filled;
            _compact[asset] = compact.ToArray();
            _compactCount[asset] = counts;
        }

        _caps = data.MarketCaps.OrderBy(c => c.AsOf).ToList();
    }

    public IReadOnlyList<DateTime> Dates { get; }

    public IEnumerable<string> RiskyAssets => _raw.Keys;

    public bool IsCash(string asset) =>
        string.Equals(asset, _cashAsset, StringComparison.OrdinalIgnoreCase) || Stablecoins.Contains(asset);

    public bool HasSeries(string asset) => IsCash(asset) || _raw.ContainsKey(asset);

    /// <summary>Close of day i, forward-filled over gaps; 1 for cash; null before the asset's first close.</summary>
    public decimal? Price(string asset, int i)
    {
        if (IsCash(asset))
        {
            return 1m;
        }

        return _filled.TryGetValue(asset, out decimal?[]? filled) ? filled[i] : null;
    }

    /// <summary>True when the asset has a real (not forward-filled) close on day i.</summary>
    public bool HasClose(string asset, int i) =>
        IsCash(asset) || (_raw.TryGetValue(asset, out decimal?[]? raw) && raw[i] is not null);

    public IReadOnlyDictionary<string, decimal> PricesAt(int i)
    {
        var prices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [_cashAsset] = 1m };
        foreach ((string asset, decimal?[] filled) in _filled)
        {
            if (filled[i] is decimal p)
            {
                prices[asset] = p;
            }
        }

        return prices;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<decimal>> ClosesUpTo(int i)
    {
        var closes = new Dictionary<string, IReadOnlyList<decimal>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string asset, decimal[] compact) in _compact)
        {
            int count = _compactCount[asset][i];
            if (count > 0)
            {
                closes[asset] = new PrefixView(compact, count);
            }
        }

        return closes;
    }

    /// <summary>Daily funding of day i (annualised), null when unknown.</summary>
    public decimal? Funding(string asset, int i) =>
        _data.FundingAnnualized.TryGetValue(asset, out decimal?[]? series) && i < series.Length ? series[i] : null;

    /// <summary>Trailing 7-day average of the known daily funding values (annualised), per asset.</summary>
    public IReadOnlyDictionary<string, decimal> TrailingFundingAt(int i)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach ((string asset, decimal?[] series) in _data.FundingAnnualized)
        {
            decimal sum = 0m;
            int count = 0;
            for (int k = Math.Max(0, i - FundingWindow + 1); k <= i && k < series.Length; k++)
            {
                if (series[k] is decimal f)
                {
                    sum += f;
                    count++;
                }
            }

            if (count > 0)
            {
                result[asset] = sum / count;
            }
        }

        return result;
    }

    /// <summary>Volatility-index value of day i (the last value of up to 3 days back), null when unknown.</summary>
    public decimal? VolatilityIndex(string underlying, int i)
    {
        if (!_data.VolatilityIndex.TryGetValue(underlying, out decimal?[]? series))
        {
            return null;
        }

        for (int k = Math.Min(i, series.Length - 1); k >= 0 && k >= i - VolIndexStaleDays; k--)
        {
            if (series[k] is decimal v && v > 0m)
            {
                return v;
            }
        }

        return null;
    }

    public IReadOnlyDictionary<string, decimal> VolatilityIndexAt(int i)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (string underlying in _data.VolatilityIndex.Keys)
        {
            if (VolatilityIndex(underlying, i) is decimal v)
            {
                result[underlying] = v;
            }
        }

        return result;
    }

    /// <summary>Annualised (√365) standard deviation of the last 30 daily simple returns up to day i; null with fewer than 10 returns.</summary>
    public double? RealisedVolatility(string asset, int i, int window = RealisedVolWindow)
    {
        double? daily = DailyVolatility(asset, i, window);
        return daily * Math.Sqrt(BacktestConstants.DaysPerYear);
    }

    public double? DailyVolatility(string asset, int i, int window = RealisedVolWindow)
    {
        if (!_compact.TryGetValue(asset, out decimal[]? compact))
        {
            return null;
        }

        int count = _compactCount[asset][i];
        int first = Math.Max(1, count - window);
        int n = count - first;
        if (n < 10)
        {
            return null;
        }

        double[] r = new double[n];
        for (int k = first; k < count; k++)
        {
            r[k - first] = (double)(compact[k] / compact[k - 1]) - 1.0;
        }

        double mean = r.Average();
        return Math.Sqrt(r.Sum(x => (x - mean) * (x - mean)) / (n - 1));
    }

    /// <summary>The latest ranking published at or before the given day; empty when none.</summary>
    public IReadOnlyList<AssetMarketCap> MarketCapsAt(DateTime day)
    {
        IReadOnlyList<AssetMarketCap> latest = Array.Empty<AssetMarketCap>();
        foreach ((DateTime asOf, IReadOnlyList<AssetMarketCap> ranking) in _caps)
        {
            if (asOf.Date > day.Date)
            {
                break;
            }

            latest = ranking;
        }

        return latest;
    }

    /// <summary>
    /// Synthetic listed chain priced with <see cref="OptionPricer"/>: weekly Fridays for five weeks and the last Friday of the
    /// next twelve months (08:00 UTC, Deribit style); strikes from 50% to 150% of spot every 2.5%, rounded to a price tick.
    /// </summary>
    public List<OptionQuote> SyntheticChain(string underlying, int i, double atmVolatility, decimal halfSpreadFraction)
    {
        if (Price(underlying, i) is not decimal spotPrice)
        {
            return new List<OptionQuote>();
        }

        double spot = (double)spotPrice;
        DateTime valuation = ValuationTime(i);
        decimal tick = (decimal)Math.Pow(10, Math.Floor(Math.Log10(spot)) - 2);
        var strikes = new SortedSet<decimal>();
        for (int k = 0; k <= 40; k++)
        {
            decimal raw = spotPrice * (0.50m + 0.025m * k);
            decimal strike = Math.Round(raw / tick, MidpointRounding.AwayFromZero) * tick;
            if (strike > 0m)
            {
                strikes.Add(strike);
            }
        }

        var quotes = new List<OptionQuote>();
        string symbol = underlying.ToUpperInvariant();
        List<(decimal Strike, string Label)> strikeLabels = strikes
            .Select(k => (k, k.ToString("0.########", CultureInfo.InvariantCulture)))
            .ToList();
        foreach (DateTime expiry in Expiries(valuation))
        {
            double years = (expiry - valuation).TotalDays / BacktestConstants.DaysPerYear;
            string prefix = $"{symbol}-{ExpiryLabel(expiry)}-";
            foreach ((decimal strike, string strikeLabel) in strikeLabels)
            {
                foreach (OptionRight right in Rights)
                {
                    (double mark, double delta, double iv) = OptionPricer.Quote(right, spot, (double)strike, years, atmVolatility);
                    decimal markUsd = (decimal)mark;
                    quotes.Add(
                        new OptionQuote(
                            string.Concat(prefix, strikeLabel, right == OptionRight.Call ? "-C" : "-P"),
                            underlying,
                            right,
                            strike,
                            expiry,
                            markUsd,
                            (decimal)iv,
                            (decimal)delta,
                            markUsd * (1m - halfSpreadFraction),
                            markUsd * (1m + halfSpreadFraction)
                        )
                    );
                }
            }
        }

        return quotes;
    }

    /// <summary>The close of day i is taken at the end of that UTC day.</summary>
    public DateTime ValuationTime(int i) => DateTime.SpecifyKind(Dates[i].Date.AddDays(1), DateTimeKind.Utc);

    /// <summary>Deribit-style name, e.g. "BTC-27DEC24-70000-C".</summary>
    public static string InstrumentName(string underlying, DateTime expiry, decimal strike, OptionRight right) =>
        string.Concat(
            underlying.ToUpperInvariant(),
            "-",
            ExpiryLabel(expiry),
            "-",
            strike.ToString("0.########", CultureInfo.InvariantCulture),
            right == OptionRight.Call ? "-C" : "-P"
        );

    private static string ExpiryLabel(DateTime expiry) => expiry.ToString("dMMMyy", CultureInfo.InvariantCulture).ToUpperInvariant();

    private static IEnumerable<DateTime> Expiries(DateTime valuation)
    {
        var expiries = new SortedSet<DateTime>();
        DateTime day = valuation.Date;
        DateTime friday = day.AddDays(((int)DayOfWeek.Friday - (int)day.DayOfWeek + 7) % 7).AddHours(8);
        for (int w = 0; w < 5; w++)
        {
            expiries.Add(friday.AddDays(7 * w));
        }

        for (int m = 0; m <= 12; m++)
        {
            DateTime month = new(day.Year, day.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            month = month.AddMonths(m);
            DateTime last = month.AddMonths(1).AddDays(-1);
            DateTime lastFriday = last.AddDays(-(((int)last.DayOfWeek - (int)DayOfWeek.Friday + 7) % 7)).AddHours(8);
            expiries.Add(lastFriday);
        }

        return expiries.Where(e => (e - valuation).TotalHours >= 24).Select(e => DateTime.SpecifyKind(e, DateTimeKind.Utc));
    }

    /// <summary>A list built on first use, so a snapshot only pays for the synthetic option chain when the engine reads it.</summary>
    internal sealed class LazyList<T>(Func<List<T>> build) : IReadOnlyList<T>
    {
        private readonly Lazy<List<T>> _items = new(build, LazyThreadSafetyMode.None);

        public T this[int index] => _items.Value[index];

        public int Count => _items.Value.Count;

        public IEnumerator<T> GetEnumerator() => _items.Value.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A read-only prefix of an array: the close window up to a day without copying.</summary>
    private sealed class PrefixView(decimal[] source, int count) : IReadOnlyList<decimal>
    {
        public decimal this[int index] =>
            (uint)index < (uint)count ? source[index] : throw new ArgumentOutOfRangeException(nameof(index));

        public int Count => count;

        public IEnumerator<decimal> GetEnumerator()
        {
            for (int k = 0; k < count; k++)
            {
                yield return source[k];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
