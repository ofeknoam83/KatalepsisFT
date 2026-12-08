export type ScreeningKind = 'Address' | 'Transfer';
export type ScreeningState = 'Clear' | 'Flagged' | 'CouldNotScreen';
export type ReviewState = 'NotNeeded' | 'Open' | 'Cleared' | 'Escalated';

export interface ScreeningFinding {
  category: string;
  direct: boolean;
  address: string;
  entity: string | null;
  source: string;
  program: string | null;
}

export interface ScreeningParty {
  address: string;
  role: string;
  listed: boolean;
}

/** A source an answer rests on. `asOf` is null when the source did not answer; `note` then says why. */
export interface ScreeningSource {
  name: string;
  asOf: string | null;
  note: string | null;
}

export interface ScreeningAction {
  kind: 'Checked' | 'Assigned' | 'Commented' | 'Cleared' | 'Escalated' | 'ResultChanged';
  at: string;
  userName: string | null;
  note: string | null;
}

export interface ScreeningCheck {
  id: number;
  kind: ScreeningKind;
  networkName: string;
  chain: string | null;
  reference: string;
  /** For a wallet's check, the manager and the wallet's label. */
  subject: string | null;
  connectionId: number | null;
  provider: string;
  isSandbox: boolean;
  state: ScreeningState;
  risk: 'Low' | 'Medium' | 'High' | 'Severe' | null;
  sanctioned: boolean;
  summary: string;
  findings: ScreeningFinding[];
  parties: ScreeningParty[];
  sources: ScreeningSource[];
  /** True for the check that follows a wallet connection and is run again every day. */
  automatic: boolean;
  requestedBy: string | null;
  requestedAt: string;
  checkedAt: string;
  review: ReviewState;
  assigneeUserId: number | null;
  assigneeName: string | null;
  reviewedBy: string | null;
  reviewedAt: string | null;
  actions: ScreeningAction[];
}

export interface ScreeningPage {
  provider: { name: string; isSandbox: boolean; tracesFunds: boolean; sources: ScreeningSource[] };
  counts: { checks: number; flagged: number; waitingForReview: number; couldNotScreen: number };
  truncated: boolean;
  checks: ScreeningCheck[];
}

/** What the wallet of a connection was last found to be. */
export interface WalletScreening {
  checkId: number;
  state: ScreeningState;
  review: ReviewState;
  summary: string;
  checkedAt: string;
}

/** The result in a word or two. A provider that only knows lists cannot say "clear", only "not listed". */
export function resultLabel(check: { state: ScreeningState; sanctioned?: boolean }, tracesFunds = false): string {
  if (check.state === 'CouldNotScreen') {
    return 'Could not screen';
  }

  return check.state === 'Flagged' ? (check.sanctioned === false ? 'Flagged' : 'Sanctioned') : tracesFunds ? 'Clear' : 'Not listed';
}

export const RESULT_COLOR: Record<ScreeningState, string> = { Flagged: 'red', Clear: 'green', CouldNotScreen: 'default' };
export const REVIEW_LABEL: Record<ReviewState, string> = { NotNeeded: '–', Open: 'Waiting for review', Cleared: 'Cleared', Escalated: 'Escalated' };
export const REVIEW_COLOR: Record<ReviewState, string> = { NotNeeded: 'default', Open: 'red', Cleared: 'green', Escalated: 'gold' };
