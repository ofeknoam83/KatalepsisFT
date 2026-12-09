// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-activity.ts at commit 9847e4f.
import { AuditEvent } from '../models/ria.models';
import { TimelineItem } from './ria-kit.components';
import { userLabel, words } from './ria-format';

/** Rendering of the audit trail as a timeline: one readable line per event type, newest first. */

const OK_TYPES: ReadonlySet<string> = new Set([
  'LiveSwitchCompleted',
  'LiveSwitchApproved',
  'AccountResumed',
  'HaltReleased',
  'ProposalApproved',
  'ProposalCompleted',
  'VersionApproved',
  'FirmActivated',
]);
const BAD_TYPES: ReadonlySet<string> = new Set([
  'AccountHalted',
  'ModuleHalted',
  'ProposalRejected',
  'ProposalFailed',
  'LiveSwitchCancelled',
  'FirmSuspended',
]);

function text(payload: Record<string, unknown> | null, key: string): string {
  const value: unknown = payload?.[key];
  return value === undefined || value === null ? '' : String(value);
}

/** Title of one event: the type in words, plus the payload fact worth reading. */
export function activityTitle(event: AuditEvent): string {
  const p: Record<string, unknown> | null = event.payload;
  switch (event.type) {
    case 'ModeChanged':
      return `Switched to ${text(p, 'to')}`;
    case 'WalletLinked':
      return `Wallet linked (${text(p, 'role')})`;
    case 'WalletUnlinked':
      return 'Wallet unlinked';
    case 'Subscribed':
      return `Subscribed to ${text(p, 'code')}`;
    case 'AccountHalted':
      return `Halted: ${text(p, 'reason')}`;
    case 'AccountResumed':
      return `Resumed: ${text(p, 'reason')}`;
    case 'LiveSwitchRequested':
      return `Live switch requested by ${text(p, 'requestedBy') || 'a user'}`;
    case 'DirectIndexRulesChanged':
      return 'Index rules changed';
    case 'TaxSettingsChanged':
      return 'Tax settings changed';
    case 'AccountCreated':
      return 'Account created';
    case 'FirmCreated':
      return 'RIA created';
    case 'FirmUpdated':
      return 'RIA updated';
    case 'PolicyUpdated':
      return 'Investment policy set';
    default:
      return words(event.type);
  }
}

/** Timeline items of the audit rows, newest first (the API already orders them that way). */
export function activityTimeline(
  events: AuditEvent[],
  formatDate: (iso: string) => string,
): TimelineItem[] {
  return events.map((event: AuditEvent): TimelineItem => ({
    state: OK_TYPES.has(event.type) ? 'ok' : BAD_TYPES.has(event.type) ? 'bad' : '',
    title: activityTitle(event),
    sub: `${userLabel(event.userId)} · ${formatDate(event.createdAt)}`,
  }));
}
