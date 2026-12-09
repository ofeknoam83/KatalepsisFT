// Copied from Katalepsis Horizen.Ria/Engine/Common/EngineSupport.cs at commit 9847e4f.
using System.Globalization;

namespace KatalepsisFT.Orbit.Engine.Common;

/// <summary>Thrown when the market snapshot lacks data a calculator cannot do without (e.g. a price or market caps).</summary>
public sealed class EngineDataException(string message) : InvalidOperationException(message);

/// <summary>Cash-like assets. The model's cash asset and the usual USD stablecoins count as cash and are priced at 1.</summary>
public static class CashAssets
{
    public static readonly IReadOnlySet<string> UsdStablecoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "USD",
        "USDC",
        "USDT",
        "FDUSD",
        "DAI",
        "TUSD",
        "USDE",
        "PYUSD",
        "USDS",
        "USD1",
        "USDP",
        "BUSD",
    };

    public static bool IsCash(string asset, string cashAsset) =>
        string.Equals(asset, cashAsset, StringComparison.OrdinalIgnoreCase) || UsdStablecoins.Contains(asset);
}

/// <summary>Reads numeric parameters by name (case-insensitive, first matching alias wins).</summary>
internal static class Params
{
    public static decimal Get(IReadOnlyDictionary<string, decimal>? parameters, decimal fallback, params string[] keys)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return fallback;
        }

        foreach (string key in keys)
        {
            foreach ((string name, decimal value) in parameters)
            {
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }
        }

        return fallback;
    }

    public static decimal? Find(IReadOnlyDictionary<string, decimal>? parameters, params string[] keys)
    {
        const decimal missing = decimal.MinValue;
        decimal value = Get(parameters, missing, keys);
        return value == missing ? null : value;
    }

    public static int GetInt(IReadOnlyDictionary<string, decimal>? parameters, int fallback, params string[] keys) =>
        (int)Math.Round(Get(parameters, fallback, keys), MidpointRounding.AwayFromZero);
}

/// <summary>Price and history lookups on a <see cref="MarketSnapshot"/>.</summary>
internal static class MarketView
{
    public static IReadOnlyList<decimal> Closes(MarketSnapshot market, string asset)
    {
        if (market.DailyCloses.TryGetValue(asset, out IReadOnlyList<decimal>? closes))
        {
            return closes;
        }

        foreach ((string key, IReadOnlyList<decimal> value) in market.DailyCloses)
        {
            if (string.Equals(key, asset, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return Array.Empty<decimal>();
    }

    public static decimal? TryPrice(MarketSnapshot market, string asset, string cashAsset)
    {
        if (CashAssets.IsCash(asset, cashAsset))
        {
            return 1m;
        }

        foreach ((string key, decimal value) in market.Prices)
        {
            if (string.Equals(key, asset, StringComparison.OrdinalIgnoreCase) && value > 0m)
            {
                return value;
            }
        }

        IReadOnlyList<decimal> closes = Closes(market, asset);
        return closes.Count > 0 && closes[^1] > 0m ? closes[^1] : null;
    }

    public static decimal Price(MarketSnapshot market, string asset, string cashAsset) =>
        TryPrice(market, asset, cashAsset)
        ?? throw new EngineDataException($"The market snapshot has no price for {asset}.");

    public static decimal? Funding(MarketSnapshot market, string asset)
    {
        foreach ((string key, decimal value) in market.FundingAnnualized)
        {
            if (string.Equals(key, asset, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    public static decimal? VolatilityIndex(MarketSnapshot market, string asset)
    {
        foreach ((string key, decimal value) in market.VolatilityIndex)
        {
            if (string.Equals(key, asset, StringComparison.OrdinalIgnoreCase) && value > 0m)
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>Formatting for <see cref="TargetPortfolio.Explanation"/> values.</summary>
internal static class Fmt
{
    public static string Pct(double value, int decimals = 1) =>
        double.IsNaN(value) || double.IsInfinity(value)
            ? "n/a"
            : (value * 100d).ToString($"F{decimals}", CultureInfo.InvariantCulture) + "%";

    public static string Pct(decimal value, int decimals = 1) => Pct((double)value, decimals);

    public static string Num(double value, int decimals = 4) =>
        double.IsNaN(value) || double.IsInfinity(value) ? "n/a" : value.ToString($"F{decimals}", CultureInfo.InvariantCulture);

    public static string Num(decimal value, int decimals = 4) =>
        Math.Round(value, decimals).ToString(CultureInfo.InvariantCulture);

    public static string Usd(decimal value) => value.ToString("N2", CultureInfo.InvariantCulture);

    public static string Key(string asset, string suffix) => $"{asset.ToLowerInvariant()}_{suffix}";

    public static string YesNo(bool value) => value ? "yes" : "no";
}
