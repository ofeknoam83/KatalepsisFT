// Copied from Katalepsis Horizen.Ria/Engine/TargetEngine.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine.Calculators;
using KatalepsisFT.Orbit.Engine.Catalogue;
using KatalepsisFT.Orbit.Engine.Common;
using KatalepsisFT.Orbit.Engine.Sleeves;

namespace KatalepsisFT.Orbit.Engine;

/// <summary>
/// The target engine. Pipeline: base rule (overlays resolved through the resolver, else the catalogue) →
/// Constraints.MaxWeightPerAsset (excess to cash; applied before the sleeves so they size from the final spot weights) →
/// perp sleeve → option sleeve (cover checked) → rebalance policy (calendar or band).
/// Pure and deterministic: no I/O, no clock (time comes from <see cref="MarketSnapshot.AsOf"/>).
/// </summary>
public sealed class TargetEngine : ITargetEngine
{
    private const int MaxOverlayDepth = 4;

    /// <summary>Relative change in an option leg's quantity that makes a rebalance due (10%).</summary>
    public const decimal OptionQuantityTolerance = 0.10m;

    private readonly Dictionary<string, ITargetCalculator> _calculators;
    private readonly IModelCatalogue? _catalogue;

    public TargetEngine(IEnumerable<ITargetCalculator> calculators, IModelCatalogue? catalogue = null)
    {
        _calculators = new Dictionary<string, ITargetCalculator>(StringComparer.OrdinalIgnoreCase);
        foreach (ITargetCalculator calculator in calculators)
        {
            _calculators.TryAdd(calculator.Key, calculator);
        }

        _catalogue = catalogue;
    }

    public IReadOnlyCollection<string> SupportedKeys => _calculators.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>Every calculator shipped with the engine.</summary>
    public static IReadOnlyList<ITargetCalculator> DefaultCalculators() =>
        [
            new StaticCalculator(),
            new ThresholdCalculator(),
            new VolTargetCalculator(),
            new TrendMaCalculator(),
            new DualMomentumCalculator(),
            new RiskParityCalculator(),
            new MinVarianceCalculator(),
            new IndexCalculator(),
            new OverlayCalculator(),
            new PerpBasisCalculator(),
            new PerpTrendHedgeCalculator(),
            new PerpDrawdownHedgeCalculator(),
            new PerpFundingOverlayCalculator(),
            new CoveredCallCalculator(),
            new CollarCalculator(),
            new BufferCalculator(),
            new CashSecuredPutCalculator(),
            new TailHedgeCalculator(),
        ];

    public static TargetEngine CreateDefault(IModelCatalogue? catalogue = null) => new(DefaultCalculators(), catalogue);

    public TargetPortfolio Calculate(
        ModelDefinition definition,
        MarketSnapshot market,
        AccountState account,
        Func<string, ModelDefinition?>? baseDefinitionResolver = null
    )
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(account);

        TargetPortfolio target = BaseTarget(definition, market, account, baseDefinitionResolver, 0);
        target.RebalanceDue = true;

        decimal capped = WeightMath.CapToCash(target.SpotWeights, definition.CashAsset, definition.Constraints.MaxWeightPerAsset);
        if (capped > 0m)
        {
            target.Explanation["max_weight_per_asset"] = $"{Fmt.Pct(definition.Constraints.MaxWeightPerAsset)} ({Fmt.Pct(capped, 2)} moved to cash)";
        }

        if (definition.Perp is not null)
        {
            Sleeve(PerpModes.Prefix + definition.Perp.Mode).Apply(definition, market, account, target);
        }

        if (definition.Options is not null)
        {
            Sleeve(OptionStrategies.Prefix + definition.Options.Strategy).Apply(definition, market, account, target);
            List<string> violations = OptionCover.Violations(target, account.NavUsd, market, definition.CashAsset);
            if (violations.Count > 0)
            {
                throw new InvalidOperationException("Option sleeve would leave uncovered short options: " + string.Join("; ", violations));
            }
        }

