// Copied from Katalepsis Horizen.Ria/Demo/DemoTargets.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;

namespace KatalepsisFT.Orbit.Demo;

internal sealed record DemoOptionLeg(string Underlying, OptionRight Right, decimal Moneyness, bool IsShort, decimal Weight, bool CashSecured);

/// <summary>Target of a demo account: spot weights (sum 1, cash included), signed perp weights, option legs.</summary>
internal sealed record DemoTarget(
    string CashAsset,
    Dictionary<string, decimal> Spot,
    Dictionary<string, decimal> Perp,
    List<DemoOptionLeg> Options
);

/// <summary>
/// Illustrative targets for demo data, computed from the model definition and the synthetic demo market only.
/// Deliberately simple and deterministic: the live engine (ITargetEngine) is not used, so seeding never needs market data.
/// </summary>
internal static class DemoTargets
{
    public static DemoTarget For(ModelDefinition d, DemoMarket market, int week, Func<string, ModelDefinition?> resolveBase)
    {
        string cash = string.IsNullOrWhiteSpace(d.CashAsset) ? "USDC" : d.CashAsset;
        Dictionary<string, decimal> spot = Normalize(SpotWeights(d, market, week, resolveBase, depth: 0), cash);
        Dictionary<string, decimal> perp = PerpWeights(d.Perp, spot, market, week);
        List<DemoOptionLeg> options = OptionLegs(d.Options, spot, cash);
        return new DemoTarget(cash, spot, perp, options);
    }

    private static Dictionary<string, decimal> SpotWeights(
        ModelDefinition d,
        DemoMarket market,
        int week,
        Func<string, ModelDefinition?> resolveBase,
        int depth
    )
    {
        string cash = d.CashAsset;
        Dictionary<string, decimal> baseWeights = d.Weights.Count > 0 ? new Dictionary<string, decimal>(d.Weights) : [];
        if (baseWeights.Count == 0 && !string.IsNullOrWhiteSpace(d.BaseModelCode) && depth < 4 && resolveBase(d.BaseModelCode) is { } baseDefinition)
        {
            baseWeights = SpotWeights(baseDefinition, market, week, resolveBase, depth + 1);
        }

        decimal Param(string key, decimal fallback) => d.Parameters.TryGetValue(key, out decimal v) ? v : fallback;
        List<string> universe = d.Universe.Count > 0 ? d.Universe : baseWeights.Keys.Where(k => !IsCash(k, cash)).ToList();

        switch (d.Rule)
        {
            case ModelRules.Index:
                return IndexWeights(d.Index ?? new IndexRules(), cash, market);

            case ModelRules.VolTarget when baseWeights.Count > 0:
            {
                decimal targetVol = Param("targetVol", 0.40m);
                decimal portfolioVol = baseWeights.Where(w => !IsCash(w.Key, cash)).Sum(w => w.Value * (decimal)DemoMarket.Profile(w.Key).AnnualVol);
                decimal scale = portfolioVol <= 0 ? 1m : Math.Min(1m, targetVol / portfolioVol);
                return Scale(baseWeights, scale, cash);
            }

            case ModelRules.DualMomentum when universe.Count > 0:
            {
                int topN = (int)Param("topN", 2);
                decimal slot = Param("slot", 1m / Math.Max(topN, 1));
                int lookbackWeeks = Math.Max(1, (int)Math.Round(Param("lookback", 90) / 7));
                int from = Math.Max(0, week - lookbackWeeks);
                var picks = universe
                    .Select(a => (Asset: a, Momentum: market.Price(a, week) / market.Price(a, from) - 1m))
                    .Where(x => x.Momentum > 0)
                    .OrderByDescending(x => x.Momentum)
                    .Take(topN)
                    .ToList();
                return picks.ToDictionary(p => p.Asset, _ => slot);
            }

            case ModelRules.TrendMa:
            {
                string asset = universe.FirstOrDefault() ?? "BTC";
                int slow = Math.Max(2, (int)Math.Round(Param("slow", 100) / 7));
                bool up = market.Price(asset, week) >= market.MovingAverage(asset, week, slow);
                return up ? new Dictionary<string, decimal> { [asset] = 1m } : [];
            }

            case ModelRules.RiskParity when universe.Count > 0:
            {
                decimal risky = Param("riskyWeight", 1m);
                var inverse = universe.ToDictionary(a => a, a => 1m / (decimal)Math.Max(DemoMarket.Profile(a).AnnualVol, 0.05));
                decimal sum = inverse.Values.Sum();
                return inverse.ToDictionary(kv => kv.Key, kv => kv.Value / sum * risky);
            }

            case ModelRules.MinVariance when universe.Count > 0:
            {
                decimal risky = Param("riskyWeight", 1m);
                decimal cap = Param("cap", 1m);
                var inverseVariance = universe.ToDictionary(
                    a => a,
                    a => 1m / (decimal)Math.Pow(Math.Max(DemoMarket.Profile(a).AnnualVol, 0.05), 2)
                );
                return Cap(inverseVariance, cap).ToDictionary(kv => kv.Key, kv => kv.Value * risky);
            }
        }

        if (baseWeights.Count > 0)
        {
            return baseWeights;
        }

        return universe.Count > 0 ? universe.ToDictionary(a => a, _ => 1m / universe.Count) : [];
    }

