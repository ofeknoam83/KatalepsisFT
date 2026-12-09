// Copied from Katalepsis Rest/ClientApp/src/app/ria/models/ria.models.ts at commit 9847e4f.
// Request and response shapes of the RIA & SMA API (Docs/RiaPlatform/design.md, sections 3 and 6).
// Enums arrive as strings (the API serialises them by name).

export type FirmStatus = 'Onboarding' | 'Active' | 'Suspended';
export type AccountType = 'Individual' | 'Joint' | 'Trust' | 'Ira' | 'Entity' | 'House';
export type AccountStage = 'Draft' | 'Docs' | 'Connected' | 'Funded' | 'Invested' | 'Closed';
export type ExecutionMode = 'Paper' | 'Testnet' | 'Live';
export type WalletRole = 'Spot' | 'Perp' | 'Options';
export type ModelKind = 'Static' | 'Threshold' | 'RuleBased' | 'Index' | 'SpotPerp' | 'Options';
export type ModelVersionStatus = 'Draft' | 'PendingApproval' | 'Approved' | 'Retired';
export type ProposalKind = 'Rebalance' | 'InitialInvestment' | 'Liquidation';
export type ProposalStatus =
  | 'Draft'
  | 'PendingApproval'
  | 'Approved'
  | 'Rejected'
  | 'Executing'
  | 'Completed'
  | 'PartiallyCompleted'
  | 'Failed'
  | 'Cancelled'
  | 'Halted';
export type InstrumentType = 'Spot' | 'Perp' | 'Option';
export type OrderSide = 'Buy' | 'Sell';
export type OptionRight = 'Call' | 'Put';
export type OrderStatus =
  'Pending' | 'Working' | 'PartiallyFilled' | 'Filled' | 'Cancelled' | 'Rejected' | 'Failed';
export type ApprovalDecision = 'Approved' | 'Rejected';
export type BacktestStatus = 'Queued' | 'Running' | 'Completed' | 'Failed';
export type DriftStatus = 'InBand' | 'AtEdge' | 'OutOfBand' | 'NoModel';

export interface PlatformStatus {
  enabled: boolean;
  databaseReady: boolean;
  /** The signed-in user's id as the API knows it (the target session does not carry one). */
  userId?: number;
}

export interface RiaPolicy {
  approvedModelCodes: string[];
  restrictedAssets: string[];
  maxWeightPerAsset: number;
  maxOrderUsdWithoutRiaApproval: number;
  derivativesAllowed: boolean;
  optionsAllowed: boolean;
}

export interface RiaAccountRestrictions {
  excludedAssets: string[];
  maxWeights: Record<string, number>;
}

export interface FirmSummary {
  id: number;
  name: string;
  status: FirmStatus;
  isDemo: boolean;
  accountCount: number;
  aumUsd: number;
  platformFeeBps: number;
}

export interface FirmDetail extends FirmSummary {
  legalName: string;
  crdNumber: string;
  contactName: string;
  contactEmail: string;
  policy: RiaPolicy;
  accounts: AccountSummary[];
}

export interface FirmRequest {
  name: string;
  legalName: string;
  crdNumber: string;
  contactName: string;
  contactEmail: string;
  platformFeeBps: number;
  status: FirmStatus;
  policy: RiaPolicy;
}

export interface AccountSummary {
  id: number;
  firmId: number;
  firmName: string;
  name: string;
  accountType: AccountType;
  stage: AccountStage;
  mode: ExecutionMode;
  isDemo: boolean;
  navUsd: number;
  modelId: number | null;
  modelCode: string | null;
  modelName: string | null;
  maxDriftPp: number;
  driftStatus: DriftStatus;
  isHalted: boolean;
  lastRebalanceAt: string | null;
  /** A switch to Live is waiting for an Admin approval (details on AccountDetail.pendingLiveSwitch). */
  liveSwitchPending: boolean;
}

