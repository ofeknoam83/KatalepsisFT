// Copied from Katalepsis Horizen.Ria/Engine/Sleeves/OptionMath.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Engine.Sleeves;

/// <summary>Black-Scholes (r = 0) prices and deltas. Doubles inside; results converted to decimal by the callers.</summary>
public static class BlackScholes
{
    public static double Price(OptionRight right, double spot, double strike, double years, double vol)
    {
        if (spot <= 0d || strike <= 0d)
        {
            return 0d;
        }

        if (years <= 0d || vol <= 0d)
        {
            return Math.Max(0d, right == OptionRight.Call ? spot - strike : strike - spot);
        }

        double sqrtT = Math.Sqrt(years);
        double d1 = (Math.Log(spot / strike) + 0.5d * vol * vol * years) / (vol * sqrtT);
        double d2 = d1 - vol * sqrtT;
        return right == OptionRight.Call
            ? spot * NormalCdf(d1) - strike * NormalCdf(d2)
            : strike * NormalCdf(-d2) - spot * NormalCdf(-d1);
    }

    public static double Delta(OptionRight right, double spot, double strike, double years, double vol)
    {
        if (spot <= 0d || strike <= 0d || years <= 0d || vol <= 0d)
        {
            bool inTheMoney = right == OptionRight.Call ? spot > strike : spot < strike;
            return inTheMoney ? (right == OptionRight.Call ? 1d : -1d) : 0d;
        }

        double d1 = (Math.Log(spot / strike) + 0.5d * vol * vol * years) / (vol * Math.Sqrt(years));
        return right == OptionRight.Call ? NormalCdf(d1) : NormalCdf(d1) - 1d;
    }

    /// <summary>Standard normal CDF (Abramowitz-Stegun 7.1.26 erf approximation, |error| &lt; 1.5e-7).</summary>
    public static double NormalCdf(double x)
    {
        double z = Math.Abs(x) / Math.Sqrt(2d);
        double t = 1d / (1d + 0.3275911d * z);
        double erf =
            1d
            - (((((1.061405429d * t - 1.453152027d) * t) + 1.421413741d) * t - 0.284496736d) * t + 0.254829592d)
                * t
                * Math.Exp(-z * z);
        return x >= 0d ? 0.5d * (1d + erf) : 0.5d * (1d - erf);
    }
}

/// <summary>Expiry, strike, naming and premium helpers for the option sleeves (Deribit conventions).</summary>
public static class OptionChainTools
{
    /// <summary>Deribit expiries are at 08:00 UTC.</summary>
    public const int ExpiryHourUtc = 8;

    /// <summary>Volatility used when neither the chain, the volatility index nor the price history gives one.</summary>
    public const double DefaultVolatility = 0.60d;

    /// <summary>
    /// The chain expiry of <paramref name="underlying"/> closest to asOf + tenor that is more than rollDays away;
    /// a synthetic Deribit-style expiry (last Friday of a month, 08:00 UTC) when the chain has none.
    /// </summary>
    public static (DateTime Expiry, bool Synthetic) SelectExpiry(
        IReadOnlyList<OptionQuote> chain,
        string underlying,
        DateTime asOf,
        int tenorDays,
        int rollDays
    )
    {
        DateTime wanted = asOf.AddDays(tenorDays);
        DateTime earliest = asOf.AddDays(Math.Max(0, rollDays));
        List<DateTime> expiries = chain
            .Where(q => SameAsset(q.Underlying, underlying) && q.Expiry > earliest)
            .Select(q => q.Expiry)
            .Distinct()
            .ToList();
        if (expiries.Count > 0)
        {
            DateTime best = expiries.OrderBy(e => Math.Abs((e - wanted).Ticks)).ThenByDescending(e => e).First();
            return (best, false);
        }

        return (SyntheticExpiry(asOf, tenorDays, rollDays), true);
    }

