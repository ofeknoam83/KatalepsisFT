// Copied from Katalepsis Horizen.Ria/Execution/ExecutionContracts.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Execution;

/// <summary>Holdings of one account on one venue (or in the paper ledger), valued in USD.</summary>
public sealed class VenueHoldings
{
    public IReadOnlyDictionary<string, decimal> SpotQuantities { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Signed perp position size in base units per asset.</summary>
    public IReadOnlyDictionary<string, decimal> PerpQuantities { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Signed option positions by instrument name.</summary>
    public IReadOnlyDictionary<string, decimal> OptionQuantities { get; init; } = new Dictionary<string, decimal>();

    /// <summary>Margin ratio of the perp account (0..1, higher = closer to liquidation); null when not applicable.</summary>
    public decimal? MarginRatio { get; init; }

    /// <summary>Free collateral in USD on the derivatives account; null when not applicable.</summary>
    public decimal? FreeCollateralUsd { get; init; }
}

public sealed class VenueOrderRequest
{
    public ExecutionMode Mode { get; init; }
    public int AccountId { get; init; }

    /// <summary>Existing wallet id; null only in Paper mode.</summary>
    public int? WalletId { get; init; }
    public InstrumentType Instrument { get; init; }
    public string BaseAsset { get; init; } = string.Empty;
    public string QuoteAsset { get; init; } = string.Empty;

    /// <summary>Option instrument name (e.g. "BTC-27DEC26-120000-C") for options; empty otherwise.</summary>
    public string? InstrumentName { get; init; }
    public RiaOrderSide Side { get; init; }
    public decimal Quantity { get; init; }

    /// <summary>Null for a market order.</summary>
    public decimal? LimitPrice { get; init; }
    public int? Leverage { get; init; }
    public bool ReduceOnly { get; init; }

    /// <summary>Must start with "RIA-".</summary>
    public string ClientOrderId { get; init; } = string.Empty;
}

public sealed class VenueOrderResult
{
    public bool Success { get; init; }
    public string? VenueOrderId { get; init; }
    public RiaOrderStatus Status { get; init; }
    public decimal FilledQuantity { get; init; }
    public decimal AveragePrice { get; init; }
    public decimal Fee { get; init; }
    public string? FeeAsset { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// The only way the module talks to a venue. Live/Testnet implementations wrap the existing
/// IMarketFactoryV2 clients unchanged; the Paper implementation simulates fills and books them in RiaPaperHolding.
/// </summary>
public interface IVenueGateway
{
    ExecutionMode Mode { get; }

    Task<VenueHoldings> GetHoldingsAsync(RiaAccount account, IReadOnlyList<RiaAccountWallet> wallets, CancellationToken cancellationToken);

    Task<VenueOrderResult> PlaceOrderAsync(VenueOrderRequest request, CancellationToken cancellationToken);

    Task<VenueOrderResult> GetOrderStatusAsync(VenueOrderRequest request, string venueOrderId, CancellationToken cancellationToken);

    Task<bool> CancelOrderAsync(VenueOrderRequest request, string venueOrderId, CancellationToken cancellationToken);
}

public interface IVenueGatewayFactory
{
    IVenueGateway Get(ExecutionMode mode);
}

public sealed record PreTradeCheckResult(string Code, string Title, bool Passed, bool Blocking, string Detail);

public sealed record ProposalGenerationResult(bool Success, int? ProposalId, string? Error, IReadOnlyList<PreTradeCheckResult> Checks);

/// <summary>Values one account now and writes a <see cref="RiaPositionSnapshot"/>; null when there is nothing to value or a price is missing.</summary>
public interface IAccountValuationService
{
    Task<RiaPositionSnapshot?> ValueAccountAsync(int accountId, CancellationToken cancellationToken);
}

/// <summary>Builds a proposal (targets → orders → pre-trade checks) for one account.</summary>
public interface IProposalService
{
    Task<ProposalGenerationResult> GenerateAsync(int accountId, ProposalKind kind, int userId, CancellationToken cancellationToken);
}

/// <summary>Module-level and account-level halts. Halting cancels the module's open orders; releasing needs a second Admin.</summary>
public interface IExecutionControl
{
    Task HaltAsync(HaltScope scope, int? accountId, string reason, int userId, CancellationToken cancellationToken);

    Task ReleaseAsync(int haltId, int userId, CancellationToken cancellationToken);

    Task<bool> IsHaltedAsync(int? accountId, CancellationToken cancellationToken);
}
