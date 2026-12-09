// Copied from Katalepsis Horizen.Ria/Engine/Sleeves/PerpSleeveCalculators.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Engine.Common;

namespace KatalepsisFT.Orbit.Engine.Sleeves;

/// <summary>Known perp sleeve modes. The calculator key is "perp:" + mode.</summary>
public static class PerpModes
{
    public const string Prefix = "perp:";
    public const string Basis = "basis";
    public const string TrendHedge = "trend_hedge";
    public const string DrawdownHedge = "drawdown_hedge";
    public const string FundingOverlay = "funding_overlay";
}

/// <summary>
/// Perp hedges of the spot sleeve. Perp weights are signed fractions of NAV; |perp| is limited to
/// MaxGrossPerAsset × the asset's spot weight. The cash sleeve stays in place as margin.
/// </summary>
public abstract class PerpHedgeCalculatorBase : SleeveCalculatorBase
{
    protected abstract string Mode { get; }

    public override string Key => PerpModes.Prefix + Mode;

    public override void Apply(ModelDefinition definition, MarketSnapshot market, AccountState account, TargetPortfolio target)
    {
        PerpSleeve sleeve = definition.Perp ?? new PerpSleeve { Mode = Mode };
        decimal hedgeRatio = Math.Clamp(sleeve.HedgeRatio, 0m, 1m);
        target.Explanation["perp_mode"] = Mode;
        target.Explanation["perp_hedge_ratio"] = Fmt.Num(hedgeRatio, 2);
        foreach (string asset in Assets(sleeve, target, definition.CashAsset))
        {
            decimal spot = target.SpotWeights.GetValueOrDefault(asset);
            if (spot <= 0m)
            {
                target.Explanation[Fmt.Key(asset, "perp")] = "no spot position to hedge";
                continue;
            }

            bool hedge = ShouldHedge(asset, sleeve, market, account, target.Explanation);
            decimal weight = hedge ? -hedgeRatio * spot : 0m;
            decimal limit = Math.Max(0m, sleeve.MaxGrossPerAsset) * spot;
            if (Math.Abs(weight) > limit)
            {
                weight = -limit;
                target.Explanation[Fmt.Key(asset, "perp_limited")] = $"max gross {Fmt.Num(sleeve.MaxGrossPerAsset, 2)}x spot";
            }

            weight = WeightMath.Truncate(weight);
            if (weight != 0m)
            {
                target.PerpWeights[asset] = weight;
            }

            target.Explanation[Fmt.Key(asset, "perp_weight")] = Fmt.Pct(weight, 2);
        }
    }

    /// <summary>True when <paramref name="asset"/> should be hedged now. Adds the signals to <paramref name="explanation"/>.</summary>
    protected abstract bool ShouldHedge(
        string asset,
        PerpSleeve sleeve,
        MarketSnapshot market,
        AccountState account,
        Dictionary<string, string> explanation
    );

    /// <summary>The sleeve's assets, or every non-cash spot asset when the sleeve lists none.</summary>
    private static IEnumerable<string> Assets(PerpSleeve sleeve, TargetPortfolio target, string cashAsset) =>
        sleeve.Assets.Count > 0
            ? sleeve.Assets.Distinct(StringComparer.OrdinalIgnoreCase)
            : target.SpotWeights.Keys.Where(a => !CashAssets.IsCash(a, cashAsset) && target.SpotWeights[a] > 0m).OrderBy(a => a, StringComparer.Ordinal).ToList();
}

/// <summary>"perp:basis": always short hedgeRatio × spot weight (delta-neutral at hedgeRatio 1; earns funding).</summary>
public sealed class PerpBasisCalculator : PerpHedgeCalculatorBase
{
    protected override string Mode => PerpModes.Basis;

    protected override bool ShouldHedge(string asset, PerpSleeve sleeve, MarketSnapshot market, AccountState account, Dictionary<string, string> explanation)
    {
        decimal? funding = MarketView.Funding(market, asset);
        if (funding is not null)
        {
            explanation[Fmt.Key(asset, "funding_7d_ann")] = Fmt.Pct(funding.Value);
        }

        return true;
    }
}

/// <summary>"perp:trend_hedge": hedge while the close is below SMA(window). No history → no hedge.</summary>
public sealed class PerpTrendHedgeCalculator : PerpHedgeCalculatorBase
{
    protected override string Mode => PerpModes.TrendHedge;