export interface AccountWallet {
  id: number;
  walletId: number;
  walletName: string;
  marketCode: number;
  marketName: string;
  role: WalletRole;
  isActive: boolean;
  linkedAt: string;
}

/** One line of the holdings snapshot; drift per line is (weight - targetWeight) in percentage points. */
export interface Holding {
  asset: string;
  instrument: InstrumentType;
  symbol: string;
  quantity: number;
  priceUsd: number;
  valueUsd: number;
  weight: number;
  targetWeight: number | null;
  /** weight − targetWeight in percentage points, as classified by the API; null without a target. */
  driftPp?: number | null;
}

export interface NavPoint {
  asOf: string;
  navUsd: number;
}

export interface PendingLiveSwitch {
  approvals: number;
  required: number;
  requestedByUserId?: number | null;
  requestedAt?: string | null;
}

/** `SubscriptionDto`: the account follows one pinned model version (its band decides the drift status). */
export interface AccountSubscription {
  id?: number;
  modelId?: number;
  modelCode?: string;
  modelName?: string;
  modelVersionId?: number;
  version?: number;
  /** Tolerance band of the subscribed version as a fraction (0.02 = ±2 pp). */
  band?: number;
  startedAt?: string;
}

export interface AccountDetail extends AccountSummary {
  custodian: string;
  derivativesAllowed: boolean;
  optionsAllowed: boolean;
  restrictions: RiaAccountRestrictions;
  cashAsset: string;
  maxOrderUsd: number;
  maxDailyNotionalUsd: number;
  wallets: AccountWallet[];
  subscription: AccountSubscription | null;
  holdings: Holding[];
  history: NavPoint[];
  pendingLiveSwitch: PendingLiveSwitch | null;
  haltReason: string | null;
}

export interface AccountRequest {
  firmId: number;
  name: string;
  accountType: AccountType;
  custodian: string;
  derivativesAllowed: boolean;
  optionsAllowed: boolean;
  restrictions: RiaAccountRestrictions;
  cashAsset: string;
  maxOrderUsd: number;
  maxDailyNotionalUsd: number;
  initialPaperCashUsd?: number | null;
}

export interface AvailableWallet {
  id: number;
  name: string;
  marketCode: number;
  marketName: string;
  walletType: string;
  inUseBy: string | null;
  linkedToAccountId: number | null;
  supportsSpot: boolean;
  supportsPerp: boolean;
  supportsOptions: boolean;
  isTestnet: boolean;
}

export interface ModeResult {
  mode: ExecutionMode;
  pendingApproval: boolean;
}

export interface Approval {
  id: number;
  userId: number;
  userName: string;
  decision: ApprovalDecision;
  comment: string | null;
  createdAt: string;
}

export interface BacktestSummaryMetrics {
  cagr: number;
  volatility: number;
  maxDrawdown: number;
  sharpe: number;
  isApproximate: boolean;
  finishedAt: string | null;
}

export interface ModelSummary {
  id: number;
  code: string;
  name: string;
  kind: ModelKind;
  description: string;
  status: ModelVersionStatus;
  currentVersion: number;
  accountsFollowing: number;
  venues: string[];
  requiresDerivatives: boolean;
  requiresOptions: boolean;
  latestBacktest: BacktestSummaryMetrics | null;
  sparkline: number[];
}

/** Mirrors Horizen.Ria.Engine.ModelDefinition (camelCase). */
export interface ModelDefinition {
  rule: string;
  cashAsset: string;
  weights: Record<string, number>;
  universe: string[];
  parameters: Record<string, number>;
  baseModelCode?: string | null;
  index?: IndexRules | null;
  perp?: PerpSleeve | null;
  options?: OptionSleeve | null;
  rebalance: RebalancePolicy;
  constraints: { maxWeightPerAsset: number; longOnlySpot: boolean };
}

