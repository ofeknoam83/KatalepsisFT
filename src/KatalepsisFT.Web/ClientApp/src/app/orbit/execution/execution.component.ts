// Copied from Katalepsis Rest/ClientApp/src/app/ria/execution/execution.component.ts at commit 9847e4f.
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RouterModule } from '@angular/router';
import { forkJoin, interval, of } from 'rxjs';
import { catchError, map, switchMap } from 'rxjs/operators';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { utc } from '../shared/utc';
import { RiaApiService } from '../api/ria-api.service';
import {
  AuditEvent,
  ExecutionStatus,
  HaltedAccount,
  ProposalDetail,
  ProposalOrder,
  ProposalSummary,
} from '../models/ria.models';
import { dateTime, num, usd, userLabel, words } from '../shared/ria-format';
import {
  RiaBannerComponent,
  RiaCardComponent,
  RiaEmptyComponent,
  RiaEntityComponent,
  RiaKpiComponent,
  RiaKvComponent,
  RiaPageHeadComponent,
  RiaStatusComponent,
  RiaTimelineComponent,
  TimelineItem,
} from '../shared/ria-kit.components';
import { RiaPromptService } from '../shared/ria-prompt.service';
import { RiaSessionService } from '../shared/ria-session.service';

interface RecentRow {
  proposal: ProposalDetail;
  filled: number;
  leg: ProposalOrder | null;
  fees: number;
  completedAt: string;
}

const HALT_TYPES: ReadonlySet<string> = new Set([
  'ModuleHalted',
  'HaltReleased',
  'AccountHalted',
  'AccountResumed',
]);

/** The halt of an account is audited twice (by the handler and by the execution control): keep one line per minute. */
function dedupe(events: AuditEvent[]): AuditEvent[] {
  const seen: Set<string> = new Set();
  return events.filter((e: AuditEvent) => {
    const key: string = `${e.type}|${e.subjectType}|${e.subjectId}|${e.createdAt.slice(0, 16)}`;
    if (seen.has(key)) {
      return false;
    }
    seen.add(key);
    return true;
  });
}

