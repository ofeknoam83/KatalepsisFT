using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.DirectIndexing;

/// <summary>
/// Direct indexing: one client's own version of an index. Written here; Katalepsis sends an excluded asset's weight
/// to cash whatever the model. For an account that follows an index model that is not what the client asked for:
/// they want the index without the asset. So here the exclusion goes into the index rule itself (the next asset in
/// rank takes the place and the weights are worked out again), and a cap on one asset hands its excess to the other
/// constituents in proportion. Accounts on any other kind of model keep the Katalepsis behaviour.
/// </summary>
public static class DirectIndex
{
    /// <summary>True for a model whose spot targets come from an index rule.</summary>
    public static bool Applies(ModelDefinition definition) => definition.Rule == ModelRules.Index && definition.Index is not null;

    /// <summary>The same index with <paramref name="excluded"/> added to its excluded tickers. The parent is not changed.</summary>
    public static ModelDefinition Personalise(ModelDefinition parent, IEnumerable<string> excluded)
    {
        if (!Applies(parent))
        {
            return parent;
        }

        List<string> extra = excluded
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim().ToUpperInvariant())
            .Where(a => !parent.Index!.Exclude.Contains(a, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (extra.Count == 0)
        {
            return parent;
        }

        ModelDefinition own = RiaJson.Deserialize<ModelDefinition>(RiaJson.Serialize(parent));
        // Only Exclude changes. A themed index's whitelist (Include) is left whole: an empty whitelist means "any
        // asset", so taking a client's exclusions out of it would, once all of a theme was excluded, open the index
        // to the whole market. Exclude is applied after the whitelist, so the excluded assets stay out either way.
        own.Index!.Exclude.AddRange(extra);
        return own;
    }

    /// <summary>
    /// Holds each capped asset at its cap and shares what was cut among the other constituents in proportion to their
    /// weights, again and again until no cap is broken. The index's own cap on any one constituent
    /// (<paramref name="indexCap"/>) holds for those that receive. What cannot be placed goes to cash.
    /// </summary>
    public static void ApplyCaps(Dictionary<string, decimal> spot, IReadOnlyDictionary<string, decimal> maxWeights, string cashAsset, decimal indexCap = 1m)
    {
        bool IsCash(string asset) => string.Equals(asset, cashAsset, StringComparison.OrdinalIgnoreCase);
        var own = maxWeights.Where(c => c.Value >= 0m && c.Value < 1m).ToDictionary(c => c.Key, c => c.Value, StringComparer.OrdinalIgnoreCase);
        if (!spot.Keys.Any(a => !IsCash(a) && own.TryGetValue(a, out decimal cap) && spot[a] > cap))
        {
            return;
        }

        decimal shared = indexCap > 0m && indexCap < 1m ? indexCap : 1m;
        decimal CapOf(string asset) => Math.Min(shared, own.TryGetValue(asset, out decimal cap) ? cap : 1m);

        var full = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int round = 0; round <= spot.Count; round++)
        {
            // The small allowance keeps an asset that already sits on its cap from being cut by rounding.
            List<string> over = spot.Keys.Where(a => !IsCash(a) && !full.Contains(a) && spot[a] > CapOf(a) + 0.0000001m).ToList();
            if (over.Count == 0)
            {
                return;
            }

            decimal excess = 0m;
            foreach (string asset in over)
            {
                excess += spot[asset] - CapOf(asset);
                spot[asset] = CapOf(asset);
                full.Add(asset);
            }

            List<string> takers = spot.Keys.Where(a => !IsCash(a) && !full.Contains(a) && spot[a] > 0m && spot[a] < CapOf(a)).ToList();
            decimal takersTotal = takers.Sum(a => spot[a]);
            if (takersTotal <= 0m)
            {
                string cash = spot.Keys.FirstOrDefault(IsCash) ?? cashAsset;
                spot[cash] = spot.GetValueOrDefault(cash) + excess;
                return;
            }

            foreach (string asset in takers)
            {
                spot[asset] += excess * spot[asset] / takersTotal;
            }
        }
    }
}
