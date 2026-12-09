// Copied from Katalepsis Horizen.Ria/Engine/EngineContracts.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Engine;

/// <summary>Everything a calculator may look at. Built by an <see cref="IMarketSnapshotProvider"/> (live) or by ModelLab (backtests).</summary>
public sealed class MarketSnapshot
{
    public DateTime AsOf { get; init; }

    /// <summary>Latest USD price per asset (cash assets are 1).</summary>
    public IReadOnlyDictionary<string, decimal> Prices { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Daily USD closes per asset, oldest first, last element = most recent close.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<decimal>> DailyCloses { get; init; } =
        new Dictionary<string, IReadOnlyList<decimal>>();

    /// <summary>Market-cap ranking for index models (empty when not needed).</summary>
    public IReadOnlyList<AssetMarketCap> MarketCaps { get; init; } = Array.Empty<AssetMarketCap>();

    /// <summary>Trailing 7-day perp funding per asset, annualised (0.10 = 10% a year; positive = longs pay shorts).</summary>
    public IReadOnlyDictionary<string, decimal> FundingAnnualized { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Listed option quotes for option sleeves (empty when not needed).</summary>
    public IReadOnlyList<OptionQuote> OptionChain { get; init; } = Array.Empty<OptionQuote>();

    /// <summary>Implied-volatility index of the option underlying (e.g. Deribit DVOL / 100), used when the chain has no IV.</summary>
    public IReadOnlyDictionary<string, decimal> VolatilityIndex { get; init; } = new Dictionary<string, decimal>();
}

public sealed record AssetMarketCap(
    string Symbol,
    decimal MarketCapUsd,
    int Rank,
    decimal AverageDailyVolumeUsd,
    IReadOnlyList<string> Categories
);

public sealed record OptionQuote(
    string InstrumentName,
    string Underlying,
    OptionRight Right,
    decimal Strike,
    DateTime Expiry,
    decimal MarkPriceUsd,
    decimal? MarkIv,
    decimal? Delta,
    decimal? BidUsd,
    decimal? AskUsd
);

/// <summary>Current state of the account, needed by path-dependent rules (threshold, drawdown hedge, option rolls, index buffer).</summary>
public sealed class AccountState
{
    public decimal NavUsd { get; init; }

    /// <summary>Current spot weights including cash (sum ≈ 1).</summary>
    public IReadOnlyDictionary<string, decimal> SpotWeights { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Current perp notional per asset as signed fraction of NAV.</summary>
    public IReadOnlyDictionary<string, decimal> PerpWeights { get; init; } = new Dictionary<string, decimal>();
    public IReadOnlyList<OptionPositionState> Options { get; init; } = Array.Empty<OptionPositionState>();

    /// <summary>Current index constituents (for the buffer rule); empty for a new account.</summary>
    public IReadOnlyList<string> CurrentConstituents { get; init; } = Array.Empty<string>();
    public DateTime? LastRebalanceAt { get; init; }
    public decimal PeakNavUsd { get; init; }
}

public sealed record OptionPositionState(
    string InstrumentName,
    string Underlying,
    OptionRight Right,
    decimal Strike,
    DateTime Expiry,
    decimal Quantity
);

/// <summary>Output of the engine: what the account should hold.</summary>
public sealed class TargetPortfolio
{
    /// <summary>Spot weights including cash, sum = 1.</summary>
    public Dictionary<string, decimal> SpotWeights { get; init; } = new();

    /// <summary>Signed perp notional per asset as a fraction of NAV (negative = short).</summary>
    public Dictionary<string, decimal> PerpWeights { get; init; } = new();
    public List<OptionLegTarget> OptionLegs { get; init; } = new();

    /// <summary>False when the calendar or band says no trade is needed now.</summary>
    public bool RebalanceDue { get; set; } = true;

    /// <summary>Human-readable signals that explain the decision ("btc_vol_30d": "62%", "scale": "0.65").</summary>
    public Dictionary<string, string> Explanation { get; init; } = new();
}

/// <summary>An option position the account should hold after the rebalance (quantity in underlying units, signed).</summary>
public sealed record OptionLegTarget(
    string Underlying,
    OptionRight Right,
    decimal Strike,
    DateTime Expiry,
    decimal Quantity,
    string? InstrumentName,
    string Purpose
);

/// <summary>One calculator per rule (or per sleeve). Pure: no I/O, deterministic for the same inputs.</summary>
public interface ITargetCalculator
{
    /// <summary>The <see cref="ModelDefinition.Rule"/> (or sleeve key, e.g. "perp:basis", "option:collar") this calculator handles.</summary>
    string Key { get; }

    TargetPortfolio Calculate(ModelDefinition definition, MarketSnapshot market, AccountState account);
}

/// <summary>Resolves the base rule, applies perp and option sleeves, enforces constraints, applies the rebalance policy.</summary>
public interface ITargetEngine
{
    IReadOnlyCollection<string> SupportedKeys { get; }

    /// <param name="baseDefinitionResolver">Resolves <see cref="ModelDefinition.BaseModelCode"/> to a definition (overlays).</param>
    TargetPortfolio Calculate(
        ModelDefinition definition,
        MarketSnapshot market,
        AccountState account,
        Func<string, ModelDefinition?>? baseDefinitionResolver = null
    );
}

/// <summary>Builds the market snapshot a definition needs (prices, history, caps, funding, option chain).</summary>
public interface IMarketSnapshotProvider
{
    Task<MarketSnapshot> GetAsync(ModelDefinition definition, CancellationToken cancellationToken);
}