    protected override bool ShouldHedge(string asset, PerpSleeve sleeve, MarketSnapshot market, AccountState account, Dictionary<string, string> explanation)
    {
        int window = Params.GetInt(sleeve.Parameters, 30, "window");
        IReadOnlyList<decimal> closes = MarketView.Closes(market, asset);
        double sma = Indicators.Sma(closes, window);
        double close = closes.Count > 0 ? (double)closes[^1] : double.NaN;
        bool bearish = !double.IsNaN(sma) && !double.IsNaN(close) && close < sma;
        explanation[Fmt.Key(asset, "close")] = Fmt.Num(close, 2);
        explanation[Fmt.Key(asset, $"sma{window}")] = Fmt.Num(sma, 2);
        explanation[Fmt.Key(asset, "trend")] = double.IsNaN(sma) ? "unknown (history too short)" : bearish ? "down (hedged)" : "up";
        return bearish;
    }
}

/// <summary>
/// "perp:drawdown_hedge": on when the drawdown from the lookback high reaches drawdownTrigger, off once the close is within
/// drawdownRelease of the high; in between the current state (a short perp in AccountState.PerpWeights) is kept.
/// </summary>
public sealed class PerpDrawdownHedgeCalculator : PerpHedgeCalculatorBase
{
    /// <summary>A perp weight below −this counts as an existing hedge.</summary>
    public const decimal HedgedThreshold = 0.0001m;

    protected override string Mode => PerpModes.DrawdownHedge;

    protected override bool ShouldHedge(string asset, PerpSleeve sleeve, MarketSnapshot market, AccountState account, Dictionary<string, string> explanation)
    {
        int lookback = Params.GetInt(sleeve.Parameters, 60, "lookback");
        decimal trigger = Params.Get(sleeve.Parameters, 0.15m, "drawdownTrigger", "trigger");
        decimal release = Params.Get(sleeve.Parameters, 0.05m, "drawdownRelease", "release");
        double drawdown = Indicators.DrawdownFromHigh(MarketView.Closes(market, asset), lookback);
        bool hedged = account.PerpWeights.Any(kv =>
            string.Equals(kv.Key, asset, StringComparison.OrdinalIgnoreCase) && kv.Value < -HedgedThreshold
        );
        bool wasHedged = hedged;
        if (!double.IsNaN(drawdown))
        {
            double depth = -drawdown;
            if (!hedged && depth >= (double)trigger)
            {
                hedged = true;
            }
            else if (hedged && depth <= (double)release)
            {
                hedged = false;
            }
        }

        explanation[Fmt.Key(asset, $"drawdown_{lookback}d_high")] = Fmt.Pct(drawdown);
        explanation[Fmt.Key(asset, "drawdown_trigger")] = Fmt.Pct(trigger);
        explanation[Fmt.Key(asset, "drawdown_release")] = Fmt.Pct(release);
        explanation[Fmt.Key(asset, "hedge_state")] = (wasHedged, hedged) switch
        {
            (false, true) => "switched on",
            (true, false) => "switched off",
            (true, true) => "on (kept)",
            _ => "off",
        };
        return hedged;
    }
}

/// <summary>"perp:funding_overlay": short hedgeRatio × spot weight where 7-day annualised funding is above fundingThreshold.</summary>
public sealed class PerpFundingOverlayCalculator : PerpHedgeCalculatorBase
{
    protected override string Mode => PerpModes.FundingOverlay;

    protected override bool ShouldHedge(string asset, PerpSleeve sleeve, MarketSnapshot market, AccountState account, Dictionary<string, string> explanation)
    {
        decimal threshold = Params.Get(sleeve.Parameters, 0.15m, "fundingThreshold", "threshold");
        decimal? funding = MarketView.Funding(market, asset);
        explanation[Fmt.Key(asset, "funding_7d_ann")] = funding is null ? "n/a (no perp data)" : Fmt.Pct(funding.Value);
        bool on = funding is not null && funding.Value > threshold;
        if (on)
        {
            explanation[Fmt.Key(asset, "funding_overlay")] = $"on (above {Fmt.Pct(threshold)})";
        }

        return on;
    }
}
