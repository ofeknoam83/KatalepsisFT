// Copied from Katalepsis Rest/ClientApp/src/app/ria/proposals/proposals-list.component.ts at commit 9847e4f.
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { NzPaginationModule } from 'ng-zorro-antd/pagination';
import { forkJoin, of } from 'rxjs';
import { catchError } from 'rxjs/operators';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { utc } from '../shared/utc';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountSummary,
  ExecutionMode,
  ProposalStatus,
  ProposalSummary,
} from '../models/ria.models';
import { dateTime, num, usd, usdCompact, words, kindLabel } from '../shared/ria-format';
import {
  RiaCardComponent,
  RiaEmptyComponent,
  RiaEntityComponent,
  RiaKpiComponent,
  RiaPageHeadComponent,
  RiaStatusComponent,
} from '../shared/ria-kit.components';
import { RiaSessionService } from '../shared/ria-session.service';

type Bucket = 'all' | 'pending' | 'executing' | 'completed' | 'rejected' | 'cancelled';

const BUCKETS: Record<Exclude<Bucket, 'all'>, ProposalStatus[]> = {
  pending: ['PendingApproval', 'Draft'],
  executing: ['Approved', 'Executing'],
  completed: ['Completed', 'PartiallyCompleted'],
  rejected: ['Rejected', 'Failed'],
  cancelled: ['Cancelled', 'Halted'],
};

const WEEK_MS: number = 7 * 24 * 60 * 60 * 1000;

interface Segment {
  key: Bucket;
  label: string;
}

