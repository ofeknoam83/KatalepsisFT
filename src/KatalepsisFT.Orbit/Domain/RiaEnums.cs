// Copied from Katalepsis Horizen.Ria/Domain/RiaEnums.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Domain;

public enum RiaFirmStatus : byte
{
    Onboarding = 0,
    Active = 1,
    Suspended = 2,
}

public enum RiaAccountType : byte
{
    Individual = 0,
    Joint = 1,
    Trust = 2,
    Ira = 3,
    Entity = 4,
    House = 5,
}

/// <summary>Lifecycle of an SMA from first draft to an invested (or closed) account.</summary>
public enum RiaAccountStage : byte
{
    Draft = 0,
    Docs = 1,
    Connected = 2,
    Funded = 3,
    Invested = 4,
    Closed = 5,
}

/// <summary>
/// Paper: simulated fills, no venue calls. Testnet: real API calls on testnet/demo venues.
/// Live: real money, only after an Admin approves the switch (see <see cref="ApprovalSubject.LiveModeSwitch"/>).
/// </summary>
public enum ExecutionMode : byte
{
    Paper = 0,
    Testnet = 1,
    Live = 2,
}

/// <summary>What an SMA uses a linked wallet for.</summary>
public enum WalletRole : byte
{
    Spot = 0,
    Perp = 1,
    Options = 2,
}

public enum ModelKind : byte
{
    Static = 0,
    Threshold = 1,
    RuleBased = 2,
    Index = 3,
    SpotPerp = 4,
    Options = 5,
}

public enum ModelVersionStatus : byte
{
    Draft = 0,
    PendingApproval = 1,
    Approved = 2,
    Retired = 3,
}

public enum ProposalKind : byte
{
    Rebalance = 0,
    InitialInvestment = 1,
    Liquidation = 2,

    /// <summary>Added here: sells lots held at a loss and buys them back, to realise the loss for tax.</summary>
    TaxLossHarvest = 3,
}

public enum ProposalStatus : byte
{
    Draft = 0,
    PendingApproval = 1,
    Approved = 2,
    Rejected = 3,
    Executing = 4,
    Completed = 5,
    PartiallyCompleted = 6,
    Failed = 7,
    Cancelled = 8,
    Halted = 9,
}

public enum InstrumentType : byte
{
    Spot = 0,
    Perp = 1,
    Option = 2,
}

public enum RiaOrderSide : byte
{
    Buy = 0,
    Sell = 1,
}

public enum OptionRight : byte
{
    Call = 0,
    Put = 1,
}

/// <summary>
/// How a parent order is worked. Twap: child limit orders in slices, priced from the live quote. Limit: child orders at the
/// one <c>LimitPrice</c> given. Market: child market orders.
/// </summary>
public enum ExecutionStyle : byte
{
    Twap = 0,
    Limit = 1,
    Market = 2,
}

/// <summary>How a TWAP child order is priced: inside the spread first (maker), or crossing the spread at once (taker).</summary>
public enum PricingMode : byte
{
    Maker = 0,
    Taker = 1,
}

public enum RiaOrderStatus : byte
{
    Pending = 0,
    Working = 1,
    PartiallyFilled = 2,
    Filled = 3,
    Cancelled = 4,
    Rejected = 5,
    Failed = 6,
}

public enum ApprovalSubject : byte
{
    ModelVersion = 0,
    Proposal = 1,
    LiveModeSwitch = 2,
}

public enum ApprovalDecision : byte
{
    Approved = 0,
    Rejected = 1,
}

public enum BacktestStatus : byte
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
}

public enum HaltScope : byte
{
    Module = 0,
    Account = 1,
}
