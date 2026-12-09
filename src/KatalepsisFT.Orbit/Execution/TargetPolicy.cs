// Copied from Katalepsis Horizen.Ria/Execution/TargetPolicy.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>What the firm policy and account restrictions changed in the engine's target.</summary>
public sealed class PolicyOutcome
{
    /// <summary>Target in account naming: the model cash asset is replaced by the account cash asset.</summary>
    public TargetPortfolio Target { get; init; } = new();

    /// <summary>Restricted or excluded assets whose target weight went to cash.</summary>
    public List<string> RestrictedAssets { get; init; } = new();

    /// <summary>All assets the account may not buy (firm restricted list ∪ account exclusions).</summary>
    public HashSet<string> RestrictedSet { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> CappedAssets { get; init; } = new();
    public bool PerpsStripped { get; init; }
    public bool OptionsStripped { get; init; }
}

/// <summary>Applies firm policy and account restrictions to the engine output (pure).</summary>
public static class TargetPolicy
{
    public static PolicyOutcome Apply(
        TargetPortfolio raw,
        string modelCashAsset,
        string accountCashAsset,
        RiaPolicy policy,
        RiaAccountRestrictions restrictions,
        bool derivativesAllowed,
        bool optionsAllowed,
        ProposalKind kind
    )
    {
        string cash = RiaAssets.Normalize(accountCashAsset);
        string modelCash = RiaAssets.Normalize(modelCashAsset);

        var spot = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach ((string asset, decimal weight) in raw.SpotWeights)
        {
            string key = RiaAssets.Normalize(asset);
            if (key == modelCash)
            {
                key = cash;
            }

            spot[key] = spot.GetValueOrDefault(key) + weight;
        }

        var perps = raw.PerpWeights.Where(x => x.Value != 0).ToDictionary(x => RiaAssets.Normalize(x.Key), x => x.Value, StringComparer.OrdinalIgnoreCase);
        var legs = raw.OptionLegs.Where(l => l.Quantity != 0).ToList();

        if (kind == ProposalKind.Liquidation)
        {
            spot = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [cash] = 1m };
            perps.Clear();
            legs.Clear();
        }

        // Long-only spot: negative weights go to cash.
        foreach (string asset in spot.Keys.Where(a => a != cash && spot[a] < 0).ToList())
        {
            spot[cash] = spot.GetValueOrDefault(cash) + spot[asset];
            spot[asset] = 0m;
        }

        var restricted = new HashSet<string>(
            policy.RestrictedAssets.Concat(restrictions.ExcludedAssets).Where(a => !string.IsNullOrWhiteSpace(a)).Select(RiaAssets.Normalize),
            StringComparer.OrdinalIgnoreCase
        );
        restricted.Remove(cash);

        var restrictedApplied = new List<string>();
        foreach (string asset in spot.Keys.Where(a => restricted.Contains(a)).ToList())
        {
            if (spot[asset] > 0)
            {
                restrictedApplied.Add(asset);
                spot[cash] = spot.GetValueOrDefault(cash) + spot[asset];
            }

            spot.Remove(asset);
        }

        foreach (string asset in perps.Keys.Where(restricted.Contains).ToList())
        {
            restrictedApplied.Add($"{asset}-PERP");
            perps.Remove(asset);
        }

        foreach (OptionLegTarget leg in legs.Where(l => restricted.Contains(l.Underlying)).ToList())
        {
            restrictedApplied.Add(OrderBuilder.LegInstrumentName(leg));
            legs.Remove(leg);
        }

        var capped = new List<string>();
        foreach (string asset in spot.Keys.Where(a => a != cash).ToList())
        {
            decimal cap = policy.MaxWeightPerAsset > 0 ? policy.MaxWeightPerAsset : 1m;
            foreach ((string capAsset, decimal accountCap) in restrictions.MaxWeights)
            {
                if (accountCap >= 0 && string.Equals(capAsset, asset, StringComparison.OrdinalIgnoreCase))
                {
                    cap = Math.Min(cap, accountCap);
                }
            }

            if (spot[asset] > cap)
            {
                capped.Add(asset);
                // Perp sleeves size the hedge as a ratio of the spot weight; keep that ratio when the cap lowers the spot.
                if (perps.TryGetValue(asset, out decimal perp))
                {
                    perps[asset] = WeightMath.Truncate(perp * cap / spot[asset]);
                }

                spot[cash] = spot.GetValueOrDefault(cash) + (spot[asset] - cap);
                spot[asset] = cap;
            }
        }

        bool perpsStripped = false;
        if (!(derivativesAllowed && policy.DerivativesAllowed) && perps.Count > 0)
        {
            perps.Clear();
            perpsStripped = true;
        }

        bool optionsStripped = false;
        if (!(optionsAllowed && policy.OptionsAllowed) && legs.Count > 0)
        {
            legs.Clear();
            optionsStripped = true;
        }

        foreach (string asset in spot.Where(x => x.Value == 0 && x.Key != cash).Select(x => x.Key).ToList())
        {
            spot.Remove(asset);
        }

        if (!spot.ContainsKey(cash))
        {
            spot[cash] = 0m;
        }

        return new PolicyOutcome
        {
            Target = new TargetPortfolio
            {
                SpotWeights = spot,
                PerpWeights = perps,
                OptionLegs = legs,
                RebalanceDue = raw.RebalanceDue,
                Explanation = new Dictionary<string, string>(raw.Explanation),
            },
            RestrictedAssets = restrictedApplied,
            RestrictedSet = restricted,
            CappedAssets = capped,
            PerpsStripped = perpsStripped,
            OptionsStripped = optionsStripped,
        };
    }
}
