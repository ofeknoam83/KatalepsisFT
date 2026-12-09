// Copied from Katalepsis Horizen.Ria/Engine/Calculators/SpotRuleCalculators.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Engine.Calculators;

/// <summary>Shared helpers of the spot base rules.</summary>
internal static class SpotRules
{
    /// <summary>Strategic risky weights of the definition (cash excluded). Falls back to an equal-weight universe.</summary>
    public static Dictionary<string, decimal> StrategicRisky(ModelDefinition definition)
    {
        var risky = definition
            .Weights.Where(kv => !string.Equals(kv.Key, definition.CashAsset, StringComparison.OrdinalIgnoreCase) && kv.Value > 0m)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        if (risky.Count > 0 || definition.Universe.Count == 0)
        {
            return risky;
        }

        List<string> universe = RiskyUniverse(definition);
        return universe.ToDictionary(a => a, _ => 1m / universe.Count, StringComparer.Ordinal);
    }

    /// <summary>The definition's risky universe (Universe, else the non-cash weight keys), in definition order.</summary>
    public static List<string> RiskyUniverse(ModelDefinition definition)
    {
        IEnumerable<string> source = definition.Universe.Count > 0 ? definition.Universe : definition.Weights.Keys;
        return source
            .Where(a => !string.Equals(a, definition.CashAsset, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static TargetPortfolio Portfolio(
        ModelDefinition definition,
        IEnumerable<KeyValuePair<string, decimal>> risky,
        Dictionary<string, string> explanation
    ) => new() { SpotWeights = WeightMath.WithCash(risky, definition.CashAsset), Explanation = explanation };

    public static decimal RiskyWeight(ModelDefinition definition, decimal fallback) =>
        Math.Clamp(Params.Get(definition.Parameters, fallback, "riskyWeight", "risky_weight"), 0m, 1m);
}

/// <summary>"static": the definition's weights, remainder in cash.</summary>
public sealed class StaticCalculator : ITargetCalculator
{
    public string Key => ModelRules.Static;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account) =>
        SpotRules.Portfolio(definition, SpotRules.StrategicRisky(definition), new Dictionary<string, string> { ["rule"] = Key });
}

/// <summary>
/// "threshold": static weights, but a trade is only due when any held weight is more than the band away from its target
/// (the calendar alone never triggers a trade).
/// </summary>
public sealed class ThresholdCalculator : ITargetCalculator
{
    public string Key => ModelRules.Threshold;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        decimal band = Params.Get(definition.Parameters, definition.Rebalance.Band, "band");
        TargetPortfolio target = SpotRules.Portfolio(
            definition,
            SpotRules.StrategicRisky(definition),
            new Dictionary<string, string> { ["rule"] = Key }
        );
        decimal drift = Drift.MaxSpotDrift(target.SpotWeights, account.SpotWeights, definition.CashAsset);
        target.RebalanceDue = drift > band;
        target.Explanation["threshold_max_drift"] = Fmt.Pct(drift, 2);
        target.Explanation["threshold_band"] = Fmt.Pct(band, 2);
        return target;
    }
}

/// <summary>"vol_target": scale the strategic risky sleeve so the trailing basket volatility is at most targetVol; rest in cash.</summary>
public sealed class VolTargetCalculator : ITargetCalculator
{
    public string Key => ModelRules.VolTarget;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        decimal targetVol = Params.Get(definition.Parameters, 0.40m, "targetVol", "target_vol");
        int window = Params.GetInt(definition.Parameters, 30, "window");
        Dictionary<string, decimal> risky = SpotRules.StrategicRisky(definition);
        double vol = BasketVol(market, risky, window);
        double scale = double.IsNaN(vol) || vol <= 0d ? 1d : Math.Min(1d, (double)targetVol / vol);
        decimal scaleDecimal = WeightMath.ToDecimal(scale);
        var explanation = new Dictionary<string, string>
        {
            ["rule"] = Key,
            [$"basket_vol_{window}d"] = Fmt.Pct(vol),
            ["target_vol"] = Fmt.Pct(targetVol),
            ["scale"] = Fmt.Num(scale, 2),
        };
        if (double.IsNaN(vol))
        {
            explanation["note"] = $"Fewer than {window + 1} daily closes for the basket; scale kept at 1.";
        }