    /// <summary>The last Friday (08:00 UTC) of the month before, of, or after asOf + tenor, closest to it and after the roll window.</summary>
    public static DateTime SyntheticExpiry(DateTime asOf, int tenorDays, int rollDays)
    {
        DateTime wanted = asOf.AddDays(tenorDays);
        DateTime earliest = asOf.AddDays(Math.Max(0, rollDays));
        DateTime month = new(wanted.Year, wanted.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        List<DateTime> candidates = Enumerable.Range(-1, 4).Select(m => LastFriday(month.AddMonths(m))).Where(e => e > earliest).ToList();
        return candidates.OrderBy(e => Math.Abs((e - wanted).Ticks)).ThenByDescending(e => e).First();
    }

    public static DateTime LastFriday(DateTime anyDayOfMonth)
    {
        DateTime last = new DateTime(anyDayOfMonth.Year, anyDayOfMonth.Month, 1, ExpiryHourUtc, 0, 0, DateTimeKind.Utc)
            .AddMonths(1)
            .AddDays(-1);
        while (last.DayOfWeek != DayOfWeek.Friday)
        {
            last = last.AddDays(-1);
        }

        return last;
    }

    /// <summary>
    /// Strike for a leg: the chain strike with |delta| closest to <paramref name="targetDelta"/> when deltas exist for that
    /// expiry; otherwise moneyness × spot rounded to the chain's strikes or to Deribit-like increments.
    /// </summary>
    public static (decimal Strike, string Method) SelectStrike(
        IReadOnlyList<OptionQuote> chain,
        string underlying,
        OptionRight right,
        DateTime expiry,
        decimal spot,
        decimal moneyness,
        decimal? targetDelta
    )
    {
        List<OptionQuote> sameExpiry = chain
            .Where(q => SameAsset(q.Underlying, underlying) && q.Right == right && q.Expiry == expiry && q.Strike > 0m)
            .ToList();
        if (targetDelta is not null)
        {
            OptionQuote? byDelta = sameExpiry
                .Where(q => q.Delta is not null)
                .OrderBy(q => Math.Abs(Math.Abs(q.Delta!.Value) - Math.Abs(targetDelta.Value)))
                .ThenBy(q => q.Strike)
                .FirstOrDefault();
            if (byDelta is not null)
            {
                return (byDelta.Strike, $"delta {Fmt.Num(byDelta.Delta!.Value, 2)}");
            }
        }

        decimal raw = spot * moneyness;
        if (sameExpiry.Count > 0)
        {
            decimal nearest = sameExpiry.Select(q => q.Strike).OrderBy(k => Math.Abs(k - raw)).ThenBy(k => k).First();
            return (nearest, $"moneyness {Fmt.Num(moneyness, 2)} (chain strike)");
        }

        return (RoundStrike(underlying, raw), $"moneyness {Fmt.Num(moneyness, 2)}");
    }

    /// <summary>Strike increment used without a chain: BTC 1000, ETH 50, otherwise half a power of ten below the price.</summary>
    public static decimal StrikeIncrement(string underlying, decimal price)
    {
        if (SameAsset(underlying, "BTC"))
        {
            return 1000m;
        }

        if (SameAsset(underlying, "ETH"))
        {
            return 50m;
        }

        if (price <= 0m)
        {
            return 1m;
        }

        int exponent = (int)Math.Floor(Math.Log10((double)price)) - 1;
        decimal power = exponent >= 0 ? Pow10(exponent) : 1m / Pow10(-exponent);
        return power / 2m;
    }

    public static decimal RoundStrike(string underlying, decimal value)
    {
        decimal increment = StrikeIncrement(underlying, value);
        decimal rounded = Math.Round(value / increment, MidpointRounding.AwayFromZero) * increment;
        return rounded > 0m ? rounded : increment;
    }

    /// <summary>Deribit instrument name, e.g. "BTC-27DEC26-120000-C". Non BTC/ETH underlyings use the linear "SOL_USDC-..." form.</summary>
    public static string InstrumentName(string underlying, DateTime expiry, decimal strike, OptionRight right)
    {
        string upper = underlying.ToUpperInvariant();
        string prefix = upper is "BTC" or "ETH" ? upper : $"{upper}_USDC";
        string date = expiry.Day.ToString(CultureInfo.InvariantCulture)
            + expiry.ToString("MMM", CultureInfo.InvariantCulture).ToUpperInvariant()
            + expiry.ToString("yy", CultureInfo.InvariantCulture);
        string strikeText = strike.ToString("0.########", CultureInfo.InvariantCulture).Replace('.', 'd');
        return $"{prefix}-{date}-{strikeText}-{(right == OptionRight.Call ? "C" : "P")}";
    }

    public static OptionQuote? FindQuote(IReadOnlyList<OptionQuote> chain, string underlying, OptionRight right, decimal strike, DateTime expiry) =>
        chain.FirstOrDefault(q => SameAsset(q.Underlying, underlying) && q.Right == right && q.Strike == strike && q.Expiry == expiry);

    /// <summary>Volatility for Black-Scholes: the chain's IV for that quote, else the volatility index, else 30-day realized, else 60%.</summary>
    public static (double Vol, string Source) Volatility(MarketSnapshot market, string underlying)
    {
        decimal? index = MarketView.VolatilityIndex(market, underlying);
        if (index is not null)
        {
            return ((double)index.Value, "volatility index");
        }

        double realized = Indicators.RealizedVol(MarketView.Closes(market, underlying), 30);
        if (!double.IsNaN(realized) && realized > 0d)
        {
            return (realized, "30d realized");
        }

        return (DefaultVolatility, "default 60%");
    }

    /// <summary>Premium per unit of underlying in USD: the chain mark when quoted, else Black-Scholes.</summary>
    public static decimal Premium(
        MarketSnapshot market,
        string underlying,
        OptionRight right,
        decimal strike,
        DateTime expiry,
        decimal spot,
        out bool fromChain
    )
    {
        OptionQuote? quote = FindQuote(market.OptionChain, underlying, right, strike, expiry);
        if (quote is not null && quote.MarkPriceUsd > 0m)
        {
            fromChain = true;
            return quote.MarkPriceUsd;
        }

        fromChain = false;
        double vol = quote?.MarkIv is > 0m ? (double)quote.MarkIv!.Value : Volatility(market, underlying).Vol;
        double years = Math.Max(0d, (expiry - market.AsOf).TotalDays) / Indicators.DaysPerYear;
        return WeightMath.ToDecimal(BlackScholes.Price(right, (double)spot, (double)strike, years, vol));
    }

    public static bool SameAsset(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static decimal Pow10(int exponent)
    {
        decimal result = 1m;
        for (int i = 0; i < exponent; i++)
        {
            result *= 10m;
        }

        return result;
    }
}