/** Execution: module state, worker, halted accounts, what runs now and recently, kill switch, halt history. */
@Component({
  selector: 'app-ria-execution',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    RouterModule,
    NzButtonModule,
    NzIconModule,
    NzSkeletonModule,
    RiaBannerComponent,
    RiaCardComponent,
    RiaEmptyComponent,
    RiaEntityComponent,
    RiaKpiComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaStatusComponent,
    RiaTimelineComponent,
  ],
  template: `
    <div data-testid="execution">
      <app-ria-page-head title="Execution">
        <span eyebrow>Orbit</span>
        <ng-container meta>
          <span>Module state, execution worker and kill switch</span>
          <span>Refreshes every 10 s</span>
        </ng-container>
        <button
          actions
          nz-button
          (click)="load()"
          [disabled]="loading()"
          data-testid="execution-refresh"
        >
          <span nz-icon nzType="reload"></span>Refresh
        </button>
      </app-ria-page-head>

      @if (loading() && !status()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 6 }" />
      } @else if (status(); as s) {
        @if (s.moduleHalted) {
          <app-ria-banner
            kind="bad"
            title="Orbit is halted"
            [desc]="s.haltReason ?? 'No reason recorded.'"
            testId="halted-banner"
          />
        } @else if (!s.workerOnline) {
          <app-ria-banner
            kind="warn"
            title="The execution worker is not running"
            [desc]="offlineText(s)"
            testId="worker-offline-banner"
          />
        } @else {
          <app-ria-banner
            kind="ok"
            title="Execution is active"
            desc="Approved proposals are picked up and executed by the execution worker."
            testId="active-banner"
          />
        }

        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-state"
            label="Module"
            [value]="s.moduleHalted ? 'Halted' : 'Active'"
            [tone]="s.moduleHalted ? 'bad' : 'good'"
            [hint]="s.moduleHalted ? (s.haltReason ?? '') : 'not halted'"
          />
          <app-ria-kpi
            testId="kpi-worker"
            label="Execution worker"
            [value]="s.workerOnline ? 'Online' : 'Offline'"
            [tone]="s.workerOnline ? 'good' : 'bad'"
            [hint]="workerHint(s)"
          />
          <app-ria-kpi
            testId="kpi-active"
            label="Active proposals"
            [value]="s.activeProposals"
            hint="approved or executing"
          />
          <app-ria-kpi
            testId="kpi-open-orders"
            label="Open orders"
            [value]="s.openOrders"
            hint="across all accounts"
          />
          <app-ria-kpi
            testId="kpi-halted-accounts"
            label="Halted accounts"
            [value]="s.haltedAccounts"
            [tone]="s.haltedAccounts ? 'warn' : ''"
            [accent]="true"
            [hint]="haltedHint(s)"
          />
          <app-ria-kpi
            testId="kpi-poll"
            label="Executor poll"
            value="10 s"
            hint="approval to first order"
          />
        </div>

        <div class="ria-main">
          <div>
            <app-ria-card
              title="Executing now"
              [sub]="executing().length + ' proposals'"
              [flush]="executing().length > 0"
              testId="executing-card"
            >
              <a class="small" extra [routerLink]="['/orbit/proposals']"
                >Proposals queue <span nz-icon nzType="right"></span
              ></a>
              @if (executing().length) {
                <table class="ria-rt dense">
                  <thead>
                    <tr>
                      <th>Proposal</th>
                      <th>Account</th>
                      <th>Mode</th>
                      <th>Status</th>
                      <th class="num">Orders</th>
                      <th class="num">Notional</th>
                      <th></th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (p of executing(); track p.id) {
                      <tr>
                        <td class="ria-dark">#{{ p.id }}</td>
                        <td>
                          <app-ria-entity [name]="p.accountName" size="sm">{{
                            p.firmName
                          }}</app-ria-entity>
                        </td>
                        <td><app-ria-status of="mode" [value]="p.mode" /></td>
                        <td>
                          <app-ria-status of="proposal" [value]="p.status" />
                        </td>
                        <td class="num">{{ p.orderCount }}</td>
                        <td class="num">{{ usd(p.notionalUsd) }}</td>
                        <td class="act">
                          <a [routerLink]="['/orbit/proposals', p.id]"
                            >Open <span nz-icon nzType="right"></span
                          ></a>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty icon="thunderbolt"
                  >Nothing is executing. Approved proposals are picked up within 10
                  seconds.</app-ria-empty
                >
              }
            </app-ria-card>

            <app-ria-card
              title="Halted accounts"
              [sub]="s.haltedAccountRows.length + ' accounts'"
              [flush]="s.haltedAccountRows.length > 0"
              testId="halted-card"
            >
              <span class="ria-hint" extra style="margin: 0"
                >Proposals for halted accounts are blocked by the pre-trade checks</span
              >
              @if (s.haltedAccountRows.length) {
                <table class="ria-rt dense">
                  <thead>
                    <tr>
                      <th>Account</th>
                      <th>Reason</th>
                      <th>Halted by</th>
                      <th>Halted at</th>
                      <th></th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (h of s.haltedAccountRows; track h.accountId) {
                      <tr class="flag" [attr.data-testid]="'halted-' + h.accountId">
                        <td>
                          <app-ria-entity [name]="h.name" size="sm">{{
                            h.firmName
                          }}</app-ria-entity>
                        </td>
                        <td class="reason">{{ h.reason ?? '—' }}</td>
                        <td>
                          {{
                            h.haltedByUserId !== null && h.haltedByUserId !== undefined
                              ? userLabel(h.haltedByUserId)
                              : '—'
                          }}
                        </td>
                        <td class="ria-muted ria-cell-tight">
                          {{ h.haltedAt ? dateTime(h.haltedAt) : '—' }}
                        </td>
                        <td class="act">
                          @if (session.canWrite()) {
                            <button
                              nz-button
                              nzSize="small"
                              [attr.data-testid]="'resume-' + h.accountId"
                              [nzLoading]="busy() === 'resume-' + h.accountId"
                              [disabled]="busy() !== null"
                              (click)="resume(h)"
                            >
                              <span nz-icon nzType="play-circle"></span>Resume
                            </button>
                          } @else {
                            <a [routerLink]="['/orbit/accounts', h.accountId]"
                              >Open <span nz-icon nzType="right"></span
                            ></a>
                          }
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty icon="check-circle">No account is halted.</app-ria-empty>
              }
            </app-ria-card>

            <app-ria-card
              title="Recent executions"
              [sub]="'last ' + recent().length + ' completed proposals'"
              [flush]="recent().length > 0"
              testId="recent-card"
            >
              <a class="small" extra [routerLink]="['/orbit/proposals']"
                >All proposals <span nz-icon nzType="right"></span
              ></a>
              @if (recent().length) {
                <table class="ria-rt dense">
                  <thead>
                    <tr>
                      <th>Proposal</th>
                      <th>Account</th>

                      <th class="num">Orders filled</th>
                      <th>Largest leg</th>
                      <th class="num">Notional</th>
                      <th class="num">Fees</th>
                      <th>Completed</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (r of recent(); track r.proposal.id) {
                      <tr>
                        <td>
                          <a class="ria-dark" [routerLink]="['/orbit/proposals', r.proposal.id]"
                            >#{{ r.proposal.id }}</a
                          >
                        </td>
                        <td>
                          <app-ria-entity [name]="r.proposal.accountName" size="sm">{{
                            r.proposal.firmName
                          }}</app-ria-entity>
                        </td>
                        <td class="num">{{ r.filled }} of {{ r.proposal.orders.length }}</td>
                        <td class="ria-cell-tight">
                          @if (r.leg; as leg) {
                            <span [class]="leg.side === 'Buy' ? 'side-buy' : 'side-sell'">{{
                              leg.side
                            }}</span>
                            &nbsp;<span class="ria-dark">{{ leg.symbol }}</span>
                            <div class="small ria-muted">
                              {{ num(leg.filledQuantity || leg.quantity, 4) }} @
                              {{ usd(leg.averagePrice || leg.referencePrice, 2) }}
                              avg
                            </div>
                          } @else {
                            <span class="ria-muted">—</span>
                          }
                        </td>
                        <td class="num">{{ usd(r.proposal.notionalUsd) }}</td>
                        <td class="num">{{ usd(r.fees, 2) }}</td>
                        <td class="ria-muted">
                          {{ dateTime(r.completedAt) }}
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty>No proposal has completed yet.</app-ria-empty>
              }
            </app-ria-card>

            <p class="ria-hint">
              Single accounts can be halted from their own page. Proposals in flight are listed
              under
              <a [routerLink]="['/orbit/proposals']">Proposals</a>.
            </p>
          </div>

          <div>
            <div class="ria-rc killcard" data-testid="kill-switch">
              <div class="rh"><h4>Kill switch</h4></div>
              <div class="rb">
                @if (s.moduleHalted) {
                  <p>
                    Releasing the halt lets approved proposals run again. Only an Admin other than
                    the one who halted Orbit can release it.
                  </p>
                  @if (session.isAdmin() && s.activeHaltId !== null) {
                    <button
                      nz-button
                      nzType="primary"
                      nzBlock
                      data-testid="release-halt"
                      [nzLoading]="busy() === 'release'"
                      [disabled]="busy() !== null"
                      (click)="release(s.activeHaltId)"
                    >
                      Release halt
                    </button>
                  } @else {
                    <span class="ria-muted">Ask a second Admin to release the halt.</span>
                  }
                } @else {
                  <p>
                    Halting stops everything in Orbit immediately: the module's open orders are
                    cancelled and no proposal runs until a second Admin releases the halt. Positions
                    are not closed. The rest of the Fund Terminal is not affected.
                  </p>
                  @if (session.canWrite()) {
                    <button
                      nz-button
                      nzDanger
                      nzType="primary"
                      nzBlock
                      data-testid="halt-module"
                      [nzLoading]="busy() === 'halt'"
                      [disabled]="busy() !== null"
                      (click)="halt()"
                    >
                      <span nz-icon nzType="stop"></span>Halt Orbit
                    </button>
                  }
                  <div class="rule">
                    <span nz-icon nzType="info-circle"></span>
                    <div>
                      Only an Admin other than the one who halted can release the halt. You are
                      asked for a reason and to type
                      <b class="ria-dark">HALT</b>.
                    </div>
                  </div>
                }
              </div>
            </div>

            <app-ria-card title="Execution worker" sub="RiaExecutionWorker" testId="worker-card">
              <div class="ria-kvl">
                <app-ria-kv k="Instance"
                  ><span class="mono">{{ s.worker?.instance || '—' }}</span></app-ria-kv
                >
                <app-ria-kv k="Version"
                  ><span class="mono">{{ s.worker?.version || '—' }}</span></app-ria-kv
                >
                <app-ria-kv k="Started">{{
                  s.worker ? dateTime(s.worker.startedAt) : '—'
                }}</app-ria-kv>
                <app-ria-kv k="Last heartbeat">{{ lastSeen(s) }}</app-ria-kv>
                <app-ria-kv k="Poll interval">10 s</app-ria-kv>
                <app-ria-kv k="Valuation">every 1 h</app-ria-kv>
                <app-ria-kv k="Backtests">every 15 s</app-ria-kv>
              </div>
            </app-ria-card>

            <app-ria-card title="Halt history" sub="module and accounts" testId="halt-history">
              <app-ria-timeline [items]="haltHistory()" />
            </app-ria-card>
          </div>
        </div>
      }
    </div>
  `,
})
export class ExecutionComponent implements OnInit {
  protected readonly userLabel: typeof userLabel = userLabel;
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly usd: typeof usd = usd;
  public readonly num: typeof num = num;
  public readonly dateTime: typeof dateTime = dateTime;

