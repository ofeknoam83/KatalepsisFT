// Copied from Katalepsis Rest/ClientApp/src/app/ria/home/ria-home.component.ts at commit 9847e4f.
import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { RouterModule } from '@angular/router';
import { forkJoin, of } from 'rxjs';
import { catchError } from 'rxjs/operators';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzDropDownModule } from 'ng-zorro-antd/dropdown';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzMenuModule } from 'ng-zorro-antd/menu';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { utc } from '../shared/utc';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountSummary,
  DemoSeedResult,
  ExecutionStatus,
  FirmSummary,
  ModelSummary,
  ProposalSummary,
  FeeSummary,
  TaxSummary,
} from '../models/ria.models';
import { kindLabel, pp, usd, usdCompact, words } from '../shared/ria-format';
import {
  RiaCardComponent,
  RiaEmptyComponent,
  RiaEntityComponent,
  RiaKpiComponent,
  RiaKvComponent,
  RiaPageHeadComponent,
  RiaPillComponent,
  RiaStatusComponent,
} from '../shared/ria-kit.components';
import { PillKind } from '../shared/ria-format';
import { RiaPromptService } from '../shared/ria-prompt.service';
import { RiaSessionService } from '../shared/ria-session.service';

type AttentionGroup = 'drift' | 'approvals' | 'halts';

interface AttentionItem {
  kind: PillKind;
  group: AttentionGroup;
  title: string;
  sub: string;
  status: string;
  action: string;
  link: (string | number)[];
  testId: string;
}

interface FirmRow {
  firm: FirmSummary;
  share: number;
}

interface CountRow {
  label: string;
  count: number;
  kind: PillKind;
}

const WEEK_MS: number = 7 * 24 * 60 * 60 * 1000;