        return SpotRules.Portfolio(
            definition,
            risky.Select(kv => KeyValuePair.Create(kv.Key, kv.Value * scaleDecimal)),
            explanation
        );
    }

    /// <summary>Annualised volatility of the risky basket with weights normalised to 1 (sample covariance, ddof 1).</summary>
    internal static double BasketVol(MarketSnapshot market, IReadOnlyDictionary<string, decimal> risky, int window)
    {
        List<string> assets = risky.Keys.ToList();
        if (assets.Count == 0)
        {
            return double.NaN;
        }

        double[,]? returns = Indicators.ReturnMatrix(assets.Select(a => MarketView.Closes(market, a)).ToList(), window);
        if (returns is null)
        {
            return double.NaN;
        }

        double total = (double)risky.Values.Sum();
        double[] w = assets.Select(a => (double)risky[a] / total).ToArray();
        double[,] cov = Indicators.Covariance(returns);
        double variance = 0d;
        for (int a = 0; a < w.Length; a++)
        {
            for (int b = 0; b < w.Length; b++)
            {
                variance += w[a] * cov[a, b] * w[b];
            }
        }

        return Math.Sqrt(Math.Max(variance, 0d)) * Math.Sqrt(Indicators.DaysPerYear);
    }
}

/// <summary>
/// "trend_ma": per asset, hold the strategic weight while SMA(fast) &gt; SMA(slow) (or close &gt; SMA(window) when only a
/// window is given); otherwise that weight goes to cash. A missing history keeps the asset on (research semantics).
/// </summary>
public sealed class TrendMaCalculator : ITargetCalculator
{
    public string Key => ModelRules.TrendMa;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        int? fast = (int?)Params.Find(definition.Parameters, "fast");
        int? slow = (int?)Params.Find(definition.Parameters, "slow");
        int window = Params.GetInt(definition.Parameters, 30, "window");
        Dictionary<string, decimal> strategic = SpotRules.StrategicRisky(definition);
        var risky = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var explanation = new Dictionary<string, string> { ["rule"] = Key };
        foreach ((string asset, decimal weight) in strategic)
        {
            IReadOnlyList<decimal> closes = MarketView.Closes(market, asset);
            bool on;
            if (fast is not null && slow is not null)
            {
                double fastSma = Indicators.Sma(closes, fast.Value);
                double slowSma = Indicators.Sma(closes, slow.Value);
                on = double.IsNaN(fastSma) || double.IsNaN(slowSma) || fastSma > slowSma;
                explanation[Fmt.Key(asset, $"sma{fast}")] = Fmt.Num(fastSma, 2);
                explanation[Fmt.Key(asset, $"sma{slow}")] = Fmt.Num(slowSma, 2);
            }
            else
            {
                double sma = Indicators.Sma(closes, window);
                double close = closes.Count > 0 ? (double)closes[^1] : double.NaN;
                on = double.IsNaN(sma) || double.IsNaN(close) || close > sma;
                explanation[Fmt.Key(asset, "close")] = Fmt.Num(close, 2);
                explanation[Fmt.Key(asset, $"sma{window}")] = Fmt.Num(sma, 2);
            }

            explanation[Fmt.Key(asset, "trend")] = on ? "up (hold)" : "down (cash)";
            risky[asset] = on ? weight : 0m;
        }

        return SpotRules.Portfolio(definition, risky, explanation);
    }
}

