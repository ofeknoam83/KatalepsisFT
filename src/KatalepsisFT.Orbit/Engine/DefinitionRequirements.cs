// Copied from Katalepsis Horizen.Ria/Engine/DefinitionRequirements.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine.Common;
using KatalepsisFT.Orbit.Engine.Sleeves;

namespace KatalepsisFT.Orbit.Engine;

/// <summary>
/// What market data a definition needs (overlays included through the resolver). Used by the live snapshot provider and
/// the historical loader so that only the needed data is fetched; backtests can use <see cref="HistoryDays"/> as warm-up.
/// </summary>
public sealed class DefinitionRequirements
{
    private static readonly string[] WindowParameters = ["window", "fast", "slow", "lookback"];

    /// <summary>Non-cash assets that need a price and daily closes (weights, universe, perp assets, option underlyings).</summary>
    public IReadOnlyList<string> SpotAssets { get; init; } = [];

    public string CashAsset { get; init; } = "USDC";

    /// <summary>Daily closes needed for the longest window of the definition (plus a small margin).</summary>
    public int HistoryDays { get; init; } = 2;

    /// <summary>Index rules when the definition (or its base) is an index; market caps are needed then.</summary>
    public IndexRules? Index { get; init; }

    /// <summary>Assets that need perp funding. Empty with <see cref="FundingForAllSpotAssets"/> true means every spot asset.</summary>
    public IReadOnlyList<string> FundingAssets { get; init; } = [];

    public bool FundingForAllSpotAssets { get; init; }

    /// <summary>Option underlyings (chain + volatility index needed).</summary>
    public IReadOnlyList<string> OptionUnderlyings { get; init; } = [];

    /// <summary>Base model codes that could not be resolved (their data is not fetched).</summary>
    public IReadOnlyList<string> UnresolvedBaseModels { get; init; } = [];

    public bool NeedsMarketCaps => Index is not null;

    public static DefinitionRequirements For(ModelDefinition definition, Func<string, ModelDefinition?>? resolver)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var assets = new List<string>();
        var unresolved = new List<string>();
        int days = 2;
        IndexRules? index = null;
        ModelDefinition? current = definition;
        for (int depth = 0; current is not null && depth < 5; depth++)
        {
            AddAssets(assets, current.Weights.Keys, definition.CashAsset, current.CashAsset);
            AddAssets(assets, current.Universe, definition.CashAsset, current.CashAsset);
            days = Math.Max(days, Math.Max(MaxWindow(current.Parameters), DefaultRuleWindow(current.Rule)) + 1);
            if (string.Equals(current.Rule, ModelRules.Index, StringComparison.OrdinalIgnoreCase))
            {
                index ??= current.Index ?? new IndexRules();
            }

            if (!string.Equals(current.Rule, ModelRules.Overlay, StringComparison.OrdinalIgnoreCase) || current.BaseModelCode is null)
            {
                break;
            }

            ModelDefinition? next = resolver?.Invoke(current.BaseModelCode);
            if (next is null)
            {
                unresolved.Add(current.BaseModelCode);
            }

            current = next;
        }

        var funding = new List<string>();
        bool fundingForAll = false;
        if (definition.Perp is not null)
        {
            AddAssets(assets, definition.Perp.Assets, definition.CashAsset, definition.CashAsset);
            AddAssets(funding, definition.Perp.Assets, definition.CashAsset, definition.CashAsset);
            fundingForAll = definition.Perp.Assets.Count == 0;
            days = Math.Max(days, Math.Max(MaxWindow(definition.Perp.Parameters), DefaultPerpWindow(definition.Perp.Mode)) + 1);
        }

        var underlyings = new List<string>();
        if (definition.Options is not null)
        {
            AddAssets(assets, [definition.Options.Underlying], definition.CashAsset, definition.CashAsset);
            AddAssets(underlyings, [definition.Options.Underlying], definition.CashAsset, definition.CashAsset);
            days = Math.Max(days, 31);
        }

        return new DefinitionRequirements
        {
            SpotAssets = assets,
            CashAsset = definition.CashAsset,
            HistoryDays = days + 5,
            Index = index,
            FundingAssets = funding,
            FundingForAllSpotAssets = fundingForAll,
            OptionUnderlyings = underlyings,
            UnresolvedBaseModels = unresolved,
        };
    }

    /// <summary>
    /// Lookback a rule uses when its definition sets no window parameter. Must match the defaults in
    /// SpotRuleCalculators (covered by DefinitionRequirementsTests).
    /// </summary>
    internal static int DefaultRuleWindow(string? rule) =>
        rule?.ToLowerInvariant() switch
        {
            ModelRules.VolTarget or ModelRules.TrendMa or ModelRules.RiskParity => 30,
            ModelRules.MinVariance => 60,
            ModelRules.DualMomentum => 90,
            _ => 0,
        };

    /// <summary>Lookback a perp sleeve uses without an explicit window (must match PerpSleeveCalculators).</summary>
    internal static int DefaultPerpWindow(string? mode) =>
        mode?.ToLowerInvariant() switch
        {
            PerpModes.TrendHedge => 30,
            PerpModes.DrawdownHedge => 60,
            _ => 0,
        };

    private static int MaxWindow(IReadOnlyDictionary<string, decimal> parameters) =>
        WindowParameters.Select(p => Params.GetInt(parameters, 0, p)).DefaultIfEmpty(0).Max();

    private static void AddAssets(List<string> target, IEnumerable<string> assets, string cashAsset, string otherCash)
    {
        foreach (string raw in assets)
        {
            string asset = raw.Trim().ToUpperInvariant();
            if (asset.Length == 0 || CashAssets.IsCash(asset, cashAsset) || CashAssets.IsCash(asset, otherCash))
            {
                continue;
            }

            if (!target.Contains(asset))
            {
                target.Add(asset);
            }
        }
    }
}
