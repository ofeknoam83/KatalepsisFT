// Copied from Katalepsis Horizen.Ria/Domain/RiaEntities.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Domain;

// All RIA module entities. They live only in RiaDbContext (tables prefixed "Ria").
// Rows of the existing system (Wallets, Users) are referenced by id only: no foreign keys, no navigation properties.

/// <summary>A registered investment adviser using the platform (or a demo one when <see cref="IsDemo"/>).</summary>
public class RiaFirm
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? LegalName { get; set; }
    public string? CrdNumber { get; set; }
    public RiaFirmStatus Status { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }

    /// <summary>Annual platform fee in basis points.</summary>
    public decimal PlatformFeeBps { get; set; }

    /// <summary>Serialized <see cref="RiaPolicy"/>: approved models, allowed / restricted assets, limits.</summary>
    public string PolicyJson { get; set; } = "{}";
    public bool IsDemo { get; set; }
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public ICollection<RiaAccount> Accounts { get; set; } = new List<RiaAccount>();
}

/// <summary>A separately managed account (SMA) of one RIA client.</summary>
public class RiaAccount
{
    public int Id { get; set; }
    public int FirmId { get; set; }
    public RiaFirm? Firm { get; set; }
    public string Name { get; set; } = string.Empty;
    public RiaAccountType AccountType { get; set; }
    public string? Custodian { get; set; }
    public RiaAccountStage Stage { get; set; }
    public ExecutionMode Mode { get; set; }
    public bool IsDemo { get; set; }
    public bool DerivativesAllowed { get; set; }
    public bool OptionsAllowed { get; set; }

    /// <summary>Serialized <see cref="RiaAccountRestrictions"/>: excluded assets, per-asset max weights.</summary>
    public string RestrictionsJson { get; set; } = "{}";

    /// <summary>Cash asset used by models for this account on its venue (USDC by default, USDT on some venues).</summary>
    public string CashAsset { get; set; } = "USDC";
    public decimal MaxOrderUsd { get; set; }
    public decimal MaxDailyNotionalUsd { get; set; }
    public bool IsHalted { get; set; }
    public string? HaltReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public ICollection<RiaAccountWallet> Wallets { get; set; } = new List<RiaAccountWallet>();
    public ICollection<RiaSubscription> Subscriptions { get; set; } = new List<RiaSubscription>();
}

/// <summary>Link between an SMA and an existing Katalepsis wallet (Wallets table, by id; no FK).</summary>
public class RiaAccountWallet
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public RiaAccount? Account { get; set; }

    /// <summary>Id of a row in the existing Wallets table. Validated in code, never a foreign key.</summary>
    public int WalletId { get; set; }

    /// <summary>Existing <c>Domain.Enums.MarketCode</c> value of the wallet at link time.</summary>
    public int MarketCode { get; set; }
    public string WalletName { get; set; } = string.Empty;
    public WalletRole Role { get; set; }
    public bool IsActive { get; set; }
    public DateTime LinkedAt { get; set; }
    public int LinkedByUserId { get; set; }
}

public class RiaModel
{
    public int Id { get; set; }

    /// <summary>Stable slug, e.g. "core-balanced", "btc-basis-yield".</summary>
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ModelKind Kind { get; set; }
    public string Description { get; set; } = string.Empty;

    /// <summary>Seeded by the platform (the catalogue) rather than created by a user.</summary>
    public bool IsSystem { get; set; }
    public int? CurrentVersionId { get; set; }
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }

    public ICollection<RiaModelVersion> Versions { get; set; } = new List<RiaModelVersion>();
}

public class RiaModelVersion
{
    public int Id { get; set; }
    public int ModelId { get; set; }
    public RiaModel? Model { get; set; }
    public int Version { get; set; }
    public ModelVersionStatus Status { get; set; }

    /// <summary>Serialized <c>KatalepsisFT.Orbit.Engine.ModelDefinition</c>.</summary>
    public string DefinitionJson { get; set; } = "{}";

    /// <summary>SHA-256 of <see cref="DefinitionJson"/>; ties backtests and proposals to the exact definition.</summary>
    public string DefinitionHash { get; set; } = string.Empty;
    public string? ChangeNote { get; set; }
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime? ApprovedAt { get; set; }
}