    private static Dictionary<string, decimal> IndexWeights(IndexRules rules, string cash, DemoMarket market)
    {
        HashSet<string> excludedCategories = new(rules.ExcludeCategories, StringComparer.OrdinalIgnoreCase);
        HashSet<string> include = new(rules.Include, StringComparer.OrdinalIgnoreCase);
        HashSet<string> exclude = new(rules.Exclude, StringComparer.OrdinalIgnoreCase);
        List<DemoAsset> constituents = market
            .IndexUniverse()
            .Where(a => !excludedCategories.Contains(a.Category) && a.Category != "stablecoin")
            .Where(a => include.Count == 0 || include.Contains(a.Symbol))
            .Where(a => !exclude.Contains(a.Symbol))
            .OrderByDescending(a => a.MarketCapUsd)
            .Take(Math.Max(rules.Count, 1))
            .ToList();
        if (constituents.Count == 0)
        {
            return [];
        }

        Dictionary<string, decimal> raw = rules.Weighting switch
        {
            "equal" => constituents.ToDictionary(a => a.Symbol, _ => 1m),
            "sqrt_cap" => constituents.ToDictionary(a => a.Symbol, a => (decimal)Math.Sqrt((double)a.MarketCapUsd)),
            _ => constituents.ToDictionary(a => a.Symbol, a => a.MarketCapUsd),
        };
        decimal investable = 1m - Math.Clamp(rules.CashWeight, 0m, 1m);
        decimal cap = rules.Weighting == "equal" ? 1m : rules.CapWeight;
        return Cap(raw, cap).ToDictionary(kv => kv.Key, kv => kv.Value * investable);
    }

    /// <summary>Normalises raw scores to weights summing to 1 with no weight above <paramref name="cap"/> (excess redistributed).</summary>
    internal static Dictionary<string, decimal> Cap(Dictionary<string, decimal> raw, decimal cap)
    {
        decimal total = raw.Values.Sum();
        if (total <= 0)
        {
            return [];
        }

        var weights = raw.ToDictionary(kv => kv.Key, kv => kv.Value / total);
        if (cap <= 0 || cap * weights.Count < 1m)
        {
            return weights;
        }

        var capped = new HashSet<string>();
        for (int i = 0; i < weights.Count; i++)
        {
            List<string> over = weights.Where(w => !capped.Contains(w.Key) && w.Value > cap).Select(w => w.Key).ToList();
            if (over.Count == 0)
            {
                break;
            }

            capped.UnionWith(over);
            decimal free = 1m - cap * capped.Count;
            decimal uncappedTotal = weights.Where(w => !capped.Contains(w.Key)).Sum(w => raw[w.Key]);
            foreach (string key in weights.Keys.ToList())
            {
                weights[key] = capped.Contains(key) ? cap : uncappedTotal <= 0 ? 0m : raw[key] / uncappedTotal * free;
            }
        }

        return weights;
    }

