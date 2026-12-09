// Copied from Katalepsis Horizen.Ria/Features/Models/DefinitionValidator.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Features.Models;

/// <summary>Structural checks of a model definition submitted through the API (the engine checks the rest).</summary>
public static class DefinitionValidator
{
    public static readonly IReadOnlySet<string> Calendars = new HashSet<string> { "daily", "weekly", "monthly", "quarterly" };

    /// <summary>Spot and overlay rules the engine has a calculator for (keys without a "perp:" / "option:" prefix).</summary>
    public static readonly IReadOnlySet<string> Rules = new HashSet<string>
    {
        ModelRules.Static,
        ModelRules.Threshold,
        ModelRules.VolTarget,
        ModelRules.TrendMa,
        ModelRules.DualMomentum,
        ModelRules.RiskParity,
        ModelRules.MinVariance,
        ModelRules.Index,
        ModelRules.Overlay,
    };

    public static readonly IReadOnlySet<string> PerpModes = new HashSet<string>
    {
        "basis",
        "trend_hedge",
        "drawdown_hedge",
        "funding_overlay",
    };

    /// <summary>Only covered or long structures: client SMAs never hold naked short options.</summary>
    public static readonly IReadOnlySet<string> OptionStrategies = new HashSet<string>
    {
        "covered_call",
        "collar",
        "buffer",
        "cash_secured_put",
        "tail_hedge",
    };

    public const decimal WeightTolerance = 0.0001m;

    public static string? Validate(ModelDefinition? d) => Prepare(d).Error;

    /// <summary>
    /// The canonical copy of <paramref name="d"/> and the validation error of that copy (null when valid). The engine looks
    /// assets up by exact key, so tickers are upper-cased and the keys it dispatches on (rule, perp mode, option strategy)
    /// lower-cased before anything is stored. The input is not changed.
    /// </summary>
    public static (ModelDefinition? Definition, string? Error) Prepare(ModelDefinition? d)
    {
        if (d is null)
        {
            return (null, "A model definition is required.");
        }

        if (d.Weights?.Keys.GroupBy(k => k.Trim(), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) == true)
        {
            return (null, "Weights list the same asset more than once (tickers are not case-sensitive).");
        }

        ModelDefinition canonical = Canonical(d);
        return (canonical, Check(canonical));
    }

    private static ModelDefinition Canonical(ModelDefinition d)
    {
        ModelDefinition c = RiaJson.Deserialize<ModelDefinition>(RiaJson.Serialize(d));
        c.Rule = Lower(c.Rule);
        c.CashAsset = Upper(c.CashAsset);
        c.Weights = (c.Weights ?? []).ToDictionary(kv => Upper(kv.Key), kv => kv.Value);
        c.Universe = Tickers(c.Universe);
        if (c.Index is { } index)
        {
            index.Include = Tickers(index.Include);
            index.Exclude = Tickers(index.Exclude);
            index.Weighting = string.IsNullOrWhiteSpace(index.Weighting) ? "cap" : Lower(index.Weighting);
            index.Reconstitution = string.IsNullOrWhiteSpace(index.Reconstitution) ? "monthly" : Lower(index.Reconstitution);
        }

        if (c.Perp is { } perp)
        {
            perp.Mode = Lower(perp.Mode);
            perp.Assets = Tickers(perp.Assets);
        }

        if (c.Options is { } options)
        {
            options.Strategy = Lower(options.Strategy);
            options.Underlying = Upper(options.Underlying);
        }

        return c;
    }