  public readonly status = signal<ExecutionStatus | null>(null);
  public readonly proposals = signal<ProposalSummary[]>([]);
  public readonly recent = signal<RecentRow[]>([]);
  public readonly audit = signal<AuditEvent[]>([]);
  public readonly accountNames = signal<Map<number, string>>(new Map());
  public readonly loading = signal<boolean>(true);
  public readonly busy = signal<string | null>(null);

  public readonly executing = computed<ProposalSummary[]>(() =>
    this.proposals()
      .filter((p) => p.status === 'Approved' || p.status === 'Executing')
      .sort((a, b) => b.id - a.id),
  );
  public readonly haltHistory = computed<TimelineItem[]>(() =>
    this.audit()
      .filter((e) => HALT_TYPES.has(e.type))
      .map((e: AuditEvent): TimelineItem => {
        const reason: string = String(e.payload?.['reason'] ?? '');
        const name: string =
          e.subjectType === 'Account'
            ? (this.accountNames().get(e.subjectId) ?? `account #${e.subjectId}`)
            : '';
        const titles: Record<string, string> = {
          ModuleHalted: `Module halted${reason ? ': ' + reason : ''}`,
          HaltReleased: `Halt released (${words(String(e.payload?.['scope'] ?? 'Module'))})`,
          AccountHalted: `Account halted: ${name}${reason ? ' · ' + reason : ''}`,
          AccountResumed: `Account resumed: ${name}`,
        };
        return {
          state: e.type === 'ModuleHalted' || e.type === 'AccountHalted' ? 'bad' : 'ok',
          title: titles[e.type],
          sub: `${userLabel(e.userId)} · ${dateTime(e.createdAt)}`,
        };
      }),
  );

  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);
  private readonly _destroyRef: DestroyRef = inject(DestroyRef);

  ngOnInit(): void {
    this.load();
    interval(10000)
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(() => {
        if (this.busy() === null) {
          this.refresh();
        }
      });
  }

  public load(silent: boolean = false): void {
    if (!silent) {
      this.loading.set(true);
    }
    forkJoin({
      status: this._api.executionStatus(),
      proposals: this._api.proposals().pipe(catchError(() => of<ProposalSummary[]>([]))),
      accounts: this._api.accounts().pipe(catchError(() => of([]))),
      execution: this._api.audit('Execution').pipe(catchError(() => of<AuditEvent[]>([]))),
      halts: this._api.audit('Halt').pipe(catchError(() => of<AuditEvent[]>([]))),
      accountEvents: this._api.audit('Account').pipe(catchError(() => of<AuditEvent[]>([]))),
    }).subscribe({
      next: (result) => {
        this.status.set(result.status);
        this.proposals.set(result.proposals);
        this.accountNames.set(
          new Map(result.accounts.map((a) => [a.id, a.name] as [number, string])),
        );
        this.audit.set(
          dedupe(
            [...result.execution, ...result.halts, ...result.accountEvents]
              .filter((e) => HALT_TYPES.has(e.type))
              .sort((a, b) => b.id - a.id),
          ).slice(0, 12),
        );
        this.loading.set(false);
        this.loadRecent(result.proposals);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        this.session.fail(err, 'Could not load the execution status.');
      },
    });
  }

  public async halt(): Promise<void> {
    const reason: string | null = await this._prompt.ask({
      title: 'Halt Orbit',
      message:
        'This stops all RIA execution immediately. Open orders of the module are cancelled; positions stay as they are. A second Admin must release the halt.',
      label: 'Reason',
      okText: 'Halt now',
      danger: true,
      required: true,
      confirmWord: 'HALT',
    });
    if (reason === null) {
      return;
    }
    this.busy.set('halt');
    this._api.haltModule(reason).subscribe({
      next: (status: ExecutionStatus) => {
        this.busy.set(null);
        this.status.set(status);
        this.load();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not halt the module.');
      },
    });
  }

  public async release(haltId: number): Promise<void> {
    const ok: string | null = await this._prompt.ask({
      title: 'Release the halt',
      message:
        'Approved proposals can run again. The API only accepts this from an Admin other than the one who halted.',
      okText: 'Release halt',
      confirmOnly: true,
    });
    if (ok === null) {
      return;
    }
    this.busy.set('release');
    this._api.releaseHalt(haltId).subscribe({
      next: (status: ExecutionStatus) => {
        this.busy.set(null);
        this.status.set(status);
        this.load();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not release the halt.');
      },
    });
  }

  public async resume(halted: HaltedAccount): Promise<void> {
    const reason: string | null = await this._prompt.ask({
      title: `Resume ${halted.name}`,
      message: halted.reason
        ? `Halted for: ${halted.reason}. The API only accepts this from a user other than the one who halted.`
        : 'The API only accepts this from a user other than the one who halted.',
      label: 'Reason',
      okText: 'Resume account',
      required: true,
    });
    if (reason === null) {
      return;
    }
    this.busy.set(`resume-${halted.accountId}`);
    this._api.resumeAccount(halted.accountId, reason).subscribe({
      next: () => {
        this.busy.set(null);
        this.load();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not resume the account.');
      },
    });
  }

  public workerHint(s: ExecutionStatus): string {
    const parts: string[] = [this.ago(s.workerLastSeenAt)];
    if (s.worker) {
      parts.push(s.worker.instance, `v${s.worker.version}`);
    }
    return parts.join(' · ');
  }

  public haltedHint(s: ExecutionStatus): string {
    const names: string[] = s.haltedAccountRows.map((h) => h.name);
    return names.length
      ? names.slice(0, 2).join(', ') + (names.length > 2 ? ` +${names.length - 2}` : '')
      : 'none';
  }

  public lastSeen(s: ExecutionStatus): string {
    return s.workerLastSeenAt
      ? `${dateTime(s.workerLastSeenAt)} · ${this.ago(s.workerLastSeenAt)}`
      : 'Never';
  }

  public offlineText(s: ExecutionStatus): string {
    const since: string = s.workerLastSeenAt
      ? `No heartbeat from the Orbit worker since ${dateTime(s.workerLastSeenAt)}.`
      : 'The Orbit worker has never reported a heartbeat.';
    return `${since} Approved proposals and queued backtests wait until it runs again.`;
  }

  private ago(iso: string | null): string {
    if (!iso) {
      return 'never seen';
    }
    const seconds: number = Math.max(
      0,
      Math.round((Date.now() - Date.parse(utc(iso) ?? iso)) / 1000),
    );
    if (seconds < 90) {
      return `last seen ${seconds} s ago`;
    }
    const minutes: number = Math.round(seconds / 60);
    return minutes < 120
      ? `last seen ${minutes} min ago`
      : `last seen ${Math.round(minutes / 60)} h ago`;
  }

  /** The last five completed proposals with their fills (one detail call each). */
  private loadRecent(proposals: ProposalSummary[]): void {
    const done: ProposalSummary[] = proposals
      .filter((p) => p.status === 'Completed' || p.status === 'PartiallyCompleted')
      .sort(
        (a, b) =>
          Date.parse(utc(b.createdAt) ?? b.createdAt) - Date.parse(utc(a.createdAt) ?? a.createdAt),
      )
      .slice(0, 5);
    if (done.length === 0) {
      this.recent.set([]);
      return;
    }
    of(done)
      .pipe(
        switchMap((list) =>
          forkJoin(
            list.map((p) =>
              this._api.proposal(p.id).pipe(catchError(() => of<ProposalDetail | null>(null))),
            ),
          ),
        ),
        map((details: (ProposalDetail | null)[]) =>
          details
            .filter((d): d is ProposalDetail => d !== null)
            .map((d: ProposalDetail): RecentRow => this.toRecent(d)),
        ),
      )
      .subscribe({
        next: (rows: RecentRow[]) => this.recent.set(rows),
        error: () => this.recent.set([]),
      });
  }

  private toRecent(d: ProposalDetail): RecentRow {
    const filled: number = d.orders.filter((o) => o.status === 'Filled').length;
    const leg: ProposalOrder | null = d.orders.reduce(
      (best: ProposalOrder | null, o: ProposalOrder) =>
        best === null || o.notionalUsd > best.notionalUsd ? o : best,
      null,
    );
    const finished: string | undefined = [...d.timeline]
      .reverse()
      .find((t) => /finished|completed/i.test(t.text))?.at;
    return {
      proposal: d,
      filled,
      leg,
      fees: d.orders.reduce((sum: number, o: ProposalOrder) => sum + o.feesUsd, 0),
      completedAt: finished ?? d.timeline.at(-1)?.at ?? d.createdAt,
    };
  }

  /** Silent refresh for the poll: status, queue and recent executions alike, so a finished proposal leaves "Executing now". */
  private refresh(): void {
    this.load(true);
  }
}
