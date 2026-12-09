// Copied from Katalepsis Horizen.Ria/Engine/Common/WeightMath.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Engine.Common;

/// <summary>Decimal weight arithmetic. Every target leaves here summing to exactly 1 with the remainder in cash.</summary>
public static class WeightMath
{
    /// <summary>Precision of individual weights; cash takes the exact remainder.</summary>
    public const int Decimals = 10;

    /// <summary>
    /// Builds spot weights from risky weights: negatives are dropped, a risky sum above 1 is scaled down,
    /// and the cash asset receives 1 − Σ risky. Any weight given for the cash asset itself is ignored.
    /// </summary>
    public static Dictionary<string, decimal> WithCash(IEnumerable<KeyValuePair<string, decimal>> risky, string cashAsset)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach ((string asset, decimal weight) in risky)
        {
            if (string.Equals(asset, cashAsset, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result[asset] = result.GetValueOrDefault(asset) + Truncate(Math.Max(0m, weight));
        }

        decimal sum = result.Values.Sum();
        if (sum > 1m)
        {
            foreach (string asset in result.Keys.ToList())
            {
                result[asset] = Truncate(result[asset] / sum);
            }

            sum = result.Values.Sum();
        }

        result[cashAsset] = 1m - sum;
        return result;
    }

    /// <summary>Caps every non-cash weight at <paramref name="maxWeight"/>; the excess goes to cash (not redistributed).</summary>
    public static decimal CapToCash(Dictionary<string, decimal> weights, string cashAsset, decimal maxWeight)
    {
        if (maxWeight >= 1m || maxWeight < 0m)
        {
            return 0m;
        }

        decimal excess = 0m;
        foreach (string asset in weights.Keys.ToList())
        {
            if (string.Equals(asset, cashAsset, StringComparison.OrdinalIgnoreCase) || weights[asset] <= maxWeight)
            {
                continue;
            }

            excess += weights[asset] - maxWeight;
            weights[asset] = maxWeight;
        }

        if (excess > 0m)
        {
            weights[cashAsset] = weights.GetValueOrDefault(cashAsset) + excess;
        }

        return excess;
    }

    /// <summary>
    /// Scales raw (non-negative) scores to sum to <paramref name="total"/> with no weight above <paramref name="cap"/>.
    /// Capped names are fixed at the cap and their excess is redistributed pro rata among the others, iteratively.
    /// When the cap cannot be met (cap × n &lt; total) every name gets total / n.
    /// </summary>
    public static Dictionary<string, decimal> CapAndRedistribute(
        IReadOnlyDictionary<string, decimal> scores,
        decimal cap,
        decimal total = 1m
    )
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (scores.Count == 0 || total <= 0m)
        {
            return result;
        }

        int n = scores.Count;
        if (cap <= 0m || cap * n <= total)
        {
            cap = total / n;
        }

        var fixedAtCap = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, decimal> scaled = new(StringComparer.Ordinal);
        for (int iteration = 0; iteration <= n; iteration++)
        {
            List<string> free = scores.Keys.Where(k => !fixedAtCap.Contains(k)).ToList();
            decimal remaining = total - cap * fixedAtCap.Count;
            decimal freeScore = free.Sum(k => Math.Max(0m, scores[k]));
            scaled.Clear();
            foreach (string asset in free)
            {
                scaled[asset] = freeScore > 0m ? Math.Max(0m, scores[asset]) * remaining / freeScore : remaining / free.Count;
            }

            List<string> violations = scaled.Where(kv => kv.Value > cap).Select(kv => kv.Key).ToList();
            if (violations.Count == 0)
            {
                break;
            }

            fixedAtCap.UnionWith(violations);
        }

        foreach (string asset in scores.Keys)
        {
            result[asset] = Truncate(fixedAtCap.Contains(asset) ? cap : scaled.GetValueOrDefault(asset));
        }

        return result;
    }

    public static decimal Truncate(decimal value) => Math.Round(value, Decimals, MidpointRounding.ToZero);

    /// <summary>Converts doubles from numeric routines back to decimal, guarding against NaN and infinities.</summary>
    public static decimal ToDecimal(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) ? 0m : Truncate((decimal)Math.Clamp(value, -1e12, 1e12));
}