/// <summary>
/// "dual_momentum": absolute filter (positive lookback return), then the topN passers by return each get one slot
/// (slot = riskyWeight / topN unless "slot" is given). Empty slots stay in cash.
/// </summary>
public sealed class DualMomentumCalculator : ITargetCalculator
{
    public string Key => ModelRules.DualMomentum;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        int lookback = Params.GetInt(definition.Parameters, 90, "lookback");
        int topN = Math.Max(1, Params.GetInt(definition.Parameters, 2, "topN", "top_n"));
        decimal slot = Params.Find(definition.Parameters, "slot") ?? SpotRules.RiskyWeight(definition, 0.70m) / topN;
        slot = Math.Clamp(slot, 0m, 1m / topN);
        List<string> universe = SpotRules.RiskyUniverse(definition);
        var returns = universe.ToDictionary(a => a, a => Indicators.Return(MarketView.Closes(market, a), lookback));
        List<string> selected = universe
            .Where(a => !double.IsNaN(returns[a]) && returns[a] > 0d)
            .OrderByDescending(a => returns[a])
            .ThenBy(a => universe.IndexOf(a))
            .Take(topN)
            .ToList();
        var explanation = new Dictionary<string, string> { ["rule"] = Key };
        foreach (string asset in universe)
        {
            explanation[Fmt.Key(asset, $"return_{lookback}d")] = Fmt.Pct(returns[asset]);
        }

        explanation["selected"] = selected.Count > 0 ? string.Join(", ", selected) : "none (all cash)";
        explanation["slot"] = Fmt.Pct(slot);
        return SpotRules.Portfolio(
            definition,
            universe.Select(a => KeyValuePair.Create(a, selected.Contains(a) ? slot : 0m)),
            explanation
        );
    }
}

/// <summary>"risk_parity": inverse trailing-volatility weights scaled to riskyWeight; equal weights if any volatility is missing.</summary>
public sealed class RiskParityCalculator : ITargetCalculator
{
    public string Key => ModelRules.RiskParity;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        int window = Params.GetInt(definition.Parameters, 30, "window");
        decimal riskyWeight = SpotRules.RiskyWeight(definition, 0.70m);
        List<string> universe = SpotRules.RiskyUniverse(definition);
        var vols = universe.ToDictionary(a => a, a => Indicators.RealizedVol(MarketView.Closes(market, a), window));
        bool fallback = vols.Values.Any(v => double.IsNaN(v) || v <= 0d);
        var inverse = universe.ToDictionary(a => a, a => fallback ? 1d : 1d / vols[a]);
        double total = inverse.Values.Sum();
        var explanation = new Dictionary<string, string> { ["rule"] = Key, ["risky_weight"] = Fmt.Pct(riskyWeight) };
        foreach (string asset in universe)
        {
            explanation[Fmt.Key(asset, $"vol_{window}d")] = Fmt.Pct(vols[asset]);
        }

        if (fallback)
        {
            explanation["note"] = "Volatility missing for at least one asset; equal weights.";
        }

        return SpotRules.Portfolio(
            definition,
            universe.Select(a => KeyValuePair.Create(a, riskyWeight * WeightMath.ToDecimal(inverse[a] / total))),
            explanation
        );
    }
}

/// <summary>
/// "min_variance": long-only minimum-variance weights on a Ledoit-Wolf covariance of the last window returns, capped per
/// asset, scaled to riskyWeight. Equal weights while the window is not full.
/// </summary>
public sealed class MinVarianceCalculator : ITargetCalculator
{
    public string Key => ModelRules.MinVariance;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        int window = Params.GetInt(definition.Parameters, 60, "window");
        decimal cap = Math.Clamp(Params.Get(definition.Parameters, 0.50m, "cap"), 0m, 1m);
        decimal riskyWeight = SpotRules.RiskyWeight(definition, 0.70m);
        List<string> universe = SpotRules.RiskyUniverse(definition);
        var explanation = new Dictionary<string, string>
        {
            ["rule"] = Key,
            ["risky_weight"] = Fmt.Pct(riskyWeight),
            ["cap"] = Fmt.Pct(cap),
        };
        if (universe.Count == 0)
        {
            return SpotRules.Portfolio(definition, [], explanation);
        }