        EnsureSumsToOne(target, definition.CashAsset);
        ApplyRebalancePolicy(definition, market, account, target);
        return target;
    }

    private TargetPortfolio BaseTarget(
        ModelDefinition definition,
        MarketSnapshot market,
        AccountState account,
        Func<string, ModelDefinition?>? resolver,
        int depth
    )
    {
        if (!string.Equals(definition.Rule, ModelRules.Overlay, StringComparison.OrdinalIgnoreCase))
        {
            return Calculator(definition.Rule).Calculate(definition, market, account);
        }

        if (string.IsNullOrWhiteSpace(definition.BaseModelCode))
        {
            throw new EngineDataException("Overlay model has no BaseModelCode.");
        }

        if (depth >= MaxOverlayDepth)
        {
            throw new EngineDataException($"Overlay chain is deeper than {MaxOverlayDepth} levels (at '{definition.BaseModelCode}').");
        }

        ModelDefinition baseDefinition =
            ResolveBase(definition.BaseModelCode, resolver)
            ?? throw new EngineDataException($"Base model '{definition.BaseModelCode}' of the overlay was not found.");
        TargetPortfolio baseTarget = BaseTarget(baseDefinition, market, account, resolver, depth + 1);
        WeightMath.CapToCash(baseTarget.SpotWeights, baseDefinition.CashAsset, baseDefinition.Constraints.MaxWeightPerAsset);
        Dictionary<string, decimal> spot = RenameCash(baseTarget.SpotWeights, baseDefinition.CashAsset, definition.CashAsset);
        var explanation = new Dictionary<string, string> { ["base_model"] = definition.BaseModelCode };
        foreach ((string key, string value) in baseTarget.Explanation)
        {
            explanation[key == "rule" ? "base_rule" : key] = value;
        }

        explanation["rule"] = ModelRules.Overlay;
        return new TargetPortfolio { SpotWeights = spot, Explanation = explanation };
    }

    private ModelDefinition? ResolveBase(string code, Func<string, ModelDefinition?>? resolver) =>
        resolver?.Invoke(code)
        ?? _catalogue?.GetModels().FirstOrDefault(m => string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase))?.Definition;

    private ITargetCalculator Calculator(string key) =>
        _calculators.TryGetValue(key ?? string.Empty, out ITargetCalculator? calculator)
            ? calculator
            : throw new NotSupportedException(
                $"No target calculator for '{key}'. Supported: {string.Join(", ", SupportedKeys)}."
            );

    private ISleeveCalculator Sleeve(string key) =>
        Calculator(key) as ISleeveCalculator ?? throw new NotSupportedException($"'{key}' is not a sleeve calculator.");

    private static Dictionary<string, decimal> RenameCash(Dictionary<string, decimal> weights, string from, string to)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return weights;
        }

        var renamed = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach ((string asset, decimal weight) in weights)
        {
            string key = string.Equals(asset, from, StringComparison.OrdinalIgnoreCase) ? to : asset;
            renamed[key] = renamed.GetValueOrDefault(key) + weight;
        }

        return renamed;
    }

    /// <summary>Guarantees Σ spot weights = 1 exactly (cash absorbs rounding) and no negative spot weight.</summary>
    private static void EnsureSumsToOne(TargetPortfolio target, string cashAsset)
    {
        foreach (string asset in target.SpotWeights.Keys.ToList())
        {
            if (target.SpotWeights[asset] < 0m)
            {
                throw new InvalidOperationException($"Negative spot weight for {asset}.");
            }
        }

        decimal risky = target
            .SpotWeights.Where(kv => !string.Equals(kv.Key, cashAsset, StringComparison.OrdinalIgnoreCase))
            .Sum(kv => kv.Value);
        if (risky > 1m)
        {
            throw new InvalidOperationException("Risky spot weights exceed 1.");
        }

        target.SpotWeights[cashAsset] = 1m - risky;
    }

    private static void ApplyRebalancePolicy(ModelDefinition definition, MarketSnapshot market, AccountState account, TargetPortfolio target)
    {
        RebalancePolicy policy = definition.Rebalance ?? new RebalancePolicy();
        bool thresholdRule = string.Equals(definition.Rule, ModelRules.Threshold, StringComparison.OrdinalIgnoreCase);
        bool calendarDue = !thresholdRule && RebalanceCalendar.IsDue(policy.Calendar, market.AsOf, account.LastRebalanceAt);
        decimal spotDrift = Drift.MaxSpotDrift(target.SpotWeights, account.SpotWeights, definition.CashAsset);
        decimal perpDrift = Drift.MaxPerpDrift(target.PerpWeights, account.PerpWeights);
        decimal drift = Math.Max(spotDrift, perpDrift);
        // A threshold model may name its band as a parameter (shown as threshold_band by its calculator).
        decimal band = thresholdRule ? Params.Get(definition.Parameters, policy.Band, "band") : policy.Band;
        bool bandBreached = drift > band;
        string? optionChange = OptionChange(target.OptionLegs, account.Options);

        target.RebalanceDue = calendarDue || bandBreached || optionChange is not null;
        target.Explanation["calendar"] = thresholdRule
            ? $"{RebalanceCalendar.Normalize(policy.Calendar)} check (threshold: band only)"
            : RebalanceCalendar.Normalize(policy.Calendar);
        target.Explanation["calendar_due"] = Fmt.YesNo(calendarDue);
        target.Explanation["max_drift"] = Fmt.Pct(drift, 2);
        target.Explanation["band"] = Fmt.Pct(band, 2);
        if (optionChange is not null)
        {
            target.Explanation["option_change"] = optionChange;
        }

        target.Explanation["rebalance_due"] = Fmt.YesNo(target.RebalanceDue);
        target.Explanation["as_of"] = market.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>Why the option legs differ from the current positions (new/closed legs or a quantity change above 10%), or null.</summary>
    private static string? OptionChange(IReadOnlyList<OptionLegTarget> legs, IReadOnlyList<OptionPositionState> current)
    {
        static (string, OptionRight, decimal, DateTime, int) Key(string underlying, OptionRight right, decimal strike, DateTime expiry, decimal quantity) =>
            (underlying.ToUpperInvariant(), right, strike, expiry, Math.Sign(quantity));

        var targetByKey = legs
            .Where(l => l.Quantity != 0m)
            .GroupBy(l => Key(l.Underlying, l.Right, l.Strike, l.Expiry, l.Quantity))
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var currentByKey = current
            .Where(o => o.Quantity != 0m)
            .GroupBy(o => Key(o.Underlying, o.Right, o.Strike, o.Expiry, o.Quantity))
            .ToDictionary(g => g.Key, g => g.Sum(o => o.Quantity));
        foreach (((string, OptionRight, decimal, DateTime, int) key, decimal quantity) in targetByKey)
        {
            if (!currentByKey.TryGetValue(key, out decimal held))
            {
                return $"open {key.Item1} {key.Item2} {key.Item3.ToString(CultureInfo.InvariantCulture)} {key.Item4:yyyy-MM-dd}";
            }

            if (Math.Abs(quantity - held) > Math.Abs(held) * OptionQuantityTolerance)
            {
                return $"resize {key.Item1} {key.Item2} {key.Item3.ToString(CultureInfo.InvariantCulture)} by more than {Fmt.Pct(OptionQuantityTolerance, 0)}";
            }
        }

        foreach ((string, OptionRight, decimal, DateTime, int) key in currentByKey.Keys)
        {
            if (!targetByKey.ContainsKey(key))
            {
                return $"close {key.Item1} {key.Item2} {key.Item3.ToString(CultureInfo.InvariantCulture)} {key.Item4:yyyy-MM-dd}";
            }
        }

        return null;
    }
}
