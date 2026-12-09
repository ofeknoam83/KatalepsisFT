// Copied from Katalepsis Horizen.Ria/Execution/MarketInputs.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine;
using Microsoft.Extensions.Logging;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>
/// Loads the market snapshot for a model, merging in the snapshots of overlay base models and prices for held
/// assets the model does not mention (so they can be valued and sold).
/// </summary>
public sealed class MarketSnapshotLoader(IMarketSnapshotProvider provider, ILogger<MarketSnapshotLoader> logger)
{
    public async Task<MarketSnapshot> LoadAsync(
        ModelDefinition definition,
        IEnumerable<ModelDefinition> baseDefinitions,
        IEnumerable<string> heldAssets,
        CancellationToken cancellationToken
    )
    {
        MarketSnapshot snapshot = await provider.GetAsync(definition, cancellationToken);
        foreach (ModelDefinition baseDefinition in baseDefinitions)
        {
            snapshot = Merge(snapshot, await provider.GetAsync(baseDefinition, cancellationToken));
        }

        List<string> missing = heldAssets
            .Select(RiaAssets.Normalize)
            .Where(a => RiaAssets.PriceUsd(snapshot.Prices, a) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (missing.Count > 0)
        {
            try
            {
                snapshot = Merge(snapshot, await provider.GetAsync(PricesOnly(definition, missing), cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The provider answers all-or-nothing: one asset without a listed pair would leave every other held asset
                // unpriced too, so fall back to one request per asset and keep what can be priced.
                logger.LogWarning(ex, "RIA: prices for held assets {Assets} could not be loaded together; trying one by one.", string.Join(",", missing));
                foreach (string asset in missing)
                {
                    try
                    {
                        snapshot = Merge(snapshot, await provider.GetAsync(PricesOnly(definition, [asset]), cancellationToken));
                    }
                    catch (Exception single) when (single is not OperationCanceledException)
                    {
                        logger.LogWarning(single, "RIA: no price for held asset {Asset}.", asset);
                    }
                }
            }
        }

        return snapshot;
    }

    private static ModelDefinition PricesOnly(ModelDefinition definition, List<string> assets) =>
        new()
        {
            Rule = ModelRules.Static,
            CashAsset = definition.CashAsset,
            Weights = new Dictionary<string, decimal> { [definition.CashAsset] = 1m },
            Universe = assets,
            Rebalance = definition.Rebalance,
        };

    public static MarketSnapshot Merge(MarketSnapshot primary, MarketSnapshot extra) =>
        new()
        {
            AsOf = primary.AsOf == default ? extra.AsOf : primary.AsOf,
            Prices = Union(primary.Prices, extra.Prices),
            DailyCloses = LongestSeries(primary.DailyCloses, extra.DailyCloses),
            MarketCaps = primary.MarketCaps.Count > 0 ? primary.MarketCaps : extra.MarketCaps,
            FundingAnnualized = Union(primary.FundingAnnualized, extra.FundingAnnualized),
            OptionChain = primary
                .OptionChain.Concat(extra.OptionChain)
                .GroupBy(q => q.InstrumentName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList(),
            VolatilityIndex = Union(primary.VolatilityIndex, extra.VolatilityIndex),
        };

    /// <summary>Per asset, the series with more history: both end at the latest close, so the longer one contains the shorter.</summary>
    private static Dictionary<string, IReadOnlyList<decimal>> LongestSeries(
        IReadOnlyDictionary<string, IReadOnlyList<decimal>> a,
        IReadOnlyDictionary<string, IReadOnlyList<decimal>> b
    )
    {
        Dictionary<string, IReadOnlyList<decimal>> result = Union(a, b);
        foreach ((string key, IReadOnlyList<decimal> series) in b)
        {
            if (result.TryGetValue(key, out IReadOnlyList<decimal>? current) && series.Count > current.Count)
            {
                result[key] = series;
            }
        }

        return result;
    }

    private static Dictionary<string, T> Union<T>(IReadOnlyDictionary<string, T> a, IReadOnlyDictionary<string, T> b)
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, T value) in a)
        {
            result[key] = value;
        }

        foreach ((string key, T value) in b)
        {
            result.TryAdd(key, value);
        }

        return result;
    }
}

public static class AccountStateBuilder
{
    /// <summary>Engine view of the account: weights in the model's naming, perps as signed fractions of NAV, parsed option positions.</summary>
    public static AccountState Build(AccountValuation valuation, ModelDefinition definition, DateTime? lastRebalanceAt, decimal peakNavUsd)
    {
        decimal nav = valuation.NavUsd;
        Dictionary<string, decimal> spot = AccountValuator.SpotWeightsForModel(valuation, definition.CashAsset);
        var perps = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach ((string asset, decimal quantity) in valuation.PerpQuantities)
        {
            if (quantity != 0 && nav > 0 && valuation.Prices.TryGetValue(asset, out decimal price))
            {
                perps[asset] = quantity * price / nav;
            }
        }

        var options = new List<OptionPositionState>();
        foreach ((string name, decimal quantity) in valuation.OptionQuantities)
        {
            OptionInstrumentNames.Parsed? parsed = OptionInstrumentNames.TryParse(name);
            if (quantity != 0 && parsed is not null)
            {
                options.Add(new OptionPositionState(name, parsed.Underlying, parsed.Right, parsed.Strike, parsed.Expiry, quantity));
            }
        }

        string modelCash = RiaAssets.Normalize(definition.CashAsset);
        return new AccountState
        {
            NavUsd = nav,
            SpotWeights = spot,
            PerpWeights = perps,
            Options = options,
            CurrentConstituents = spot.Where(x => x.Value > 0.0001m && !string.Equals(x.Key, modelCash, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal).ToList(),
            LastRebalanceAt = lastRebalanceAt,
            PeakNavUsd = Math.Max(peakNavUsd, nav),
        };
    }
}