/// <summary>An SMA following a model version. Only one subscription per account has <see cref="EndedAt"/> null.</summary>
public class RiaSubscription
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public RiaAccount? Account { get; set; }
    public int ModelId { get; set; }
    public int ModelVersionId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public int CreatedByUserId { get; set; }
}

/// <summary>One approval or rejection by one user. A user decides at most once per subject.</summary>
public class RiaApproval
{
    public int Id { get; set; }
    public ApprovalSubject Subject { get; set; }
    public int SubjectId { get; set; }
    public int UserId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public ApprovalDecision Decision { get; set; }
    public string? Comment { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A set of orders that moves one SMA to its model target.</summary>
public class RiaProposal
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public RiaAccount? Account { get; set; }
    public int ModelVersionId { get; set; }
    public ProposalKind Kind { get; set; }
    public ProposalStatus Status { get; set; }

    /// <summary>
    /// Optimistic-concurrency token. Every status change and every change an approval depends on (the orders' execution
    /// parameters) increments it, so a concurrent approval, edit, cancel or claim fails with a conflict instead of
    /// silently overwriting the other one.
    /// </summary>
    public int Revision { get; set; }

    /// <summary>Execution mode of the account when the proposal was generated (never changes afterwards).</summary>
    public ExecutionMode Mode { get; set; }
    public decimal NavUsd { get; set; }

    /// <summary>Serialized target portfolio and current holdings used to build the orders.</summary>
    public string TargetsJson { get; set; } = "{}";

    /// <summary>Serialized pre-trade check results.</summary>
    public string ChecksJson { get; set; } = "[]";
    public int RequiredApprovals { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public ICollection<RiaProposalOrder> Orders { get; set; } = new List<RiaProposalOrder>();
}

/// <summary>A parent order of a proposal. The executor slices it into <see cref="RiaOrder"/> child orders.</summary>
public class RiaProposalOrder
{
    public int Id { get; set; }
    public int ProposalId { get; set; }
    public RiaProposal? Proposal { get; set; }
    public int Sequence { get; set; }
    public InstrumentType Instrument { get; set; }

    /// <summary>Existing <c>Domain.Enums.MarketCode</c> value; null in Paper mode without a linked wallet.</summary>
    public int? MarketCode { get; set; }

    /// <summary>Existing wallet id used for this order; null in Paper mode without a linked wallet.</summary>
    public int? WalletId { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string BaseAsset { get; set; } = string.Empty;
    public string QuoteAsset { get; set; } = string.Empty;
    public RiaOrderSide Side { get; set; }
    public decimal Quantity { get; set; }
    public decimal ReferencePrice { get; set; }
    public decimal NotionalUsd { get; set; }
    public OptionRight? OptionRight { get; set; }
    public decimal? Strike { get; set; }
    public DateTime? Expiry { get; set; }
    public int? Leverage { get; set; }
    public bool ReduceOnly { get; set; }
    public ExecutionStyle Style { get; set; }
    public int TwapMinutes { get; set; }

    // Execution parameters a trader may set per order while the proposal waits for approval (like a fix-balance
    // operation's per-trade settings). Null means the executor's default from ExecutionTimings.

    /// <summary>Maker: child limit orders start inside the spread and cross on retry; Taker: they cross at once.</summary>
    public PricingMode Pricing { get; set; }

    /// <summary>The one price of every child order when <see cref="Style"/> is Limit.</summary>
    public decimal? LimitPrice { get; set; }

    /// <summary>Lower bound of a child order's quantity (base units); fewer slices when needed.</summary>
    public decimal? SliceMinQuantity { get; set; }

    /// <summary>Upper bound of a child order's quantity (base units); more slices when needed.</summary>
    public decimal? SliceMaxQuantity { get; set; }

    /// <summary>Pause between child orders; null spreads them over <see cref="TwapMinutes"/>.</summary>
    public int? WaitSecondsBetweenOrders { get; set; }

    /// <summary>How long a child order may work before it is cancelled and re-placed.</summary>
    public int? KeepAliveSeconds { get; set; }

    /// <summary>A buy pauses while the quote is above this price, a sell while it is below; null never pauses.</summary>
    public decimal? PausePrice { get; set; }

    /// <summary>How many pauses the order may go through before it stops; null is unlimited.</summary>
    public int? MaxPauses { get; set; }

    /// <summary>Stop when the quote is further than this fraction from <see cref="ReferencePrice"/>; null uses the platform collar.</summary>
    public decimal? MaxPriceDeviation { get; set; }
    public RiaOrderStatus Status { get; set; }
    public decimal FilledQuantity { get; set; }
    public decimal AveragePrice { get; set; }
    public decimal FeesUsd { get; set; }
    public string? Error { get; set; }

    public ICollection<RiaOrder> ChildOrders { get; set; } = new List<RiaOrder>();
}

/// <summary>A child order actually sent to a venue (or simulated in Paper mode).</summary>
public class RiaOrder
{
    public int Id { get; set; }
    public int ProposalOrderId { get; set; }
    public RiaProposalOrder? ProposalOrder { get; set; }

    /// <summary>Always starts with "RIA-" so module orders can be told apart from any other order on the account.</summary>
    public string ClientOrderId { get; set; } = string.Empty;
    public string? VenueOrderId { get; set; }
    public decimal Quantity { get; set; }
    public decimal? LimitPrice { get; set; }
    public RiaOrderStatus Status { get; set; }
    public decimal FilledQuantity { get; set; }
    public decimal AveragePrice { get; set; }
    public decimal Fee { get; set; }
    public string? FeeAsset { get; set; }
    public DateTime PlacedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? Error { get; set; }

    public ICollection<RiaFill> Fills { get; set; } = new List<RiaFill>();
}

public class RiaFill
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public RiaOrder? Order { get; set; }
    public decimal Quantity { get; set; }
    public decimal Price { get; set; }
    public decimal Fee { get; set; }
    public string? FeeAsset { get; set; }
    public string? VenueTradeId { get; set; }
    public DateTime TradeTime { get; set; }
}

/// <summary>Paper-mode ledger: simulated holdings of an SMA (spot quantity, perp position or option position).</summary>
public class RiaPaperHolding
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public InstrumentType Instrument { get; set; }

    /// <summary>Asset for spot and perps ("BTC", "USDC"); instrument name for options ("BTC-27DEC26-120000-C").</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>Signed quantity: negative for short perps and sold options.</summary>
    public decimal Quantity { get; set; }
    public decimal AverageCost { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Point-in-time valuation of an SMA, used for history charts, drift and demo data.</summary>
public class RiaPositionSnapshot
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public DateTime AsOf { get; set; }
    public decimal NavUsd { get; set; }

    /// <summary>Serialized holdings with quantities, values and weights.</summary>
    public string HoldingsJson { get; set; } = "[]";

    /// <summary>"Paper", "Venue" or "Demo".</summary>
    public string Source { get; set; } = string.Empty;
}

public class RiaBacktestRun
{
    public int Id { get; set; }
    public int ModelVersionId { get; set; }
    public BacktestStatus Status { get; set; }
    public string RequestJson { get; set; } = "{}";

    /// <summary>Summary metrics and series used by the UI; full artifacts are stored under <see cref="ArtifactKey"/>.</summary>
    public string? ResultJson { get; set; }
    public string? ArtifactKey { get; set; }
    public string? EngineVersion { get; set; }

    /// <summary>True when results rely on approximations (e.g. option prices from a volatility index instead of a surface).</summary>
    public bool IsApproximate { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public class RiaHalt
{
    public int Id { get; set; }
    public HaltScope Scope { get; set; }
    public int? AccountId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public int? ReleasedByUserId { get; set; }
}

/// <summary>Module audit trail. Independent of the existing UserActivityEvents table.</summary>
public class RiaAuditEvent
{
    public int Id { get; set; }
    public string Type { get; set; } = string.Empty;
    public string SubjectType { get; set; } = string.Empty;
    public int SubjectId { get; set; }
    public int UserId { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Liveness of a background worker, one row per worker (e.g. "executor"), upserted every few seconds by
/// RiaExecutionWorker. The API reads it to show whether approved proposals will actually be picked up.
/// </summary>
public class RiaWorkerHeartbeat
{
    public string Worker { get; set; } = string.Empty;
    public string Instance { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime LastSeenAt { get; set; }
}