export interface IndexRules {
  count: number;
  weighting: string;
  capWeight: number;
  bufferRanks: number;
  minAverageDailyVolumeUsd: number;
  include: string[];
  exclude: string[];
  excludeCategories: string[];
  reconstitution: string;
  cashWeight: number;
}

export interface PerpSleeve {
  mode: string;
  assets: string[];
  hedgeRatio: number;
  maxGrossPerAsset: number;
  minMarginHeadroom: number;
  parameters: Record<string, number>;
}

export interface OptionSleeve {
  strategy: string;
  underlying: string;
  callMoneyness?: number | null;
  putMoneyness?: number | null;
  callDelta?: number | null;
  putDelta?: number | null;
  bufferFloorMoneyness?: number | null;
  tenorDays: number;
  rollDaysBeforeExpiry: number;
  budgetPerYear?: number | null;
  coverage: number;
  settlement: string;
}

export interface RebalancePolicy {
  calendar: string;
  band: number;
  minTradeUsd: number;
  twapMinutes: number;
}

export interface ModelVersion {
  id: number;
  version: number;
  status: ModelVersionStatus;
  changeNote: string;
  definitionHash: string;
  createdAt: string;
  createdByUserId: number;
  approvedAt: string | null;
  approvals: Approval[];
}

/** What a model needs from an account and from market data (over the resolved overlay chain). */
export interface ModelRequirements {
  walletRoles: WalletRole[];
  spotAssets: string[];
  cashAsset: string;
  historyDays: number;
  needsMarketCaps: boolean;
  fundingAssets: string[];
  fundingForAllSpotAssets: boolean;
  optionUnderlyings: string[];
  unresolvedBaseModels: string[];
}

export interface ModelDetail extends ModelSummary {
  definition: ModelDefinition;
  requirements: ModelRequirements;
  versions: ModelVersion[];
  accounts: AccountSummary[];
}

export interface OptionLegTarget {
  underlying: string;
  right: OptionRight;
  strike: number;
  expiry: string;
  quantity: number;
  instrumentName: string | null;
  purpose: string;
}

export interface ModelPreview {
  asOf: string;
  spotWeights: Record<string, number>;
  perpWeights: Record<string, number>;
  optionLegs: OptionLegTarget[];
  explanation: Record<string, string>;
  rebalanceDue: boolean;
}

export interface BacktestMetrics {
  cagr: number;
  volatility: number;
  sharpe: number;
  sortino: number;
  maxDrawdown: number;
  calmar: number;
  turnover: number;
  costDrag: number;
  totalReturn: number;
}

export interface BacktestListItem {
  id: number;
  versionId: number;
  status: BacktestStatus;
  isApproximate: boolean;
  createdAt: string;
  finishedAt: string | null;
  metrics: BacktestMetrics | null;
}

export interface BacktestSeriesSet {
  dates: string[];
  series: { name: string; values: number[] }[];
}

export interface BacktestDetail {
  id: number;
  status: BacktestStatus;
  isApproximate: boolean;
  engineVersion: string | null;
  modelVersionId: number;
  modelId?: number;
  modelCode?: string;
  modelName?: string;
  version?: number;
  request: Partial<BacktestRequest> | null;
  createdAt: string;
  finishedAt: string | null;
  notes: string[] | string | null;
  metrics: BacktestMetrics | null;
  benchmarks: { name: string; metrics: BacktestMetrics }[];
  equity: BacktestSeriesSet | null;
  drawdown: BacktestSeriesSet | null;
  error: string | null;
}

export interface BacktestRequest {
  versionId?: number | null;
  start: string;
  end: string;
  initialNavUsd: number;
}

export interface PreTradeCheckResult {
  code: string;
  title: string;
  passed: boolean;
  blocking: boolean;
  detail: string;
}

export interface ProposalGenerationResult {
  success: boolean;
  proposalId: number | null;
  error: string | null;
  checks: PreTradeCheckResult[];
}