/** Overview: KPI strip, what needs attention, firms with their share of AUM, drift mix, proposals of the week, execution. */
@Component({
  selector: 'app-ria-home',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    DatePipe,
    RouterModule,
    NzButtonModule,
    NzDropDownModule,
    NzIconModule,
    NzMenuModule,
    NzSkeletonModule,
    RiaCardComponent,
    RiaEmptyComponent,
    RiaEntityComponent,
    RiaKpiComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
  ],
  template: `
    <div data-testid="ria-home">
      <app-ria-page-head title="Overview">
        <span eyebrow>Orbit</span>
        <ng-container meta>
          <span>{{ now | date: 'EEEE d MMM yyyy · HH:mm' : 'UTC' }} UTC</span>
          @if (execution(); as ex) {
            <app-ria-pill [kind]="ex.workerOnline ? 'ok' : 'warn'" [dot]="true" testId="worker-pill"
              >Execution worker {{ ex.workerOnline ? 'online' : 'offline' }}</app-ria-pill
            >
          }
        </ng-container>
        <ng-container actions>
          @if (session.isAdmin()) {
            <button
              nz-button
              nz-dropdown
              [nzDropdownMenu]="moreMenu"
              nzTrigger="click"
              nzPlacement="bottomRight"
              data-testid="more-actions"
              [nzLoading]="busy() !== null"
            >
              More <span nz-icon nzType="down"></span>
            </button>
            <nz-dropdown-menu #moreMenu="nzDropdownMenu">
              <ul nz-menu>
                <li
                  nz-menu-item
                  data-testid="seed-demo"
                  [nzDisabled]="busy() !== null"
                  (click)="seedDemo()"
                >
                  Load example data
                </li>
                @if (hasDemo()) {
                  <li
                    nz-menu-item
                    nzDanger
                    data-testid="remove-demo"
                    [nzDisabled]="busy() !== null"
                    (click)="removeDemo()"
                  >
                    Remove example data
                  </li>
                }
                <li
                  nz-menu-item
                  data-testid="sync-catalogue"
                  [nzDisabled]="busy() !== null"
                  (click)="syncCatalogue()"
                >
                  Refresh model catalogue
                </li>
              </ul>
            </nz-dropdown-menu>
            <button
              nz-button
              nzType="primary"
              data-testid="new-firm"
              [routerLink]="['/orbit/firms/new']"
            >
              <span nz-icon nzType="plus"></span>New RIA
            </button>
          }
        </ng-container>
      </app-ria-page-head>

      @if (loading()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 8 }" />
      } @else {
        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-rias"
            label="RIAs"
            [value]="firms().length"
            [accent]="true"
            [hint]="firmsHint()"
          />
          <app-ria-kpi
            testId="kpi-smas"
            label="Accounts (SMAs)"
            [value]="accounts().length"
            [hint]="accountsHint()"
          />
          <app-ria-kpi
            testId="kpi-aum"
            label="Assets under management"
            [value]="usdCompact(aum())"
            [hint]="usd(aum())"
          />
          <app-ria-kpi
            testId="kpi-out-of-band"
            label="Out of band"
            [value]="outOfBand().length"
            [tone]="outOfBand().length ? 'bad' : 'good'"
            [accent]="true"
            [hint]="
              atEdge().length ? atEdge().length + ' at the band edge' : 'none at the band edge'
            "
          />
          <app-ria-kpi
            testId="kpi-pending"
            label="Pending proposals"
            [value]="pending().length"
            [tone]="pending().length ? 'warn' : ''"
            [accent]="true"
            [hint]="pending().length ? 'awaiting approval' : 'none waiting'"
          />
          @if (tax(); as t) {
            <app-ria-kpi
              testId="kpi-harvest"
              label="Losses available to harvest"
              [value]="usdCompact(t.harvestableLossUsd)"
              [hint]="
                'about ' +
                usdCompact(t.estimatedTaxSavingUsd) +
                ' of tax saved · ' +
                t.accountsWithLosses +
                (t.accountsWithLosses === 1 ? ' account' : ' accounts')
              "
            />
          }
        </div>

        <div class="ria-main">
          <div>
            <app-ria-card
              title="Needs attention"
              [sub]="attention().length + ' items'"
              [flush]="true"
              testId="attention-card"
            >
              <span class="ria-segs" extra>
                @for (seg of segments; track seg.key) {
                  <button
                    type="button"
                    [class.on]="attentionFilter() === seg.key"
                    [attr.data-testid]="'attention-' + seg.key"
                    (click)="attentionFilter.set(seg.key)"
                  >
                    {{ seg.label }}
                  </button>
                }
              </span>
              @if (visibleAttention().length) {
                <table class="ria-rt ria-attn dense">
                  <tbody>
                    @for (item of visibleAttention(); track item.testId) {
                      <tr [attr.data-testid]="item.testId">
                        <td>
                          <app-ria-pill [kind]="item.kind" [dot]="true" />
                        </td>
                        <td>
                          <app-ria-entity [name]="item.title">{{ item.sub }}</app-ria-entity>
                        </td>
                        <td>
                          <app-ria-pill [kind]="item.kind">{{ item.status }}</app-ria-pill>
                        </td>
                        <td class="act">
                          <a [routerLink]="item.link"
                            >{{ item.action }} <span nz-icon nzType="right"></span
                          ></a>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty icon="check-circle">Nothing needs attention.</app-ria-empty>
              }
            </app-ria-card>

            <app-ria-card title="RIA firms" [flush]="true" testId="firms-card">
              @if (firmRows().length) {
                <table class="ria-rt">
                  <thead>
                    <tr>
                      <th style="width: 34%">Firm</th>
                      <th>Status</th>
                      <th class="num">Accounts</th>
                      <th class="num">AUM</th>
                      <th style="width: 110px">Share of AUM</th>
                      <th class="num">Fee</th>
                      <th></th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (row of firmRows(); track row.firm.id) {
                      <tr [attr.data-testid]="'firm-row-' + row.firm.id">
                        <td>
                          <app-ria-entity [name]="row.firm.name"
                            >{{ row.firm.accountCount }}
                            {{
                              row.firm.accountCount === 1 ? 'account' : 'accounts'
                            }}</app-ria-entity
                          >
                        </td>
                        <td class="ria-cell-tight">
                          <app-ria-status of="firm" [value]="row.firm.status" />
                          @if (row.firm.isDemo) {
                            <app-ria-pill kind="demo">Demo</app-ria-pill>
                          }
                        </td>
                        <td class="num">{{ row.firm.accountCount }}</td>
                        <td class="num">{{ usdCompact(row.firm.aumUsd) }}</td>
                        <td>
                          <div class="ria-wb thin">
                            <i [style.width.%]="row.share * 100" style="background: var(--ria)"></i>
                          </div>
                        </td>
                        <td class="num">
                          {{ row.firm.platformFeeBps }} bps
                          @if (yearlyFee(row.firm.id); as yearly) {
                            <div class="small ria-muted">about {{ usdCompact(yearly) }} a year</div>
                          }
                        </td>
                        <td class="act">
                          <a [routerLink]="['/orbit/firms', row.firm.id]"
                            >Open <span nz-icon nzType="right"></span
                          ></a>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty
                  >No RIA firms yet. Load example data or onboard a new RIA.</app-ria-empty
                >
              }
            </app-ria-card>
          </div>

          <div>
            <app-ria-card title="Drift across accounts" testId="drift-card">
              <div class="ria-ringwrap">
                <div class="ria-ring" [style.background]="ringStyle()">
                  <i>{{ accounts().length }}</i>
                </div>
                <div class="ria-kvl" style="flex: 1">
                  @for (row of driftMix(); track row.label) {
                    <app-ria-kv [k]="row.label">{{ row.count }}</app-ria-kv>
                  }
                </div>
              </div>
              <div class="ria-hint ria-mt">
                Drift is measured against each account's model band, from the latest valuation.
              </div>
            </app-ria-card>

            <app-ria-card title="Proposals this week" testId="week-card">
              <div class="ria-side-list">
                @for (row of weekCounts(); track row.label) {
                  <div class="li">
                    <app-ria-pill [kind]="row.kind" [dot]="true" />
                    <span class="lt">{{ row.label }}</span>
                    <span class="lx ria-dark">{{ row.count }}</span>
                  </div>
                }
              </div>
              <div class="ria-hint ria-mt">
                <a [routerLink]="['/orbit/proposals']"
                  >Open the proposals queue <span nz-icon nzType="right"></span
                ></a>
              </div>
            </app-ria-card>

            <app-ria-card title="Execution" testId="execution-card">
              <a class="small" extra [routerLink]="['/orbit/execution']"
                >Execution <span nz-icon nzType="right"></span
              ></a>
              @if (execution(); as ex) {
                <div class="ria-side-list">
                  <div class="li">
                    <app-ria-pill [kind]="ex.workerOnline ? 'ok' : 'warn'" [dot]="true" />
                    <span class="lt">Worker</span>
                    <span class="lx ria-muted small">{{ workerText(ex) }}</span>
                  </div>
                  <div class="li">
                    <app-ria-pill [kind]="ex.moduleHalted ? 'bad' : 'ok'" [dot]="true" />
                    <span class="lt">Module</span>
                    <span class="lx ria-muted small">{{
                      ex.moduleHalted ? 'Halted' : 'Active'
                    }}</span>
                  </div>
                  <div class="li">
                    <app-ria-pill [kind]="ex.haltedAccounts ? 'bad' : 'neutral'" [dot]="true" />
                    <span class="lt">Halted accounts</span>
                    <span class="lx ria-dark">{{ ex.haltedAccounts }}</span>
                  </div>
                  <div class="li">
                    <app-ria-pill kind="neutral" [dot]="true" />
                    <span class="lt">Open orders</span>
                    <span class="lx ria-dark">{{ ex.openOrders }}</span>
                  </div>
                </div>
              } @else {
                <div class="ria-empty-line">The execution status is not available.</div>
              }
            </app-ria-card>
          </div>
        </div>
      }
    </div>
  `,
})
export class RiaHomeComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly usd: typeof usd = usd;
  public readonly usdCompact: typeof usdCompact = usdCompact;
  public readonly now: Date = new Date();
  public readonly tax = signal<TaxSummary | null>(null);
  public readonly fees = signal<ReadonlyMap<number, number>>(new Map<number, number>());

  public yearlyFee(firmId: number): number | null {
    return this.fees().get(firmId) ?? null;
  }
  public readonly segments: { key: AttentionGroup | 'all'; label: string }[] = [
    { key: 'all', label: 'All' },
    { key: 'drift', label: 'Drift' },
    { key: 'approvals', label: 'Approvals' },
    { key: 'halts', label: 'Halts' },
  ];

  public readonly loading = signal<boolean>(true);
  public readonly busy = signal<'seed' | 'remove' | 'sync' | null>(null);
  public readonly firms = signal<FirmSummary[]>([]);
  public readonly accounts = signal<AccountSummary[]>([]);
  public readonly models = signal<ModelSummary[]>([]);
  public readonly proposals = signal<ProposalSummary[]>([]);
  public readonly execution = signal<ExecutionStatus | null>(null);
  public readonly attentionFilter = signal<AttentionGroup | 'all'>('all');

  public readonly hasDemo = computed<boolean>(
    () => this.firms().some((f) => f.isDemo) || this.accounts().some((a) => a.isDemo),
  );
  public readonly outOfBand = computed<AccountSummary[]>(() =>
    this.accounts().filter((a) => a.driftStatus === 'OutOfBand'),
  );
  public readonly atEdge = computed<AccountSummary[]>(() =>
    this.accounts().filter((a) => a.driftStatus === 'AtEdge'),
  );
  public readonly pending = computed<ProposalSummary[]>(() =>
    this.proposals().filter((p) => p.status === 'PendingApproval'),
  );
  public readonly aum = computed<number>(() =>
    this.firms().reduce((sum: number, f: FirmSummary) => sum + f.aumUsd, 0),
  );
  public readonly liveCount = computed<number>(
    () => this.accounts().filter((a) => a.mode === 'Live').length,
  );

  public readonly firmRows = computed<FirmRow[]>(() => {
    const total: number = this.aum();
    return [...this.firms()]
      .sort((a: FirmSummary, b: FirmSummary) => b.aumUsd - a.aumUsd)
      .map((firm: FirmSummary): FirmRow => ({
        firm,
        share: total > 0 ? firm.aumUsd / total : 0,
      }));
  });

  public readonly attention = computed<AttentionItem[]>(() => {
    const items: AttentionItem[] = [];
    for (const a of this.accounts().filter((x) => x.isHalted)) {
      items.push({
        kind: 'bad',
        group: 'halts',
        title: a.name,
        sub: `${a.firmName} · trading halted`,
        status: 'Halted',
        action: 'Review',
        link: ['/orbit/accounts', a.id],
        testId: `attn-halt-${a.id}`,
      });
    }
    for (const a of this.outOfBand()) {
      items.push({
        kind: 'bad',
        group: 'drift',
        title: a.name,
        sub: `${a.firmName} · ${a.modelName ?? 'no model'}`,
        status: `Out of band ${pp(a.maxDriftPp)}`,
        action: 'Generate proposal',
        link: ['/orbit/accounts', a.id],
        testId: `attn-drift-${a.id}`,
      });
    }
    for (const p of this.pending()) {
      items.push({
        kind: 'warn',
        group: 'approvals',
        title: `${kindLabel(p.kind)} proposal #${p.id}`,
        sub: `${p.accountName} · ${p.orderCount} orders · ${usdCompact(p.notionalUsd)}`,
        status: 'Needs approval',
        action: 'Review',
        link: ['/orbit/proposals', p.id],
        testId: `attn-proposal-${p.id}`,
      });
    }
    for (const a of this.accounts().filter((x) => x.liveSwitchPending)) {
      items.push({
        kind: 'info',
        group: 'approvals',
        title: a.name,
        sub: `${a.firmName} · Live switch requested`,
        status: 'Admin approval pending',
        action: 'Approve',
        link: ['/orbit/accounts', a.id],
        testId: `attn-live-${a.id}`,
      });
    }
    for (const a of this.atEdge()) {
      items.push({
        kind: 'warn',
        group: 'drift',
        title: a.name,
        sub: `${a.firmName} · ${a.modelName ?? 'no model'}`,
        status: `At edge ${pp(a.maxDriftPp)}`,
        action: 'Watch',
        link: ['/orbit/accounts', a.id],
        testId: `attn-edge-${a.id}`,
      });
    }
    return items;
  });
  public readonly visibleAttention = computed<AttentionItem[]>(() => {
    const filter: AttentionGroup | 'all' = this.attentionFilter();
    return filter === 'all' ? this.attention() : this.attention().filter((i) => i.group === filter);
  });

  public readonly driftMix = computed<CountRow[]>(() => {
    const count: (status: AccountSummary['driftStatus']) => number = (
      status: AccountSummary['driftStatus'],
    ): number => this.accounts().filter((a) => a.driftStatus === status).length;
    return [
      { label: 'In band', count: count('InBand'), kind: 'ok' },
      { label: 'At edge', count: count('AtEdge'), kind: 'warn' },
      { label: 'Out of band', count: count('OutOfBand'), kind: 'bad' },
      { label: 'No model', count: count('NoModel'), kind: 'neutral' },
    ];
  });
  public readonly ringStyle = computed<string>(() => {
    const total: number = this.accounts().length;
    if (total === 0) {
      return 'var(--line)';
    }
    const colors: Record<string, string> = {
      'In band': 'var(--ok)',
      'At edge': 'var(--warn)',
      'Out of band': 'var(--bad)',
      'No model': 'var(--line-2)',
    };
    let angle: number = 0;
    const stops: string[] = [];
    for (const row of this.driftMix()) {
      const next: number = angle + (row.count / total) * 360;
      stops.push(`${colors[row.label]} ${angle}deg ${next}deg`);
      angle = next;
    }
    return `conic-gradient(${stops.join(', ')})`;
  });

  public readonly weekCounts = computed<CountRow[]>(() => {
    const since: number = Date.now() - WEEK_MS;
    const recent: ProposalSummary[] = this.proposals().filter(
      (p) => Date.parse(utc(p.createdAt) ?? p.createdAt) >= since,
    );
    const count: (...statuses: ProposalSummary['status'][]) => number = (
      ...statuses: ProposalSummary['status'][]
    ): number => recent.filter((p) => statuses.includes(p.status)).length;
    return [
      {
        label: 'Completed',
        count: count('Completed', 'PartiallyCompleted'),
        kind: 'ok',
      },
      {
        label: 'Pending approval',
        count: count('PendingApproval'),
        kind: 'warn',
      },
      {
        label: 'Rejected or failed',
        count: count('Rejected', 'Failed'),
        kind: 'bad',
      },
      { label: 'Cancelled', count: count('Cancelled'), kind: 'neutral' },
    ];
  });

  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);

  ngOnInit(): void {
    this.load();
  }

  public firmsHint(): string {
    const demo: number = this.firms().filter((f) => f.isDemo).length;
    const real: number = this.firms().length - demo;
    return `${demo} demo · ${real} onboarded`;
  }

  public accountsHint(): string {
    const invested: number = this.accounts().filter((a) => a.stage === 'Invested').length;
    const other: number = this.accounts().length - invested;
    return `${invested} invested · ${other} in earlier stages`;
  }

  public liveHint(): string {
    const pending: number = this.accounts().filter((a) => a.liveSwitchPending).length;
    const testnet: number = this.accounts().filter((a) => a.mode === 'Testnet').length;
    return `${pending} Live switch pending · ${testnet} on Testnet`;
  }

  public workerText(ex: ExecutionStatus): string {
    if (!ex.workerLastSeenAt) {
      return 'Never seen';
    }
    const seconds: number = Math.max(
      0,
      Math.round((Date.now() - Date.parse(utc(ex.workerLastSeenAt) ?? ex.workerLastSeenAt)) / 1000),
    );
    const ago: string = seconds < 90 ? `${seconds} s ago` : `${Math.round(seconds / 60)} min ago`;
    return `${ex.workerOnline ? 'Online' : 'Offline'} · heartbeat ${ago}`;
  }

  public load(): void {
    this._api.feeSummary().subscribe({
      next: (f: FeeSummary) => this.fees.set(new Map(f.firms.map((x) => [x.firmId, x.yearlyUsd]))),
      // Quiet: the column then shows only the rate.
      error: () => this.fees.set(new Map<number, number>()),
    });
    this._api.taxSummary().subscribe({
      next: (t: TaxSummary) => this.tax.set(t),
      // Quiet: without the summary the tile is simply not shown.
      error: () => this.tax.set(null),
    });
    this.loading.set(true);
    forkJoin({
      firms: this._api.firms(),
      accounts: this._api.accounts(),
      models: this._api.models(),
      proposals: this._api.proposals(),
      execution: this._api
        .executionStatus()
        .pipe(catchError(() => of<ExecutionStatus | null>(null))),
    }).subscribe({
      next: (result) => {
        this.firms.set(result.firms);
        this.accounts.set(result.accounts);
        this.models.set(result.models);
        this.proposals.set(result.proposals);
        this.execution.set(result.execution);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        this.session.fail(err, 'Could not load the RIA overview.');
      },
    });
  }

  public seedDemo(): void {
    this.busy.set('seed');
    this._api.seedDemo().subscribe({
      next: (result: DemoSeedResult) => {
        this.busy.set(null);
        this.session.success(
          `Example data loaded: ${result.firms} RIAs, ${result.accounts} accounts, ${result.models} models.`,
        );
        this.load();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not load the example data.');
      },
    });
  }

  public async removeDemo(): Promise<void> {
    const confirmed: string | null = await this._prompt.ask({
      title: 'Remove example data',
      message:
        'All example RIAs, accounts, proposals and their history are deleted. Real firms and accounts are not touched.',
      okText: 'Remove example data',
      danger: true,
      confirmOnly: true,
    });
    if (confirmed === null) {
      return;
    }
    this.busy.set('remove');
    this._api.removeDemo().subscribe({
      next: (result: DemoSeedResult) => {
        this.busy.set(null);
        this.session.success(
          `Example data removed: ${result.firms} RIAs, ${result.accounts} accounts.`,
        );
        this.load();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not remove the example data.');
      },
    });
  }

  public syncCatalogue(): void {
    this.busy.set('sync');
    this._api.syncCatalogue().subscribe({
      next: () => {
        this.busy.set(null);
        this.session.success('Model catalogue refreshed.');
        this.load();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        if (err instanceof HttpErrorResponse && (err.status === 404 || err.status === 405)) {
          // this API version has no explicit sync: the catalogue is seeded by the server, so just reload it
          this.session.success(
            'The catalogue is maintained by the server; the model list was reloaded.',
          );
          this.load();
          return;
        }
        this.session.fail(err, 'Could not sync the model catalogue.');
      },
    });
  }
}
