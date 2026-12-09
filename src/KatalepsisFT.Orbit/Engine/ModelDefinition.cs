// Copied from Katalepsis Horizen.Ria/Engine/ModelDefinition.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Engine;

/// <summary>
/// The full, versioned definition of a model portfolio (stored as JSON in RiaModelVersion.DefinitionJson).
/// <see cref="Rule"/> selects the target calculator; the optional sleeves add perps or options on top.
/// Weights are fractions of NAV (0..1). Assets are tickers ("BTC"); the cash asset is <see cref="CashAsset"/>.
/// </summary>
public sealed class ModelDefinition
{
    /// <summary>Calculator key, see <see cref="ModelRules"/>.</summary>
    public string Rule { get; set; } = ModelRules.Static;

    /// <summary>Cash sleeve asset as written in the model. Accounts may map it per venue (e.g. USDC → USDT).</summary>
    public string CashAsset { get; set; } = "USDC";

    /// <summary>Static or strategic weights including the cash asset; sum to 1.</summary>
    public Dictionary<string, decimal> Weights { get; set; } = new();

    /// <summary>Risky universe for rules that pick or weight assets themselves (momentum, risk parity...).</summary>
    public List<string> Universe { get; set; } = new();

    /// <summary>Numeric rule parameters, e.g. "targetVol": 0.40, "window": 30, "topN": 2.</summary>
    public Dictionary<string, decimal> Parameters { get; set; } = new();

    /// <summary>Model code whose targets this model starts from (overlays such as "Core Balanced + Tail Hedge").</summary>
    public string? BaseModelCode { get; set; }

    public IndexRules? Index { get; set; }
    public PerpSleeve? Perp { get; set; }
    public OptionSleeve? Options { get; set; }
    public RebalancePolicy Rebalance { get; set; } = new();
    public ModelConstraints Constraints { get; set; } = new();
}

/// <summary>Known values of <see cref="ModelDefinition.Rule"/>.</summary>
public static class ModelRules
{
    public const string Static = "static";
    public const string Threshold = "threshold";
    public const string VolTarget = "vol_target";
    public const string TrendMa = "trend_ma";
    public const string DualMomentum = "dual_momentum";
    public const string RiskParity = "risk_parity";
    public const string MinVariance = "min_variance";
    public const string Index = "index";

    /// <summary>Use the base model's targets unchanged (the sleeve does the work).</summary>
    public const string Overlay = "overlay";
}

/// <summary>Rules-based index construction from a market-cap ranking.</summary>
public sealed class IndexRules
{
    /// <summary>Number of constituents (e.g. 10, 20).</summary>
    public int Count { get; set; } = 10;

    /// <summary>"cap", "equal" or "sqrt_cap".</summary>
    public string Weighting { get; set; } = "cap";

    /// <summary>Maximum weight per constituent (0..1); excess is redistributed iteratively.</summary>
    public decimal CapWeight { get; set; } = 0.25m;

    /// <summary>A current constituent stays until its rank is worse than Count + BufferRanks.</summary>
    public int BufferRanks { get; set; } = 3;

    /// <summary>Minimum 30-day average daily volume in USD on our venues.</summary>
    public decimal MinAverageDailyVolumeUsd { get; set; } = 20_000_000m;

    /// <summary>Theme whitelist (if non-empty only these assets are eligible), e.g. smart-contract platforms.</summary>
    public List<string> Include { get; set; } = new();

    /// <summary>Always excluded tickers (e.g. "BTC" for an ex-BTC index).</summary>
    public List<string> Exclude { get; set; } = new();

    /// <summary>Excluded categories: "stablecoin", "wrapped", "meme".</summary>
    public List<string> ExcludeCategories { get; set; } = new() { "stablecoin", "wrapped", "meme" };

    /// <summary>"monthly" or "quarterly".</summary>
    public string Reconstitution { get; set; } = "monthly";

    /// <summary>Fraction of NAV kept in cash (0 for a fully invested index).</summary>
    public decimal CashWeight { get; set; }
}

/// <summary>Perpetual-futures sleeve. Perp weights are signed fractions of NAV (negative = short).</summary>
public sealed class PerpSleeve
{
    /// <summary>"basis", "trend_hedge", "drawdown_hedge", "funding_overlay" (see PerpModes).</summary>
    public string Mode { get; set; } = "basis";

    /// <summary>Assets the sleeve may trade perps on.</summary>
    public List<string> Assets { get; set; } = new();

    /// <summary>Fraction of the spot position that is hedged when the sleeve is on (0..1).</summary>
    public decimal HedgeRatio { get; set; } = 1m;

    /// <summary>Maximum absolute perp notional per asset as a multiple of that asset's spot value / NAV share.</summary>
    public decimal MaxGrossPerAsset { get; set; } = 1m;

    /// <summary>Proposals are blocked when margin headroom after the trades would be below this fraction.</summary>
    public decimal MinMarginHeadroom { get; set; } = 0.30m;

    /// <summary>Mode-specific parameters, e.g. "fundingThreshold": 0.15, "drawdownTrigger": 0.15.</summary>
    public Dictionary<string, decimal> Parameters { get; set; } = new();
}

/// <summary>Listed options sleeve. Only long options, covered calls and cash-secured puts are allowed for client SMAs.</summary>
public sealed class OptionSleeve
{
    /// <summary>"covered_call", "collar", "buffer", "cash_secured_put", "tail_hedge".</summary>
    public string Strategy { get; set; } = "covered_call";
    public string Underlying { get; set; } = "BTC";

    /// <summary>Call strike as a multiple of spot (1.10 = 10% out of the money); used when <see cref="CallDelta"/> is null.</summary>
    public decimal? CallMoneyness { get; set; }
    public decimal? PutMoneyness { get; set; }

    /// <summary>Target absolute delta for strike selection (e.g. 0.20); takes precedence over moneyness when a chain with deltas exists.</summary>
    public decimal? CallDelta { get; set; }
    public decimal? PutDelta { get; set; }

    /// <summary>Lower put of a buffer put spread, as a multiple of spot (e.g. 0.85 for a 15% buffer).</summary>
    public decimal? BufferFloorMoneyness { get; set; }
    public int TenorDays { get; set; } = 30;
    public int RollDaysBeforeExpiry { get; set; } = 2;

    /// <summary>Annual premium budget as a fraction of NAV (tail hedge).</summary>
    public decimal? BudgetPerYear { get; set; }

    /// <summary>Fraction of the underlying position covered by the options (0..1).</summary>
    public decimal Coverage { get; set; } = 1m;

    /// <summary>"linear" (USDC-settled) or "inverse" (coin-settled).</summary>
    public string Settlement { get; set; } = "linear";
}

public sealed class RebalancePolicy
{
    /// <summary>"daily", "weekly", "monthly" or "quarterly": when targets are recomputed and drift is acted on.</summary>
    public string Calendar { get; set; } = "monthly";

    /// <summary>Absolute tolerance band in weight units (0.02 = ±2 percentage points).</summary>
    public decimal Band { get; set; } = 0.02m;

    /// <summary>Orders smaller than this are skipped.</summary>
    public decimal MinTradeUsd { get; set; } = 10m;

    /// <summary>Default execution window for each parent order.</summary>
    public int TwapMinutes { get; set; } = 30;
}

public sealed class ModelConstraints
{
    /// <summary>Maximum weight of any non-cash asset (0..1).</summary>
    public decimal MaxWeightPerAsset { get; set; } = 1m;
    public bool LongOnlySpot { get; set; } = true;
}