/** Proposals of all accounts: counts by state, filters, search and a paged table. */
@Component({
  selector: 'app-ria-proposals-list',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    FormsModule,
    RouterModule,
    NzButtonModule,
    NzIconModule,
    NzInputModule,
    NzSelectModule,
    NzSkeletonModule,
    NzPaginationModule,
    RiaCardComponent,
    RiaEmptyComponent,
    RiaEntityComponent,
    RiaKpiComponent,
    RiaPageHeadComponent,
    RiaStatusComponent,
  ],
  template: `
    <div data-testid="proposals-list">
      <app-ria-page-head title="Proposals">
        <span eyebrow>Orbit</span>
        <span meta>Queue of rebalances across all accounts</span>
        <button
          actions
          nz-button
          (click)="load()"
          [disabled]="loading()"
          data-testid="proposals-refresh"
        >
          <span nz-icon nzType="reload"></span>Refresh
        </button>
      </app-ria-page-head>

      <div class="ria-filter">
        <span class="ria-segs" data-testid="status-filter">
          @for (seg of segments; track seg.key) {
            <button
              type="button"
              [class.on]="bucket() === seg.key"
              [attr.data-testid]="'bucket-' + seg.key"
              (click)="setBucket(seg.key)"
            >
              {{ seg.label }}<i class="c">{{ bucketCount(seg.key) }}</i>
            </button>
          }
        </span>
        <nz-select
          nzAllowClear
          nzShowSearch
          nzPlaceHolder="All accounts"
          class="f-account"
          data-testid="account-filter"
          [ngModel]="accountId()"
          (ngModelChange)="accountId.set($event); page.set(1)"
        >
          @for (a of accounts(); track a.id) {
            <nz-option [nzValue]="a.id" [nzLabel]="a.name" />
          }
        </nz-select>
        <nz-select
          nzAllowClear
          nzPlaceHolder="All modes"
          class="f-mode"
          data-testid="mode-filter"
          [ngModel]="mode()"
          (ngModelChange)="mode.set($event); page.set(1)"
        >
          <nz-option nzValue="Paper" nzLabel="Paper" />
          <nz-option nzValue="Testnet" nzLabel="Testnet" />
          <nz-option nzValue="Live" nzLabel="Live" />
        </nz-select>
        <nz-input-group class="f-search" [nzPrefix]="searchIcon">
          <input
            nz-input
            type="search"
            placeholder="Search account, firm, model or #id"
            data-testid="proposal-search"
            [ngModel]="query()"
            (ngModelChange)="query.set($event); page.set(1)"
          />
        </nz-input-group>
        <ng-template #searchIcon><span nz-icon nzType="search"></span></ng-template>
      </div>

      @if (loading() && !items().length) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 8 }" />
      } @else {
        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-pending"
            label="Pending approval"
            [value]="pending().length"
            [tone]="pending().length ? 'warn' : ''"
            [accent]="true"
            [hint]="pending().length ? 'waiting for a checker' : 'nothing waiting'"
          />
          <app-ria-kpi
            testId="kpi-executing"
            label="Executing"
            [value]="bucketCount('executing')"
            [hint]="bucketCount('executing') ? 'approved or in flight' : 'worker idle'"
          />
          <app-ria-kpi
            testId="kpi-completed"
            label="Completed this week"
            [value]="completedWeek().length"
            [tone]="completedWeek().length ? 'good' : ''"
            [hint]="completedHint()"
          />
          <app-ria-kpi
            testId="kpi-blocked"
            label="Blocked by checks"
            [value]="bucketCount('rejected')"
            [tone]="bucketCount('rejected') ? 'bad' : ''"
            [accent]="true"
            hint="rejected before execution"
          />
          <app-ria-kpi
            testId="kpi-notional"
            label="Notional pending"
            [value]="usdCompact(pendingNotional())"
            [hint]="pending().length + ' proposals · not yet executed'"
          />
        </div>

        <app-ria-card [flush]="true" testId="proposals-card">
          @if (pageItems().length) {
            <table class="ria-rt dense">
              <thead>
                <tr>
                  <th>Proposal</th>
                  <th>Account</th>
                  <th>Mode</th>
                  <th>Status</th>
                  <th class="num">Orders</th>
                  <th class="num">Notional</th>
                  <th class="num">Est. cost</th>
                  <th>Created</th>
                  <th></th>
                </tr>
              </thead>
              <tbody>
                @for (p of pageItems(); track p.id) {
                  <tr
                    [class.flag]="p.status === 'PendingApproval'"
                    [attr.data-testid]="'proposal-row-' + p.id"
                  >
                    <td>
                      <a class="ria-dark" [routerLink]="['/orbit/proposals', p.id]">#{{ p.id }}</a>
                      <div class="small ria-muted">{{ kindLabel(p.kind) }}</div>
                    </td>
                    <td>
                      <app-ria-entity [name]="p.accountName" size="sm"
                        >{{ p.firmName }} · {{ p.modelName ?? 'no model' }}</app-ria-entity
                      >
                    </td>
                    <td><app-ria-status of="mode" [value]="p.mode" /></td>
                    <td>
                      <app-ria-status of="proposal" [value]="p.status" />
                    </td>
                    <td class="num">{{ p.orderCount }}</td>
                    <td class="num">{{ usd(p.notionalUsd) }}</td>
                    <td class="num">{{ num(p.estimatedCostBps, 1) }} bps</td>
                    <td class="ria-muted ria-cell-tight">
                      {{ dateTime(p.createdAt) }}
                    </td>
                    <td class="act">
                      <a [routerLink]="['/orbit/proposals', p.id]"
                        >{{ p.status === 'PendingApproval' ? 'Review' : 'Open' }}
                        <span nz-icon nzType="right"></span
                      ></a>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
            <div class="ria-pager">
              <span class="ria-muted small">{{ rangeText() }}</span>
              <nz-pagination
                nzSize="small"
                nzShowSizeChanger
                [nzPageIndex]="page()"
                [nzPageSize]="pageSize()"
                [nzTotal]="filtered().length"
                [nzPageSizeOptions]="[12, 25, 50]"
                (nzPageIndexChange)="page.set($event)"
                (nzPageSizeChange)="pageSize.set($event); page.set(1)"
              />
            </div>
          } @else {
            <app-ria-empty>No proposals for this filter.</app-ria-empty>
          }
        </app-ria-card>
      }
    </div>
  `,
  styles: [
    `
      .f-account {
        min-width: 200px;
      }
      .f-mode {
        min-width: 130px;
      }
      .f-search {
        width: 300px;
        margin-left: auto;
      }
    `,
  ],
})
export class ProposalsListComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly words: typeof words = words;
  public readonly kindLabel: typeof kindLabel = kindLabel;
  public readonly usd: typeof usd = usd;
  public readonly usdCompact: typeof usdCompact = usdCompact;
  public readonly num: typeof num = num;
  public readonly dateTime: typeof dateTime = dateTime;
  public readonly segments: Segment[] = [
    { key: 'all', label: 'All' },
    { key: 'pending', label: 'Pending' },
    { key: 'executing', label: 'Executing' },
    { key: 'completed', label: 'Completed' },
    { key: 'rejected', label: 'Rejected' },
    { key: 'cancelled', label: 'Cancelled' },
  ];

  public readonly items = signal<ProposalSummary[]>([]);
  public readonly accounts = signal<AccountSummary[]>([]);
  public readonly loading = signal<boolean>(true);
  public readonly bucket = signal<Bucket>('all');
  public readonly accountId = signal<number | null>(null);
  public readonly mode = signal<ExecutionMode | null>(null);
  public readonly query = signal<string>('');
  public readonly page = signal<number>(1);
  public readonly pageSize = signal<number>(12);

  public readonly sorted = computed<ProposalSummary[]>(() =>
    [...this.items()].sort((a, b) => b.id - a.id),
  );
  public readonly pending = computed<ProposalSummary[]>(() =>
    this.items().filter((p) => p.status === 'PendingApproval'),
  );
  public readonly pendingNotional = computed<number>(() =>
    this.pending().reduce((sum: number, p: ProposalSummary) => sum + p.notionalUsd, 0),
  );
  public readonly completedWeek = computed<ProposalSummary[]>(() => {
    const since: number = Date.now() - WEEK_MS;
    return this.items().filter(
      (p) =>
        BUCKETS.completed.includes(p.status) &&
        Date.parse(utc(p.createdAt) ?? p.createdAt) >= since,
    );
  });
  public readonly filtered = computed<ProposalSummary[]>(() => {
    const bucket: Bucket = this.bucket();
    const accountId: number | null = this.accountId();
    const mode: ExecutionMode | null = this.mode();
    const q: string = this.query().trim().toLowerCase();
    return this.sorted().filter(
      (p) =>
        (bucket === 'all' || BUCKETS[bucket].includes(p.status)) &&
        (accountId === null || p.accountId === accountId) &&
        (mode === null || p.mode === mode) &&
        (q === '' ||
          `#${p.id}`.includes(q) ||
          p.accountName.toLowerCase().includes(q) ||
          p.firmName.toLowerCase().includes(q) ||
          (p.modelName ?? '').toLowerCase().includes(q)),
    );
  });
  public readonly pageItems = computed<ProposalSummary[]>(() => {
    const start: number = (this.page() - 1) * this.pageSize();
    return this.filtered().slice(start, start + this.pageSize());
  });

  private readonly _api: RiaApiService = inject(RiaApiService);

  ngOnInit(): void {
    this.load();
  }

  public bucketCount(bucket: Bucket): number {
    return bucket === 'all'
      ? this.items().length
      : this.items().filter((p) => BUCKETS[bucket].includes(p.status)).length;
  }

  public completedHint(): string {
    const modes: Set<string> = new Set(this.completedWeek().map((p) => p.mode));
    if (modes.size === 0) {
      return 'none completed in the last 7 days';
    }
    return modes.size === 1 ? `all in ${[...modes][0]} mode` : `${[...modes].join(', ')} modes`;
  }

  public rangeText(): string {
    const total: number = this.filtered().length;
    const start: number = (this.page() - 1) * this.pageSize() + 1;
    const end: number = Math.min(total, start + this.pageSize() - 1);
    return `Showing ${start}–${end} of ${total} proposals`;
  }

  public setBucket(bucket: Bucket): void {
    this.bucket.set(bucket);
    this.page.set(1);
  }

  public load(): void {
    this.loading.set(true);
    forkJoin({
      items: this._api.proposals(),
      accounts: this._api.accounts().pipe(catchError(() => of<AccountSummary[]>([]))),
    }).subscribe({
      next: (result) => {
        this.items.set(result.items);
        this.accounts.set(result.accounts);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        this.session.fail(err, 'Could not load the proposals.');
      },
    });
  }
}