        double[,]? returns = Indicators.ReturnMatrix(universe.Select(a => MarketView.Closes(market, a)).ToList(), window);
        double[] weights;
        if (returns is null)
        {
            weights = universe.Select(_ => 1d / universe.Count).ToArray();
            explanation["note"] = $"Fewer than {window + 1} daily closes; equal weights.";
        }
        else
        {
            weights = Indicators.MinVarianceWeights(Indicators.LedoitWolf(returns), (double)cap);
            explanation["covariance_days"] = window.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Re-apply the cap in decimals so rounding of the solver output can never exceed it.
        Dictionary<string, decimal> scores = universe
            .Select((a, i) => KeyValuePair.Create(a, WeightMath.ToDecimal(Math.Max(weights[i], 0d))))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        Dictionary<string, decimal> capped = WeightMath.CapAndRedistribute(scores, cap);
        foreach (string asset in universe)
        {
            explanation[Fmt.Key(asset, "mv_weight")] = Fmt.Pct(capped[asset]);
        }

        return SpotRules.Portfolio(definition, capped.Select(kv => KeyValuePair.Create(kv.Key, kv.Value * riskyWeight)), explanation);
    }
}

/// <summary>
/// "overlay": the targets of the model named by BaseModelCode. The engine resolves the base; called on its own this
/// calculator can only fall back to the definition's own weights.
/// </summary>
public sealed class OverlayCalculator : ITargetCalculator
{
    public string Key => ModelRules.Overlay;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        if (definition.Weights.Count == 0)
        {
            throw new EngineDataException(
                $"Overlay model needs its base model '{definition.BaseModelCode}' resolved by the target engine."
            );
        }

        return SpotRules.Portfolio(
            definition,
            SpotRules.StrategicRisky(definition),
            new Dictionary<string, string> { ["rule"] = Key, ["base_model"] = definition.BaseModelCode ?? "none" }
        );
    }
}

/// <summary>Drift between target and current weights. Current cash-like balances (USDT, USDC...) count as the model's cash.</summary>
public static class Drift
{
    public static decimal MaxSpotDrift(
        IReadOnlyDictionary<string, decimal> target,
        IReadOnlyDictionary<string, decimal> current,
        string cashAsset
    )
    {
        Dictionary<string, decimal> mapped = MapCash(current, target, cashAsset);
        decimal max = 0m;
        foreach (string asset in target.Keys.Union(mapped.Keys))
        {
            max = Math.Max(max, Math.Abs(target.GetValueOrDefault(asset) - mapped.GetValueOrDefault(asset)));
        }

        return max;
    }

    public static decimal MaxPerpDrift(IReadOnlyDictionary<string, decimal> target, IReadOnlyDictionary<string, decimal> current)
    {
        decimal max = 0m;
        foreach (string asset in target.Keys.Union(current.Keys))
        {
            max = Math.Max(max, Math.Abs(target.GetValueOrDefault(asset) - current.GetValueOrDefault(asset)));
        }

        return max;
    }

    private static Dictionary<string, decimal> MapCash(
        IReadOnlyDictionary<string, decimal> current,
        IReadOnlyDictionary<string, decimal> target,
        string cashAsset
    )
    {
        var mapped = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach ((string asset, decimal weight) in current)
        {
            bool targetHoldsItAsRisky =
                target.ContainsKey(asset) && !string.Equals(asset, cashAsset, StringComparison.OrdinalIgnoreCase);
            string key = !targetHoldsItAsRisky && CashAssets.IsCash(asset, cashAsset) ? cashAsset : asset;
            mapped[key] = mapped.GetValueOrDefault(key) + weight;
        }

        return mapped;
    }
}
