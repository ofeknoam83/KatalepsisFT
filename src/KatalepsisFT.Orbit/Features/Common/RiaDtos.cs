// Copied from Katalepsis Horizen.Ria/Features/Common/RiaDtos.cs at commit 9847e4f.
using System.Text.Json;
using KatalepsisFT.Orbit.Domain;
using KatalepsisFT.Orbit.Engine;
using KatalepsisFT.Orbit.Execution;

namespace KatalepsisFT.Orbit.Features.Common;

// API response shapes of design §3. Serialized with RiaJson (camelCase, enums as strings, dictionary keys kept).

public enum DriftStatus
{
    InBand,
    AtEdge,
    OutOfBand,
    NoModel,
}

public sealed record ApprovalDto(int Id, int UserId, string UserName, ApprovalDecision Decision, string? Comment, DateTime CreatedAt);

public sealed record AuditEventDto(int Id, string Type, string SubjectType, int SubjectId, int UserId, JsonElement Payload, DateTime CreatedAt);

// UserId: the caller. The screens need it to tell which approvals are their own, and this system's session does not carry it.
public sealed record StatusDto(bool Enabled, bool DatabaseReady, int UserId);

public class FirmSummary
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public RiaFirmStatus Status { get; init; }
    public bool IsDemo { get; init; }
    public int AccountCount { get; init; }
    public decimal AumUsd { get; init; }
    public decimal PlatformFeeBps { get; init; }
}

public sealed class FirmDetail : FirmSummary
{
    public string? LegalName { get; init; }
    public string? CrdNumber { get; init; }
    public string? ContactName { get; init; }
    public string? ContactEmail { get; init; }
    public RiaPolicy Policy { get; init; } = new();
    public IReadOnlyList<AccountSummary> Accounts { get; init; } = [];
}

public class AccountSummary
{
    public int Id { get; init; }
    public int FirmId { get; init; }
    public string FirmName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public RiaAccountType AccountType { get; init; }
    public RiaAccountStage Stage { get; init; }
    public ExecutionMode Mode { get; init; }
    public bool IsDemo { get; init; }
    public decimal NavUsd { get; init; }
    public int? ModelId { get; init; }
    public string? ModelCode { get; init; }
    public string? ModelName { get; init; }
    public decimal MaxDriftPp { get; init; }
    public DriftStatus DriftStatus { get; init; }
    public bool IsHalted { get; init; }
    public DateTime? LastRebalanceAt { get; init; }

    /// <summary>A "switch to Live" request is waiting for Admin approvals (details in <see cref="AccountDetail.PendingLiveSwitch"/>).</summary>
    public bool LiveSwitchPending { get; init; }
}

public sealed record AccountWalletDto(
    int Id,
    int WalletId,
    string WalletName,
    int MarketCode,
    string MarketName,
    WalletRole Role,
    bool IsActive,
    DateTime LinkedAt
);

public sealed record SubscriptionDto(
    int Id,
    int ModelId,
    string ModelCode,
    string ModelName,
    int ModelVersionId,
    int Version,
    decimal Band,
    DateTime StartedAt
);

public sealed record HoldingDto(
    string Asset,
    string Instrument,
    string Symbol,
    decimal Quantity,
    decimal PriceUsd,
    decimal ValueUsd,
    decimal Weight,
    decimal? TargetWeight,
    decimal? DriftPp
);

public sealed record NavPoint(DateTime AsOf, decimal NavUsd);

public sealed record PendingApprovalDto(int Approvals, int Required, int RequestedByUserId, DateTime RequestedAt);

public sealed class AccountDetail : AccountSummary
{
    public string? Custodian { get; init; }
    public bool DerivativesAllowed { get; init; }
    public bool OptionsAllowed { get; init; }
    public RiaAccountRestrictions Restrictions { get; init; } = new();
    public string CashAsset { get; init; } = "USDC";
    public decimal MaxOrderUsd { get; init; }
    public decimal MaxDailyNotionalUsd { get; init; }
    public IReadOnlyList<AccountWalletDto> Wallets { get; init; } = [];
    public SubscriptionDto? Subscription { get; init; }
    public IReadOnlyList<HoldingDto> Holdings { get; init; } = [];
    public IReadOnlyList<NavPoint> History { get; init; } = [];
    public PendingApprovalDto? PendingLiveSwitch { get; init; }
    public string? HaltReason { get; init; }
}