    private static string Upper(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;

    private static string Lower(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;

    private static List<string> Tickers(List<string>? values) => (values ?? []).Select(Upper).ToList();

    private static string? Check(ModelDefinition d)
    {
        if (string.IsNullOrWhiteSpace(d.Rule) || d.Rule.Length > 64)
        {
            return "The definition needs a rule (at most 64 characters).";
        }

        if (!Rules.Contains(d.Rule))
        {
            return $"Unknown rule '{d.Rule}'. Supported: {string.Join(", ", Rules.Order())}.";
        }

        if (string.IsNullOrWhiteSpace(d.CashAsset) || !CashAssets.UsdStablecoins.Contains(d.CashAsset.Trim()))
        {
            // The engine values the cash asset at exactly 1 USD, so only USD cash assets are supported.
            return $"The cash asset must be a USD stablecoin ({string.Join(", ", CashAssets.UsdStablecoins.Order())}).";
        }

        string? tickers =
            Common.InputRules.Tickers(d.Weights.Keys, "Weights")
            ?? Common.InputRules.Tickers(d.Universe, "Universe")
            ?? Common.InputRules.Tickers(d.Index?.Include, "Index include list")
            ?? Common.InputRules.Tickers(d.Index?.Exclude, "Index exclude list")
            ?? Common.InputRules.Tickers(d.Perp?.Assets, "Perp assets")
            ?? (d.Options is { } o ? Common.InputRules.Tickers([o.Underlying], "Option underlying") : null);
        if (tickers is not null)
        {
            return tickers;
        }

        if (d.Parameters.Count > Common.InputRules.MaxListSize || (d.Perp?.Parameters.Count ?? 0) > Common.InputRules.MaxListSize)
        {
            return $"At most {Common.InputRules.MaxListSize} parameters.";
        }

        if (d.Weights.Any(w => string.IsNullOrWhiteSpace(w.Key) || w.Value < 0 || w.Value > 1))
        {
            return "Weights must be between 0 and 1 and keyed by asset.";
        }

        if (d.Weights.Count > 0 && Math.Abs(d.Weights.Values.Sum() - 1m) > WeightTolerance)
        {
            return "Weights must sum to 1 (cash included).";
        }

        if (d.Rule == ModelRules.Overlay && string.IsNullOrWhiteSpace(d.BaseModelCode))
        {
            return "An overlay model needs a base model code.";
        }

        if (d.Rule == ModelRules.Index && d.Index is null)
        {
            return "An index model needs index rules.";
        }

        if (d.Index is { } index && (index.Count is < 1 or > 100 || index.CapWeight is <= 0 or > 1 || index.CashWeight is < 0 or >= 1))
        {
            return "Index rules: count 1-100, cap weight in (0, 1], cash weight in [0, 1).";
        }

        if (d.Index is { } rules)
        {
            // The engine falls back silently (cap weighting, monthly) on names it does not know.
            if (!IndexWeightings.Contains(rules.Weighting))
            {
                return $"Index weighting must be one of {string.Join(", ", IndexWeightings.Order())}.";
            }

            if (!Calendars.Contains(rules.Reconstitution))
            {
                return "Index reconstitution must be daily, weekly, monthly or quarterly.";
            }

            if (rules.BufferRanks is < 0 or > 100)
            {
                return "Index buffer ranks must be between 0 and 100.";
            }
        }

        if ((WindowError(d.Parameters, "Rule") ?? WindowError(d.Perp?.Parameters, "Perp")) is { } windowError)
        {
            return windowError;
        }

        if (d.Rebalance.Band is < 0 or > 0.5m)
        {
            return "The rebalance band must be between 0 and 0.5.";
        }

        if (!Calendars.Contains(d.Rebalance.Calendar))
        {
            return "The rebalance calendar must be daily, weekly, monthly or quarterly.";
        }

        if (d.Rebalance.MinTradeUsd < 0 || d.Rebalance.TwapMinutes is < 0 or > 1440)
        {
            return "Minimum trade must be non-negative and the TWAP window 0-1440 minutes.";
        }

        if (d.Constraints.MaxWeightPerAsset is <= 0 or > 1)
        {
            return "Max weight per asset must be in (0, 1].";
        }

        if (d.Perp is { } perp)
        {
            if (!PerpModes.Contains(perp.Mode))
            {
                return $"Unknown perp sleeve mode '{perp.Mode}'.";
            }

            if (perp.HedgeRatio is < 0 or > 1 || perp.MaxGrossPerAsset is < 0 or > 1)
            {
                return "Perp hedge ratio and max gross per asset must be between 0 and 1 (never more than 1x).";
            }

            if (perp.MinMarginHeadroom is < 0 or > 1)
            {
                return "Perp minimum margin headroom must be between 0 and 1.";
            }
        }

        if (d.Options is { } options)
        {
            if (!OptionStrategies.Contains(options.Strategy))
            {
                return $"Option strategy '{options.Strategy}' is not allowed for client SMAs.";
            }

            if (options.TenorDays is < 1 or > 400 || options.Coverage is <= 0 or > 1)
            {
                return "Option tenor must be 1-400 days and coverage in (0, 1] (never naked).";
            }

            if (options.RollDaysBeforeExpiry < 0 || options.RollDaysBeforeExpiry >= options.TenorDays)
            {
                return "Option roll days must be at least 0 and below the tenor.";
            }

            // A moneyness at or below 0 picks the lowest strike of the chain; a delta outside (0, 1) matches nothing.
            foreach ((string name, decimal? value) in new[]
            {
                ("call moneyness", options.CallMoneyness),
                ("put moneyness", options.PutMoneyness),
                ("buffer floor moneyness", options.BufferFloorMoneyness),
            })
            {
                if (value is <= 0 or > 5)
                {
                    return $"Option {name} must be in (0, 5].";
                }
            }

            foreach ((string name, decimal? value) in new[] { ("call delta", options.CallDelta), ("put delta", options.PutDelta) })
            {
                if (value is <= 0 or >= 1)
                {
                    return $"Option {name} must be in (0, 1).";
                }
            }

            if (options.BudgetPerYear is < 0 or > 1)
            {
                return "Option budget per year must be between 0 and 1.";
            }
        }

        return null;
    }

    public static readonly IReadOnlySet<string> IndexWeightings = new HashSet<string> { "cap", "equal", "sqrt_cap" };

    /// <summary>Names of day-count parameters; the engine needs that many closes, and the market-data client serves at most 1000.</summary>
    private static readonly string[] WindowParameters = ["window", "fast", "slow", "lookback"];

    public const int MaxWindowDays = 900;

    private static string? WindowError(Dictionary<string, decimal>? parameters, string what)
    {
        foreach ((string key, decimal value) in parameters ?? [])
        {
            if (WindowParameters.Contains(key, StringComparer.OrdinalIgnoreCase) && (value < 1 || value > MaxWindowDays || value != Math.Floor(value)))
            {
                return $"{what} parameter '{key}' must be a whole number of days between 1 and {MaxWindowDays}.";
            }
        }

        return null;
    }
}
