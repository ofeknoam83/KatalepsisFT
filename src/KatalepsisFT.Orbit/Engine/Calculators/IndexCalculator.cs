// Copied from Katalepsis Horizen.Ria/Engine/Calculators/IndexCalculator.cs at commit 9847e4f.
using System.Globalization;
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Engine.Calculators;

/// <summary>Eligibility screen and ranking of an index universe. Shared by the calculator and the market-data providers.</summary>
public static class IndexUniverse
{
    /// <summary>
    /// Eligible assets ordered by market cap (largest first; ties by CMC rank). Excludes the cash asset, any category in
    /// ExcludeCategories, tickers in Exclude, assets outside Include (when set) and assets below the ADV floor.
    /// An unknown ADV (0) passes the screen.
    /// </summary>
    public static List<AssetMarketCap> Eligible(IndexRules rules, IEnumerable<AssetMarketCap> caps, string cashAsset)
    {
        var exclude = new HashSet<string>(rules.Exclude, StringComparer.OrdinalIgnoreCase);
        var include = new HashSet<string>(rules.Include, StringComparer.OrdinalIgnoreCase);
        var excludedCategories = new HashSet<string>(rules.ExcludeCategories, StringComparer.OrdinalIgnoreCase);
        return caps
            .Where(c => c.MarketCapUsd > 0m)
            .Where(c => !CashAssets.IsCash(c.Symbol, cashAsset))
            .Where(c => !exclude.Contains(c.Symbol))
            .Where(c => include.Count == 0 || include.Contains(c.Symbol))
            .Where(c => !c.Categories.Any(excludedCategories.Contains))
            .Where(c => c.AverageDailyVolumeUsd <= 0m || c.AverageDailyVolumeUsd >= rules.MinAverageDailyVolumeUsd)
            .GroupBy(c => c.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(c => c.MarketCapUsd).First())
            .OrderByDescending(c => c.MarketCapUsd)
            .ThenBy(c => c.Rank)
            .ThenBy(c => c.Symbol, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Constituents with the buffer rule. Current constituents stay while their eligible rank ≤ Count + BufferRanks;
    /// newcomers fill free slots in rank order, and a newcomer ranked ≤ Count − BufferRanks displaces the worst-ranked
    /// holder that is outside the top Count. Without current constituents this is simply the top Count.
    /// </summary>
    public static List<AssetMarketCap> Select(IndexRules rules, IReadOnlyList<AssetMarketCap> eligible, IReadOnlyCollection<string> current)
    {
        int count = Math.Max(1, rules.Count);
        var rank = eligible.Select((c, i) => (c.Symbol, Rank: i + 1)).ToDictionary(x => x.Symbol, x => x.Rank, StringComparer.OrdinalIgnoreCase);
        var currentSet = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);
        if (currentSet.Count == 0)
        {
            return eligible.Take(count).ToList();
        }

        int holdUntil = count + Math.Max(0, rules.BufferRanks);
        int strongEntry = Math.Max(1, count - Math.Max(0, rules.BufferRanks));
        List<string> kept = eligible
            .Where(c => currentSet.Contains(c.Symbol) && rank[c.Symbol] <= holdUntil)
            .Select(c => c.Symbol)
            .ToList();
        List<string> strong = eligible
            .Where(c => !currentSet.Contains(c.Symbol) && rank[c.Symbol] <= strongEntry)
            .Select(c => c.Symbol)
            .ToList();
        var selected = kept.Concat(strong).ToList();
        while (selected.Count > count)
        {
            string worst = selected.Where(s => rank[s] > count).OrderByDescending(s => rank[s]).FirstOrDefault()
                ?? selected.OrderByDescending(s => rank[s]).First();
            selected.Remove(worst);
        }

        foreach (AssetMarketCap candidate in eligible)
        {
            if (selected.Count >= count)
            {
                break;
            }

            if (!selected.Contains(candidate.Symbol, StringComparer.OrdinalIgnoreCase))
            {
                selected.Add(candidate.Symbol);
            }
        }

        var chosen = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        return eligible.Where(c => chosen.Contains(c.Symbol)).ToList();
    }
}

/// <summary>
/// "index": rules-based index from <see cref="MarketSnapshot.MarketCaps"/>. Weighting "cap", "sqrt_cap" or "equal" with an
/// iterative cap redistribution, a constituent buffer, reconstitution only on the IndexRules calendar (between
/// reconstitutions the current constituents are re-weighted), and an optional cash weight.
/// </summary>
public sealed class IndexCalculator : ITargetCalculator
{
    public string Key => ModelRules.Index;

    public TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account)
    {
        IndexRules rules = definition.Index ?? new IndexRules();
        if (market.MarketCaps.Count == 0)
        {
            throw new EngineDataException("Index models need a market-cap ranking (MarketSnapshot.MarketCaps is empty).");
        }

        List<AssetMarketCap> eligible = IndexUniverse.Eligible(rules, market.MarketCaps, definition.CashAsset);
        bool reconstitute =
            account.CurrentConstituents.Count == 0
            || RebalanceCalendar.IsDue(rules.Reconstitution, market.AsOf, account.LastRebalanceAt);
        List<AssetMarketCap> constituents;
        if (reconstitute)
        {
            constituents = IndexUniverse.Select(rules, eligible, account.CurrentConstituents);
        }
        else
        {
            var current = new HashSet<string>(account.CurrentConstituents, StringComparer.OrdinalIgnoreCase);
            constituents = eligible.Where(c => current.Contains(c.Symbol)).ToList();
        }

        decimal invested = 1m - Math.Clamp(rules.CashWeight, 0m, 1m);
        var explanation = new Dictionary<string, string>
        {
            ["rule"] = Key,
            ["weighting"] = rules.Weighting,
            ["cap"] = Fmt.Pct(rules.CapWeight),
            ["eligible"] = eligible.Count.ToString(CultureInfo.InvariantCulture),
            ["reconstitution"] = reconstitute ? $"{rules.Reconstitution} (due)" : $"{rules.Reconstitution} (not due: reweight only)",
            ["constituents"] = string.Join(", ", constituents.Select(c => c.Symbol)),
        };
        if (constituents.Count == 0)
        {
            explanation["note"] = "No eligible constituents; the index is held in cash.";
            return SpotRules.Portfolio(definition, [], explanation);
        }

        var scores = constituents.ToDictionary(
            c => c.Symbol,
            c =>
                (rules.Weighting ?? "cap").Trim().ToLowerInvariant() switch
                {
                    "equal" => 1m,
                    "sqrt_cap" => WeightMath.ToDecimal(Math.Sqrt((double)c.MarketCapUsd)),
                    _ => c.MarketCapUsd,
                },
            StringComparer.Ordinal
        );
        Dictionary<string, decimal> weights = WeightMath.CapAndRedistribute(scores, rules.CapWeight, invested);
        foreach (AssetMarketCap constituent in constituents)
        {
            explanation[Fmt.Key(constituent.Symbol, "rank")] = (eligible.IndexOf(constituent) + 1).ToString(CultureInfo.InvariantCulture);
        }

        if (rules.CapWeight * constituents.Count < invested)
        {
            explanation["cap_note"] = "Too few constituents for the cap; equal weights.";
        }

        if (rules.CashWeight > 0m)
        {
            explanation["cash_weight"] = Fmt.Pct(rules.CashWeight);
        }

        return SpotRules.Portfolio(definition, weights, explanation);
    }
}