public sealed record AvailableWalletDto(
    int Id,
    string Name,
    int? MarketCode,
    string MarketName,
    string WalletType,
    string? InUseBy,
    int? LinkedToAccountId,
    bool SupportsSpot,
    bool SupportsPerp,
    bool SupportsOptions,
    bool IsTestnet
);

public sealed record ModeDto(ExecutionMode Mode, PendingApprovalDto? PendingApproval);

public sealed record BacktestHeadline(
    decimal? Cagr,
    decimal? Volatility,
    decimal? MaxDrawdown,
    decimal? Sharpe,
    bool IsApproximate,
    DateTime? FinishedAt
);

public class ModelSummary
{
    public int Id { get; init; }
    public string Code { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public ModelKind Kind { get; init; }
    public string Description { get; init; } = string.Empty;

    /// <summary>Status of the current version when there is one, else of the latest version.</summary>
    public ModelVersionStatus Status { get; init; }

    /// <summary>Version number of the current (approved) version; null before the first approval.</summary>
    public int? CurrentVersion { get; init; }
    public int AccountsFollowing { get; init; }
    public IReadOnlyList<string> Venues { get; init; } = [];
    public bool RequiresDerivatives { get; init; }
    public bool RequiresOptions { get; init; }
    public bool IsSystem { get; init; }
    public BacktestHeadline? LatestBacktest { get; init; }
    public IReadOnlyList<decimal> Sparkline { get; init; } = [];
}

public sealed record ModelVersionDto(
    int Id,
    int Version,
    ModelVersionStatus Status,
    string? ChangeNote,
    string DefinitionHash,
    DateTime CreatedAt,
    int CreatedByUserId,
    DateTime? ApprovedAt,
    IReadOnlyList<ApprovalDto> Approvals
);

/// <summary>What a model needs from an account and from market data (DefinitionRequirements over the resolved overlay chain).</summary>
public sealed record ModelRequirementsDto(
    IReadOnlyList<WalletRole> WalletRoles,
    IReadOnlyList<string> SpotAssets,
    string CashAsset,
    int HistoryDays,
    bool NeedsMarketCaps,
    IReadOnlyList<string> FundingAssets,
    bool FundingForAllSpotAssets,
    IReadOnlyList<string> OptionUnderlyings,
    IReadOnlyList<string> UnresolvedBaseModels
);

public sealed class ModelDetail : ModelSummary
{
    public ModelDefinition Definition { get; init; } = new();
    public ModelRequirementsDto Requirements { get; init; } = new([], [], "USDC", 0, false, [], false, [], []);
    public IReadOnlyList<ModelVersionDto> Versions { get; init; } = [];
    public IReadOnlyList<AccountSummary> Accounts { get; init; } = [];
}

public sealed record ModelPreviewDto(
    DateTime AsOf,
    Dictionary<string, decimal> SpotWeights,
    Dictionary<string, decimal> PerpWeights,
    List<OptionLegTarget> OptionLegs,
    Dictionary<string, string> Explanation,
    bool RebalanceDue
);

public class ProposalSummary
{
    public int Id { get; init; }
    public int AccountId { get; init; }
    public string AccountName { get; init; } = string.Empty;
    public string FirmName { get; init; } = string.Empty;
    public string? ModelName { get; init; }
    public ProposalKind Kind { get; init; }
    public ProposalStatus Status { get; init; }
    public ExecutionMode Mode { get; init; }
    public decimal NavUsd { get; init; }
    public int OrderCount { get; init; }
    public decimal NotionalUsd { get; init; }
    public decimal EstimatedCostBps { get; init; }
    public DateTime CreatedAt { get; init; }
    public int CreatedByUserId { get; init; }
    public int ApprovalCount { get; init; }
    public int RequiredApprovals { get; init; }
}

public sealed record ProposalOrderDto(
    int Id,
    int Sequence,
    InstrumentType Instrument,
    int? MarketCode,
    string MarketName,
    string Symbol,
    RiaOrderSide Side,
    decimal Quantity,
    decimal ReferencePrice,
    decimal NotionalUsd,
    decimal? WeightBefore,
    decimal? WeightAfter,
    RiaOrderStatus Status,
    decimal FilledQuantity,
    decimal AveragePrice,
    decimal FeesUsd,
    OptionRight? OptionRight,
    decimal? Strike,
    DateTime? Expiry,
    string? Error,
    ExecutionParametersDto Execution
);

/// <summary>Execution parameters of one proposal order; null members mean the executor's default (see <see cref="ExecutionDefaultsDto"/>).</summary>
public sealed record ExecutionParametersDto(
    ExecutionStyle Style,
    PricingMode Pricing,
    decimal? LimitPrice,
    decimal? SliceMinQuantity,
    decimal? SliceMaxQuantity,
    int TwapMinutes,
    int? WaitSecondsBetweenOrders,
    int? KeepAliveSeconds,
    decimal? PausePrice,
    int? MaxPauses,
    decimal? MaxPriceDeviation,
    int? Leverage
);

/// <summary>The executor's defaults, shown as placeholders where an order sets nothing of its own.</summary>
public sealed record ExecutionDefaultsDto(
    int KeepAliveSeconds,
    decimal MaxPriceDeviation,
    int MinutesPerSlice,
    decimal MinSliceNotionalUsd,
    int MaxSlices,
    decimal PriceOffsetBps
);

/// <summary>
/// What a trader may set on an order (or on every order of a proposal) while it waits for approval. Null members leave a
/// non-nullable setting unchanged and clear a nullable one (back to the default) on a single order; on the whole proposal
/// only the members given are applied.
/// </summary>
public sealed record ExecutionParametersInput(
    ExecutionStyle? Style,
    PricingMode? Pricing,
    decimal? LimitPrice,
    decimal? SliceMinQuantity,
    decimal? SliceMaxQuantity,
    int? TwapMinutes,
    int? WaitSecondsBetweenOrders,
    int? KeepAliveSeconds,
    decimal? PausePrice,
    int? MaxPauses,
    decimal? MaxPriceDeviation,
    int? Leverage
);

public sealed record TimelineEntry(DateTime At, string Text);

public sealed class ProposalDetail : ProposalSummary
{
    public string? Error { get; init; }
    public ExecutionDefaultsDto ExecutionDefaults { get; init; } = new(60, 0.05m, 5, 50m, 12, 5m);
    public IReadOnlyList<ProposalOrderDto> Orders { get; init; } = [];
    public IReadOnlyList<PreTradeCheckResult> Checks { get; init; } = [];
    public IReadOnlyList<ApprovalDto> Approvals { get; init; } = [];
    public IReadOnlyList<TimelineEntry> Timeline { get; init; } = [];
}

/// <summary>One halted account: by an open halt row (then HaltId / HaltedByUserId are set) or by the account flag alone.</summary>
public sealed record HaltedAccountDto(
    int AccountId,
    string Name,
    string FirmName,
    string? Reason,
    int? HaltedByUserId,
    DateTime? HaltedAt,
    int? HaltId
);

/// <summary>The execution worker as it last reported itself (RiaWorkerHeartbeats).</summary>
public sealed record WorkerStatusDto(string Instance, string Version, DateTime StartedAt, DateTime LastSeenAt);

public sealed record ExecutionStatusDto(
    bool ModuleHalted,
    int? ActiveHaltId,
    string? HaltReason,
    int ActiveProposals,
    int OpenOrders,
    int HaltedAccounts,
    DateTime? WorkerLastSeenAt = null,
    bool WorkerOnline = false,
    IReadOnlyList<HaltedAccountDto>? HaltedAccountRows = null,
    WorkerStatusDto? Worker = null
)
{
    public IReadOnlyList<HaltedAccountDto> HaltedAccountRows { get; init; } = HaltedAccountRows ?? [];
}

public sealed record CreatedIdDto(int Id);

public sealed record DemoResultDto(int Firms, int Accounts, int Models);

public sealed record CatalogueSyncResultDto(int Created, int Updated, int Unchanged, int Models);