export interface ProposalSummary {
  id: number;
  accountId: number;
  accountName: string;
  firmName: string;
  modelName: string | null;
  kind: ProposalKind;
  status: ProposalStatus;
  mode: ExecutionMode;
  navUsd: number;
  orderCount: number;
  notionalUsd: number;
  estimatedCostBps: number;
  createdAt: string;
  approvalCount: number;
  requiredApprovals: number;
}

export type ExecutionStyle = 'Twap' | 'Limit' | 'Market';
export type PricingMode = 'Maker' | 'Taker';

/** Execution parameters of one order; null means the executor's default (see `ExecutionDefaults`). */
export interface ExecutionParameters {
  style: ExecutionStyle;
  pricing: PricingMode;
  limitPrice: number | null;
  sliceMinQuantity: number | null;
  sliceMaxQuantity: number | null;
  twapMinutes: number;
  waitSecondsBetweenOrders: number | null;
  keepAliveSeconds: number | null;
  pausePrice: number | null;
  maxPauses: number | null;
  /** Fraction of the reference price (0.05 = 5 %). */
  maxPriceDeviation: number | null;
  leverage: number | null;
}

/** What a trader may set; null leaves a non-nullable setting unchanged and clears a nullable one on a single order. */
export type ExecutionParametersInput = Partial<{
  [K in keyof ExecutionParameters]: ExecutionParameters[K] | null;
}>;

export interface ExecutionDefaults {
  keepAliveSeconds: number;
  maxPriceDeviation: number;
  minutesPerSlice: number;
  minSliceNotionalUsd: number;
  maxSlices: number;
  priceOffsetBps: number;
}

export interface ProposalOrder {
  id: number;
  sequence: number;
  instrument: InstrumentType;
  marketCode: number | null;
  marketName: string;
  symbol: string;
  side: OrderSide;
  quantity: number;
  referencePrice: number;
  notionalUsd: number;
  weightBefore: number | null;
  weightAfter: number | null;
  status: OrderStatus;
  filledQuantity: number;
  averagePrice: number | null;
  feesUsd: number;
  optionRight: OptionRight | null;
  strike: number | null;
  expiry: string | null;
  error: string | null;
  execution: ExecutionParameters;
}

export interface TimelineEntry {
  at: string;
  text: string;
}

export interface ProposalDetail extends ProposalSummary {
  executionDefaults: ExecutionDefaults;
  /** Not in the documented contract; read when the API sends it (shown as the maker of the proposal). */
  createdByUserId?: number | null;
  createdByUserName?: string | null;
  /** Execution error of a failed proposal. */
  error: string | null;
  orders: ProposalOrder[];
  checks: PreTradeCheckResult[];
  approvals: Approval[];
  timeline: TimelineEntry[];
}

/** One halted account: by an open halt row (haltId and haltedByUserId set) or by the account flag alone. */
export interface HaltedAccount {
  accountId: number;
  name: string;
  firmName: string;
  reason: string | null;
  haltedByUserId: number | null;
  haltedAt: string | null;
  haltId: number | null;
}

/** The execution worker as it last reported itself. */
export interface WorkerStatus {
  instance: string;
  version: string;
  startedAt: string;
  lastSeenAt: string;
}

export interface ExecutionStatus {
  moduleHalted: boolean;
  activeHaltId: number | null;
  haltReason: string | null;
  activeProposals: number;
  openOrders: number;
  haltedAccounts: number;
  /** Last heartbeat of RiaExecutionWorker (UTC, no offset); null when it never ran. */
  workerLastSeenAt: string | null;
  workerOnline: boolean;
  haltedAccountRows: HaltedAccount[];
  worker: WorkerStatus | null;
}

export interface DemoSeedResult {
  firms: number;
  accounts: number;
  models: number;
}

/** One row of the audit trail (`GET audit`); the payload shape depends on the type. */
export interface AuditEvent {
  id: number;
  type: string;
  subjectType: string;
  subjectId: number;
  userId: number;
  payload: Record<string, unknown> | null;
  createdAt: string;
}
