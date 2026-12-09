// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-format.ts at commit 9847e4f.
import { WritableSignal, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { utc } from '../shared/utc';
import {
  AccountStage,
  AccountType,
  BacktestStatus,
  DriftStatus,
  ExecutionMode,
  ModelKind,
  ModelVersionStatus,
  OrderStatus,
  ProposalStatus,
} from '../models/ria.models';

const USD: Intl.NumberFormat = new Intl.NumberFormat('en-US', {
  style: 'currency',
  currency: 'USD',
  maximumFractionDigits: 0,
});

const USD_COMPACT: Intl.NumberFormat = new Intl.NumberFormat('en-US', {
  style: 'currency',
  currency: 'USD',
  notation: 'compact',
  maximumFractionDigits: 1,
});

/** Date format of the project (see architecture rules). */
export const RIA_DATE_FORMAT: string = 'MM-dd-yyyy HH:mm';

const DATE_PIPE: DatePipe = new DatePipe('en-US');

/** An offset-less API timestamp as `MM-dd-yyyy HH:mm` in UTC (the same as `researchUtc | date: RIA_DATE_FORMAT`). */
export function dateTime(iso: string | null | undefined): string {
  return iso ? (DATE_PIPE.transform(utc(iso), RIA_DATE_FORMAT) ?? '') : '';
}

/** Whole dollars by default (NAV, notionals, KPIs); pass the decimals for prices and fees. */
export function usd(value: number | null | undefined, decimals: number = 0): string {
  if (value === null || value === undefined || isNaN(value)) {
    return '—';
  }
  return decimals === 0
    ? USD.format(value)
    : new Intl.NumberFormat('en-US', {
        style: 'currency',
        currency: 'USD',
        minimumFractionDigits: decimals,
        maximumFractionDigits: decimals,
      }).format(value);
}

/** $48.2M style, for KPI tiles. */
export function usdCompact(value: number | null | undefined): string {
  return value === null || value === undefined || isNaN(value) ? '—' : USD_COMPACT.format(value);
}

/** A fraction (0.336) as a percentage ("33.6%"). */
export function pct(fraction: number | null | undefined, digits: number = 1): string {
  return fraction === null || fraction === undefined || isNaN(fraction)
    ? '—'
    : `${(fraction * 100).toFixed(digits)}%`;
}

/** Percentage points with an explicit sign ("+1.1 pp"). */
export function pp(value: number | null | undefined, digits: number = 1): string {
  if (value === null || value === undefined || isNaN(value)) {
    return '—';
  }
  const text: string = value.toFixed(digits);
  return `${value > 0 ? '+' : ''}${text} pp`;
}

export function num(value: number | null | undefined, digits: number = 2): string {
  return value === null || value === undefined || isNaN(value) ? '—' : value.toFixed(digits);
}

/** Splits a PascalCase enum name into words ("PartiallyFilled" -> "Partially filled"). */
export function words(value: string | null | undefined): string {
  if (!value) {
    return '';
  }
  const spaced: string = value.replace(/([a-z])([A-Z])/g, '$1 $2');
  return spaced.charAt(0).toUpperCase() + spaced.slice(1).toLowerCase();
}

/** Names of the people the API knows, by id; filled once per session by the Orbit shell (see RiaSessionService). */
export const peopleNames: WritableSignal<ReadonlyMap<number, string>> = signal<
  ReadonlyMap<number, string>
>(new Map<number, string>());

/** Who an id in the API stands for: built-in ids and known people have names, other ids stay as numbers. */
export function userLabel(id: number | null | undefined): string {
  switch (id) {
    case 0:
      return 'System';
    case -1:
      return 'Example maker';
    case -2:
      return 'Example checker';
    default:
      return (id !== null && id !== undefined ? peopleNames().get(id) : undefined) ?? `user #${id}`;
  }
}

/** A proposal kind as the screens name it ("TaxLossHarvest" is "Tax-loss harvest"). */
export function kindLabel(kind: string | null | undefined): string {
  return kind === 'TaxLossHarvest' ? 'Tax-loss harvest' : words(kind);
}

/** A dollar amount with an explicit sign for gains ("+$1,200", "-$300"). */
export function signedUsd(value: number | null | undefined, decimals: number = 0): string {
  if (value === null || value === undefined || isNaN(value)) {
    return '—';
  }
  return `${value > 0 ? '+' : ''}${usd(value, decimals)}`;
}

/** An offset-less API timestamp as `MM-dd-yyyy` in UTC. */
export function dayOnly(iso: string | null | undefined): string {
  return iso ? (DATE_PIPE.transform(utc(iso), 'MM-dd-yyyy') ?? '') : '';
}

export const MODEL_KIND_LABELS: Record<ModelKind, string> = {
  Static: 'Static',
  Threshold: 'Threshold',
  RuleBased: 'Rule-based',
  Index: 'Index',
  SpotPerp: 'Spot + perp',
  Options: 'Options',
};

export const MODEL_KINDS: ModelKind[] = [
  'Static',
  'Threshold',
  'RuleBased',
  'Index',
  'SpotPerp',
  'Options',
];

export const ACCOUNT_TYPE_LABELS: Record<AccountType, string> = {
  Individual: 'Individual',
  Joint: 'Joint',
  Trust: 'Trust',
  Ira: 'IRA',
  Entity: 'Entity',
  House: 'House',
};

export const ACCOUNT_TYPES: AccountType[] = [
  'Individual',
  'Joint',
  'Trust',
  'Ira',
  'Entity',
  'House',
];

export const MODEL_KIND_COLORS: Record<ModelKind, string> = {
  Static: 'blue',
  Threshold: 'geekblue',
  RuleBased: 'purple',
  Index: 'gold',
  SpotPerp: 'cyan',
  Options: 'magenta',
};

/** Kind colours as hex, for CSS variables (the names above are ng-zorro tag colours). */
export const MODEL_KIND_HEX: Record<ModelKind, string> = {
  Static: '#1677ff',
  Threshold: '#2f54eb',
  RuleBased: '#722ed1',
  Index: '#d48806',
  SpotPerp: '#08979c',
  Options: '#c41d7f',
};

export function versionStatusColor(status: ModelVersionStatus): string {
  switch (status) {
    case 'Approved':
      return 'green';
    case 'PendingApproval':
      return 'gold';
    case 'Retired':
      return 'default';
    default:
      return 'blue';
  }
}

export function modeColor(mode: ExecutionMode): string {
  switch (mode) {
    case 'Live':
      return 'red';
    case 'Testnet':
      return 'orange';
    default:
      return 'blue';
  }
}

export function stageColor(stage: AccountStage): string {
  switch (stage) {
    case 'Invested':
      return 'green';
    case 'Funded':
      return 'purple';
    case 'Connected':
      return 'blue';
    case 'Docs':
      return 'gold';
    case 'Closed':
      return 'default';
    default:
      return 'default';
  }
}

export function proposalStatusColor(status: ProposalStatus): string {
  switch (status) {
    case 'PendingApproval':
      return 'blue';
    case 'Approved':
      return 'cyan';
    case 'Executing':
      return 'processing';
    case 'Completed':
      return 'green';
    case 'PartiallyCompleted':
      return 'gold';
    case 'Rejected':
    case 'Failed':
      return 'red';
    case 'Halted':
      return 'volcano';
    default:
      return 'default';
  }
}

export function orderStatusColor(status: OrderStatus): string {
  switch (status) {
    case 'Filled':
      return 'green';
    case 'Working':
    case 'PartiallyFilled':
      return 'processing';
    case 'Rejected':
    case 'Failed':
      return 'red';
    default:
      return 'default';
  }
}

export function backtestStatusColor(status: BacktestStatus): string {
  switch (status) {
    case 'Completed':
      return 'green';
    case 'Failed':
      return 'red';
    case 'Running':
      return 'processing';
    default:
      return 'default';
  }
}

export interface DriftPillStyle {
  label: string;
  /** green / amber / red per the drift status rule of design.md section 6 */
  cssClass: 'ok' | 'edge' | 'out' | 'none';
}

export function driftPill(status: DriftStatus): DriftPillStyle {
  switch (status) {
    case 'InBand':
      return { label: 'In band', cssClass: 'ok' };
    case 'AtEdge':
      return { label: 'At band edge', cssClass: 'edge' };
    case 'OutOfBand':
      return { label: 'Out of band', cssClass: 'out' };
    default:
      return { label: 'No model', cssClass: 'none' };
  }
}

/**
 * Drift status of one holding line, same rule as the server: in band when the absolute drift is
 * below band - 0.05 pp, at the edge when within 0.05 pp of the band, out of band above it.
 * `driftPp` and `bandPp` are in percentage points.
 */
export function lineDriftStatus(driftPp: number, bandPp: number): DriftStatus {
  const abs: number = Math.abs(driftPp);
  if (abs < bandPp - 0.05) {
    return 'InBand';
  }
  return abs <= bandPp + 0.05 ? 'AtEdge' : 'OutOfBand';
}

export function splitTickers(value: string): string[] {
  return value
    .split(/[\s,;]+/)
    .map((x) => x.trim().toUpperCase())
    .filter((x) => x.length > 0);
}

/** `YYYY-MM-DD` of a date in local time. */
export function isoDay(date: Date): string {
  const m: string = String(date.getMonth() + 1).padStart(2, '0');
  const d: string = String(date.getDate()).padStart(2, '0');
  return `${date.getFullYear()}-${m}-${d}`;
}

// ---------------------------------------------------------------------------------------------------------------------
// Design kit helpers (see shared/ria-kit.components.ts)

export type PillKind =
  'ok' | 'warn' | 'bad' | 'info' | 'neutral' | 'paper' | 'testnet' | 'live' | 'demo' | 'outline';

export type StatusOf =
  'mode' | 'stage' | 'proposal' | 'version' | 'kind' | 'drift' | 'order' | 'backtest' | 'firm';

export interface PillSpec {
  kind: PillKind;
  label: string;
  dot: boolean;
}

const PROPOSAL_PILLS: Record<ProposalStatus, PillKind> = {
  Draft: 'neutral',
  PendingApproval: 'warn',
  Approved: 'info',
  Rejected: 'bad',
  Executing: 'info',
  Completed: 'ok',
  PartiallyCompleted: 'warn',
  Failed: 'bad',
  Cancelled: 'neutral',
  Halted: 'bad',
};

const STAGE_PILLS: Record<AccountStage, PillKind> = {
  Draft: 'neutral',
  Docs: 'neutral',
  Connected: 'info',
  Funded: 'info',
  Invested: 'ok',
  Closed: 'neutral',
};

const VERSION_PILLS: Record<ModelVersionStatus, PillKind> = {
  Draft: 'neutral',
  PendingApproval: 'warn',
  Approved: 'ok',
  Retired: 'neutral',
};

const KIND_PILLS: Record<ModelKind, PillKind> = {
  Static: 'info',
  Threshold: 'info',
  RuleBased: 'neutral',
  Index: 'warn',
  SpotPerp: 'ok',
  Options: 'bad',
};

const DRIFT_PILLS: Record<DriftStatus, [PillKind, string]> = {
  InBand: ['ok', 'In band'],
  AtEdge: ['warn', 'At edge'],
  OutOfBand: ['bad', 'Out of band'],
  NoModel: ['neutral', 'No model'],
};

const ORDER_PILLS: Record<OrderStatus, PillKind> = {
  Pending: 'neutral',
  Working: 'info',
  PartiallyFilled: 'info',
  Filled: 'ok',
  Cancelled: 'neutral',
  Rejected: 'bad',
  Failed: 'bad',
};

const BACKTEST_PILLS: Record<BacktestStatus, PillKind> = {
  Queued: 'neutral',
  Running: 'info',
  Completed: 'ok',
  Failed: 'bad',
};

/** Pill colour and label for a known enum value; unknown values fall back to a neutral pill with the raw text. */
export function statusPill(of: StatusOf, value: string): PillSpec {
  switch (of) {
    case 'mode':
      return {
        kind: (value.toLowerCase() as PillKind) || 'neutral',
        label: value,
        dot: true,
      };
    case 'stage':
      return {
        kind: STAGE_PILLS[value as AccountStage] ?? 'neutral',
        label: value,
        dot: false,
      };
    case 'proposal':
      return {
        kind: PROPOSAL_PILLS[value as ProposalStatus] ?? 'neutral',
        label: words(value),
        dot: true,
      };
    case 'version':
      return {
        kind: VERSION_PILLS[value as ModelVersionStatus] ?? 'neutral',
        label: words(value),
        dot: false,
      };
    case 'kind':
      return {
        kind: KIND_PILLS[value as ModelKind] ?? 'neutral',
        label: MODEL_KIND_LABELS[value as ModelKind] ?? value,
        dot: false,
      };
    case 'drift': {
      const [kind, label] = DRIFT_PILLS[value as DriftStatus] ?? ['neutral', value];
      return { kind, label, dot: false };
    }
    case 'order':
      return {
        kind: ORDER_PILLS[value as OrderStatus] ?? 'neutral',
        label: words(value),
        dot: true,
      };
    case 'backtest':
      return {
        kind: BACKTEST_PILLS[value as BacktestStatus] ?? 'neutral',
        label: value,
        dot: true,
      };
    case 'firm':
      return {
        kind: value === 'Active' ? 'ok' : value === 'Suspended' ? 'bad' : 'warn',
        label: value,
        dot: true,
      };
    default:
      return { kind: 'neutral', label: value, dot: false };
  }
}

/** Brand colour per asset for weight bars; unknown assets get a neutral grey-green. */
const TOKEN_COLORS: Record<string, string> = {
  BTC: '#f7931a',
  ETH: '#627eea',
  SOL: '#9945ff',
  USDC: '#2775ca',
  USDT: '#26a17b',
  USD: '#5b6670',
  DAI: '#f5ac37',
  LINK: '#2a5ada',
  AVAX: '#e84142',
  ADA: '#0d1e30',
  APT: '#2b2b2b',
  SUI: '#4da2ff',
  XRP: '#23292f',
  BNB: '#f0b90b',
  TRX: '#eb0029',
  TON: '#0098ea',
  DOT: '#e6007a',
  NEAR: '#00c08b',
  UNI: '#ff007a',
  AAVE: '#b6509e',
  MKR: '#1aab9b',
  LDO: '#f69988',
  CRV: '#40649f',
  LTC: '#345d9d',
  BCH: '#8dc351',
  DOGE: '#c2a633',
  XLM: '#000000',
  HBAR: '#222222',
};

export function tokenColor(asset: string): string {
  const key: string = asset.toUpperCase().replace(/-PERP$/, '');
  return TOKEN_COLORS[key] ?? '#8a9a90';
}

const AVATAR_COLORS: string[] = [
  '#1b7a3a',
  '#0e7c86',
  '#5b3fb8',
  '#b25e00',
  '#0958d9',
  '#8a2f6b',
  '#3c6e71',
  '#7a5c00',
];

/** Stable colour for a name (same name, same colour everywhere). */
export function avatarColor(name: string): string {
  let hash: number = 0;
  for (const ch of name) {
    hash = (hash * 31 + ch.charCodeAt(0)) >>> 0;
  }
  return AVATAR_COLORS[hash % AVATAR_COLORS.length];
}

/** Up to two initials ("Okafor Family Trust" -> "OF"). */
export function initials(name: string): string {
  return name
    .split(/[\s—–-]+/)
    .filter(Boolean)
    .slice(0, 2)
    .map((w) => w[0].toUpperCase())
    .join('');
}