    private static Dictionary<string, decimal> PerpWeights(PerpSleeve? sleeve, Dictionary<string, decimal> spot, DemoMarket market, int week)
    {
        var perp = new Dictionary<string, decimal>();
        if (sleeve is null)
        {
            return perp;
        }

        decimal hedge = Math.Clamp(sleeve.HedgeRatio, 0m, 1m);
        List<string> assets = sleeve.Assets.Count > 0 ? sleeve.Assets : spot.Keys.Where(a => !DemoMarket.CashAssets.Contains(a)).ToList();
        decimal Param(string key, decimal fallback) => sleeve.Parameters.TryGetValue(key, out decimal v) ? v : fallback;
        foreach (string asset in assets.Where(spot.ContainsKey))
        {
            bool on = sleeve.Mode switch
            {
                "basis" => true,
                "trend_hedge" => market.Price(asset, week) < market.MovingAverage(asset, week, Math.Max(2, (int)Math.Round(Param("window", 30) / 7))),
                "drawdown_hedge" => DrawdownFromPeak(market, asset, week, Math.Max(2, (int)Math.Round(Param("lookback", 60) / 7)))
                    >= Param("trigger", Param("drawdownTrigger", 0.15m)),
                "funding_overlay" => DemoMarket.Profile(asset).FundingAnnualized >= Param("fundingThreshold", 0.15m),
                _ => false,
            };
            if (on)
            {
                perp[asset] = Math.Round(-spot[asset] * hedge, 6);
            }
        }

        return perp;
    }

    private static decimal DrawdownFromPeak(DemoMarket market, string asset, int week, int lookback)
    {
        decimal[] p = market.Prices(asset);
        decimal peak = p[Math.Max(0, week - lookback)..(week + 1)].Max();
        return peak <= 0 ? 0m : 1m - p[week] / peak;
    }

    private static List<DemoOptionLeg> OptionLegs(OptionSleeve? sleeve, Dictionary<string, decimal> spot, string cash)
    {
        if (sleeve is null)
        {
            return [];
        }

        string u = sleeve.Underlying;
        decimal coverage = Math.Clamp(sleeve.Coverage, 0m, 1m);
        decimal su = spot.GetValueOrDefault(u) * coverage;
        decimal cashWeight = spot.GetValueOrDefault(cash) * coverage;
        return sleeve.Strategy switch
        {
            "covered_call" => [new(u, OptionRight.Call, sleeve.CallMoneyness ?? 1.10m, true, -0.012m * su, false)],
            "collar" =>
            [
                new(u, OptionRight.Put, sleeve.PutMoneyness ?? 0.80m, false, 0.015m * su, false),
                new(u, OptionRight.Call, sleeve.CallMoneyness ?? 1.20m, true, -0.015m * su, false),
            ],
            "buffer" =>
            [
                new(u, OptionRight.Put, sleeve.PutMoneyness ?? 1.00m, false, 0.040m * su, false),
                new(u, OptionRight.Put, sleeve.BufferFloorMoneyness ?? 0.85m, true, -0.018m * su, false),
                new(u, OptionRight.Call, sleeve.CallMoneyness ?? 1.15m, true, -0.022m * su, false),
            ],
            "cash_secured_put" => [new(u, OptionRight.Put, sleeve.PutMoneyness ?? 0.90m, true, -0.010m * cashWeight, true)],
            "tail_hedge" => [new(u, OptionRight.Put, sleeve.PutMoneyness ?? 0.75m, false, 0.003m, false)],
            _ => [],
        };
    }

    private static Dictionary<string, decimal> Scale(Dictionary<string, decimal> weights, decimal scale, string cash) =>
        weights.Where(w => !IsCash(w.Key, cash)).ToDictionary(w => w.Key, w => w.Value * scale);

    private static bool IsCash(string asset, string cash) =>
        string.Equals(asset, cash, StringComparison.OrdinalIgnoreCase) || DemoMarket.CashAssets.Contains(asset);

    /// <summary>Rounds to 4 decimals, drops dust, folds every cash-like asset into <paramref name="cash"/> so the weights sum to exactly 1.</summary>
    private static Dictionary<string, decimal> Normalize(Dictionary<string, decimal> weights, string cash)
    {
        var result = weights
            .Where(w => !IsCash(w.Key, cash) && w.Value > 0.00005m)
            .ToDictionary(w => w.Key.ToUpperInvariant(), w => Math.Round(w.Value, 4));
        decimal risky = result.Values.Sum();
        if (risky > 1m)
        {
            string largest = result.OrderByDescending(w => w.Value).First().Key;
            result[largest] -= risky - 1m;
            risky = 1m;
        }

        if (risky < 1m)
        {
            result[cash] = 1m - risky;
        }

        return result;
    }
}
