// Copied from Katalepsis Rest/ClientApp/src/app/ria/accounts/account-detail.component.ts at commit 9847e4f.
import { DecimalPipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { Coin } from '../../shared/coin';
import { RiaDirectIndexComponent } from './direct-index.component';
import { RiaTaxComponent } from './tax.component';
import { NzEmptyModule } from 'ng-zorro-antd/empty';
import { NzDropDownModule } from 'ng-zorro-antd/dropdown';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzMenuModule } from 'ng-zorro-antd/menu';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountDetail,
  AccountSubscription,
  AuditEvent,
  AvailableWallet,
  DriftStatus,
  ExecutionMode,
  FirmDetail,
  Holding,
  ModeResult,
  ModelDetail,
  ModelSummary,
  NavPoint,
  PendingLiveSwitch,
  ProposalGenerationResult,
  ProposalKind,
  ProposalSummary,
  WalletRole,
} from '../models/ria.models';
import { activityTimeline } from '../shared/ria-activity';
import {
  ACCOUNT_TYPE_LABELS,
  MODEL_KIND_LABELS,
  dateTime,
  lineDriftStatus,
  num,
  pct,
  pp,
  tokenColor,
  usd,
  usdCompact,
  words,
  userLabel,
  kindLabel,
} from '../shared/ria-format';
import { RiaChartComponent, RiaChartSeries } from '../../shared/ria-chart.component';
import {
  RiaAvatarComponent,
  RiaBannerComponent,
  RiaCardComponent,
  RiaDriftComponent,
  RiaEmptyComponent,
  RiaKpiComponent,
  RiaKvComponent,
  RiaPageHeadComponent,
  RiaPillComponent,
  RiaStatusComponent,
  RiaTimelineComponent,
  RiaWeightBarComponent,
  RiaWeightTrackComponent,
  TimelineItem,
  WeightSlice,
} from '../shared/ria-kit.components';
import { RiaPromptService } from '../shared/ria-prompt.service';
import { RiaSessionService } from '../shared/ria-session.service';

interface HoldingRow {
  holding: Holding;
  driftPp: number | null;
  status: DriftStatus;
}

type NavRange = '1M' | '3M' | '1Y' | 'All';

const RANGE_DAYS: Record<NavRange, number> = {
  '1M': 31,
  '3M': 92,
  '1Y': 366,
  All: 0,
};
const DAY_MS: number = 24 * 60 * 60 * 1000;

interface ModeTile {
  mode: ExecutionMode;
  title: string;
  desc: string;
}

const MODE_TILES: ModeTile[] = [
  { mode: 'Paper', title: 'Paper', desc: 'Simulated fills, no venue calls.' },
  {
    mode: 'Testnet',
    title: 'Testnet',
    desc: 'Real API calls on test venues, no real money.',
  },
  {
    mode: 'Live',
    title: 'Live',
    desc: 'Real money. Needs an Admin approval and non-test wallets.',
  },
];

/** One SMA: KPIs, holdings against target, NAV history, proposals; mode, subscription, wallets, limits and activity on the rail. */
@Component({
  selector: 'app-ria-account-detail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    Coin,
    RiaDirectIndexComponent,
    RiaTaxComponent,
    DecimalPipe,
    FormsModule,
    RouterModule,
    NzButtonModule,
    NzEmptyModule,
    NzDropDownModule,
    NzIconModule,
    NzMenuModule,
    NzSelectModule,
    NzSkeletonModule,
    RiaAvatarComponent,
    RiaBannerComponent,
    RiaCardComponent,
    RiaChartComponent,
    RiaDriftComponent,
    RiaEmptyComponent,
    RiaKpiComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
    RiaTimelineComponent,
    RiaWeightBarComponent,
    RiaWeightTrackComponent,
  ],
  template: `
    <div data-testid="account-detail">
      @if (loading()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 10 }" />
      } @else if (notFound()) {
        <nz-empty nzNotFoundContent="This account does not exist." />
      } @else if (account(); as acc) {
        <app-ria-page-head [title]="acc.name" testId="account-name">
          <ng-container eyebrow>
            <a [routerLink]="['/orbit']">Accounts</a>
            <span class="sep">/</span>
            <a [routerLink]="['/orbit/firms', acc.firmId]">{{ acc.firmName }}</a>
          </ng-container>
          <ng-container pills>
            <app-ria-status of="mode" [value]="acc.mode" testId="account-mode" />
            <app-ria-status of="stage" [value]="acc.stage" />
            @if (acc.isDemo) {
              <app-ria-pill kind="demo" testId="demo-tag">Demo</app-ria-pill>
            }
            @if (acc.isHalted) {
              <app-ria-pill kind="bad" [dot]="true" testId="account-halted">Halted</app-ria-pill>
            }
          </ng-container>
          <ng-container meta>
            <span
              >{{ accountTypes[acc.accountType] }}
              @if (acc.custodian) {
                · {{ acc.custodian }}
              }
            </span>
            @if (acc.subscription; as sub) {
              <span
                >Following
                <b class="ria-dark">{{ acc.modelName }}</b>
                @if (sub.version) {
                  v{{ sub.version }}
                }
                @if (sub.startedAt) {
                  since {{ dateTime(sub.startedAt) }}
                }
              </span>
            } @else {
              <span>No model yet</span>
            }
            <span>{{
              acc.lastRebalanceAt
                ? 'Last rebalance ' + dateTime(acc.lastRebalanceAt)
                : 'Never rebalanced'
            }}</span>
          </ng-container>
          <ng-container actions>
            <button nz-button data-testid="client-statement" (click)="openStatement()">
              Client statement
            </button>
            @if (session.canWrite()) {
              <nz-select [(ngModel)]="proposalKind" class="kind-select" data-testid="proposal-kind">
                <nz-option nzValue="Rebalance" nzLabel="Rebalance" />
                <nz-option nzValue="InitialInvestment" nzLabel="Initial investment" />
                <nz-option nzValue="Liquidation" nzLabel="Liquidation" />
              </nz-select>
              <button
                nz-button
                nzType="primary"
                data-testid="generate-proposal"
                [nzLoading]="busy() === 'proposal'"
                [disabled]="busy() !== null || acc.isHalted || !acc.modelId"
                (click)="generate()"
              >
                <span nz-icon nzType="thunderbolt"></span>Generate proposal
              </button>
              <button
                nz-button
                nz-dropdown
                [nzDropdownMenu]="accountMenu"
                nzTrigger="click"
                nzPlacement="bottomRight"
                data-testid="account-more"
              >
                More <span nz-icon nzType="down"></span>
              </button>
              <nz-dropdown-menu #accountMenu="nzDropdownMenu">
                <ul nz-menu>
                  @if (acc.isHalted) {
                    <li
                      nz-menu-item
                      data-testid="resume-account"
                      [nzDisabled]="busy() !== null"
                      (click)="haltOrResume('resume')"
                    >
                      Resume trading
                    </li>
                  } @else {
                    <li
                      nz-menu-item
                      nzDanger
                      data-testid="halt-account"
                      [nzDisabled]="busy() !== null"
                      (click)="haltOrResume('halt')"
                    >
                      Halt trading
                    </li>
                  }
                  @if (session.isAdmin()) {
                    <li
                      nz-menu-item
                      nzDanger
                      data-testid="delete-account"
                      [nzDisabled]="busy() !== null"
                      (click)="remove()"
                    >
                      Delete account
                    </li>
                  }
                </ul>
              </nz-dropdown-menu>
            }
          </ng-container>
        </app-ria-page-head>

        @if (acc.isHalted) {
          <app-ria-banner
            kind="bad"
            title="Trading is halted for this account"
            [desc]="acc.haltReason ?? 'No reason recorded.'"
            testId="halted-banner"
          />
        }
        @if (!acc.modelId) {
          <app-ria-banner
            kind="info"
            title="This account follows no model yet"
            desc="Subscribe it to a model to get targets, drift and proposals."
            testId="no-model-banner"
          />
        }
        @if (acc.mode === 'Paper' && hasWallets()) {
          <app-ria-banner
            kind="info"
            title="Funds come from the linked wallets"
            desc="With a wallet linked the account is valued on the venue, so paper trading is off: switch to Testnet or Live to trade, or unlink the wallets for paper trading."
            testId="paper-wallets-notice"
          />
        }
        @if (acc.pendingLiveSwitch; as pending) {
          <app-ria-banner
            kind="info"
            title="Switch to Live pending"
            [desc]="liveSwitchText(pending)"
            testId="pending-live"
          >
            <ng-container extra>
              @if (session.isAdmin()) {
                <button
                  nz-button
                  nzSize="small"
                  data-testid="approve-live"
                  [nzLoading]="busy() === 'approve-live'"
                  [disabled]="busy() !== null"
                  (click)="approveLive()"
                >
                  Approve Live switch
                </button>
              }
            </ng-container>
          </app-ria-banner>
        }
        @if (generation(); as gen) {
          <app-ria-banner
            kind="bad"
            title="No proposal was created"
            [desc]="gen.error ?? 'The pre-trade checks failed.'"
            testId="generation-failed"
          >
            @for (check of failedChecks(gen); track check.code) {
              <div>{{ check.title }}: {{ check.detail }}</div>
            }
            <a extra class="small" (click)="generation.set(null)">Dismiss</a>
          </app-ria-banner>
        }

        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-nav"
            label="NAV"
            [value]="usdCompact(acc.navUsd)"
            [hint]="navHint()"
            [spark]="navSpark()"
          />
          <app-ria-kpi
            testId="kpi-drift"
            label="Max drift"
            [value]="acc.modelId ? pp(acc.maxDriftPp) : '—'"
            [unit]="bandPp() === null ? '' : 'of ±' + num(bandPp()!, 1)"
            [tone]="driftTone()"
            [accent]="true"
            [hint]="driftLabel()"
          />
          <app-ria-kpi
            testId="kpi-cash"
            label="Cash"
            [value]="cashWeight() === null ? '—' : pct(cashWeight()!, 1)"
            [hint]="cashHint()"
          />
          <app-ria-kpi
            testId="kpi-rebalance"
            label="Rebalance"
            [value]="rebalanceWord()"
            [hint]="rebalanceHint()"
          />
          <app-ria-kpi
            testId="kpi-pending"
            label="Pending"
            [value]="pendingProposals().length"
            [tone]="pendingProposals().length ? 'warn' : ''"
            hint="proposals awaiting approval"
          />
          <app-ria-kpi
            testId="kpi-caps"
            label="Caps"
            [value]="usdCompact(acc.maxOrderUsd)"
            unit="per order"
            [hint]="usdCompact(acc.maxDailyNotionalUsd) + ' per day'"
          />
        </div>

        <div class="ria-main">
          <div>
            <app-ria-card
              title="Holdings vs target"
              [sub]="holdingsSub()"
              [flush]="true"
              testId="holdings-card"
            >
              @if (session.canWrite() && !acc.isDemo) {
                <button
                  nz-button
                  nzType="link"
                  nzSize="small"
                  extra
                  data-testid="refresh-funds"
                  [nzLoading]="busy() === 'revalue'"
                  [disabled]="busy() !== null"
                  (click)="refreshFunds()"
                >
                  Refresh funds
                </button>
              }
              @if (holdingRows().length) {
                <table class="ria-rt dense">
                  <thead>
                    <tr>
                      <th>Asset</th>
                      <th>Instrument</th>
                      <th class="num">Quantity</th>
                      <th class="num">Price</th>
                      <th class="num">Value</th>
                      <th style="width: 230px">Weight · target</th>
                      <th>Drift</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (row of holdingRows(); track row.holding.symbol + row.holding.instrument) {
                      <tr [attr.data-testid]="'holding-' + row.holding.symbol">
                        <td>
                          <span class="ria-tok"
                            ><app-coin [symbol]="row.holding.asset" />{{ row.holding.asset }}</span
                          >
                          @if (row.holding.symbol !== row.holding.asset) {
                            <div class="small ria-muted">
                              {{ row.holding.symbol }}
                            </div>
                          }
                        </td>
                        <td class="ria-muted">{{ row.holding.instrument }}</td>
                        <td class="num mono">
                          {{ row.holding.quantity | number: '1.0-8' }}
                        </td>
                        <td class="num">
                          {{ usd(row.holding.priceUsd, row.holding.priceUsd < 10 ? 4 : 2) }}
                        </td>
                        <td class="num">{{ usd(row.holding.valueUsd) }}</td>
                        <td>
                          <div class="ria-wcell">
                            <app-ria-weight-track
                              [asset]="row.holding.asset"
                              [actual]="row.holding.weight"
                              [target]="row.holding.targetWeight"
                            />
                            <span class="pct dark">{{ pct(row.holding.weight, 1) }}</span>
                            <span class="pct ria-muted">{{
                              row.holding.targetWeight === null
                                ? '—'
                                : pct(row.holding.targetWeight, 1)
                            }}</span>
                          </div>
                        </td>
                        <td>
                          <app-ria-drift
                            [pp]="row.driftPp"
                            [band]="bandPp() ?? 2"
                            [status]="row.status"
                          />
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty>No holdings snapshot yet.</app-ria-empty>
              }
            </app-ria-card>

            <app-ria-direct-index
              [accountId]="acc.id"
              [driftStatus]="acc.driftStatus"
              [proposing]="busy() === 'proposal'"
              (changed)="reload()"
              (propose)="generate()"
            />

            <app-ria-tax [accountId]="acc.id" [openProposals]="pendingProposals().length" />

            <app-ria-card title="NAV history" testId="nav-card">
              <span class="ria-segs" extra>
                @for (range of ranges; track range) {
                  <button
                    type="button"
                    [class.on]="navRange() === range"
                    [attr.data-testid]="'nav-range-' + range"
                    (click)="navRange.set(range)"
                  >
                    {{ range }}
                  </button>
                }
              </span>
              @if (navPoints().length > 1) {
                <app-ria-chart
                  [labels]="navLabels()"
                  [series]="navSeries()"
                  yFormat="usd"
                  [height]="220"
                  ariaLabel="NAV history of the account"
                  testId="nav-chart"
                />
              } @else {
                <app-ria-empty icon="line-chart">Not enough history yet.</app-ria-empty>
              }
            </app-ria-card>

            <app-ria-card title="Proposals" [flush]="true" testId="account-proposals">
              <a class="small" extra [routerLink]="['/orbit/proposals']"
                >All proposals <span nz-icon nzType="right"></span
              ></a>
              @if (proposals().length) {
                <table class="ria-rt">
                  <thead>
                    <tr>
                      <th>Proposal</th>
                      <th>Kind</th>
                      <th>Status</th>
                      <th class="num">Orders</th>
                      <th class="num">Notional</th>
                      <th>Created</th>
                      <th></th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (p of proposals(); track p.id) {
                      <tr>
                        <td class="ria-dark">#{{ p.id }}</td>
                        <td>{{ kindLabel(p.kind) }}</td>
                        <td>
                          <app-ria-status of="proposal" [value]="p.status" />
                        </td>
                        <td class="num">{{ p.orderCount }}</td>
                        <td class="num">{{ usd(p.notionalUsd) }}</td>
                        <td class="ria-muted">{{ dateTime(p.createdAt) }}</td>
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
                <app-ria-empty>No proposals for this account yet.</app-ria-empty>
              }
            </app-ria-card>
          </div>

          <div>
            <!-- Paper trading only in this version: no Testnet / Live choices and no mode switch. -->
            <app-ria-card title="Mode" testId="mode-card">
              <div class="ria-row" data-testid="mode-select">
                <app-ria-status of="mode" [value]="acc.mode" />
                <span class="ria-muted small">Simulated fills, paper trading only.</span>
              </div>
            </app-ria-card>

            <app-ria-card title="Subscription" testId="subscription-card">
              @if (acc.subscription; as sub) {
                <div class="ria-ent">
                  <app-ria-avatar [name]="acc.modelName ?? ''" size="lg" />
                  <div class="ria-ent-text">
                    <div class="en">
                      {{ acc.modelName }}
                      <span class="ria-muted small">{{ modelMeta() }}</span>
                    </div>
                    <div class="es">{{ weightsSummary() }}</div>
                  </div>
                </div>
                @if (modelWeights().length) {
                  <div class="ria-mt">
                    <app-ria-weight-bar [weights]="modelWeights()" [thin]="true" />
                  </div>
                }
                <div class="ria-row ria-mt">
                  @if (acc.modelId) {
                    <a nz-button nzSize="small" [routerLink]="['/orbit/models', acc.modelId]"
                      ><span nz-icon nzType="eye"></span>View model</a
                    >
                  }
                </div>
              } @else {
                <div class="ria-empty-line">Not subscribed to a model.</div>
              }
              @if (session.canWrite()) {
                <div class="ria-row ria-mt">
                  <nz-select
                    [(ngModel)]="subscribeModelId"
                    nzPlaceHolder="Choose a model"
                    class="grow"
                    data-testid="subscribe-select"
                  >
                    @for (m of eligibleModels(); track m.id) {
                      <nz-option [nzValue]="m.id" [nzLabel]="m.name" />
                    }
                  </nz-select>
                  <button
                    nz-button
                    data-testid="subscribe-submit"
                    [nzLoading]="busy() === 'subscribe'"
                    [disabled]="
                      busy() !== null ||
                      subscribeModelId() === null ||
                      (subscribeModelId() === acc.modelId && !newerVersionAvailable())
                    "
                    (click)="subscribe()"
                  >
                    {{
                      acc.modelId
                        ? subscribeModelId() === acc.modelId
                          ? 'Move to current version'
                          : 'Switch model'
                        : 'Subscribe'
                    }}
                  </button>
                </div>
                <div class="ria-hint">
                  Only models in the RIA policy that fit this account are offered.
                </div>
              }
            </app-ria-card>

            <app-ria-card title="Account limits" testId="limits-card">
              <div class="ria-kvl">
                <app-ria-kv k="Max order">{{ usd(acc.maxOrderUsd) }}</app-ria-kv>
                <app-ria-kv k="Max daily notional">{{ usd(acc.maxDailyNotionalUsd) }}</app-ria-kv>
                <app-ria-kv k="Cash asset">{{ acc.cashAsset }}</app-ria-kv>
                <app-ria-kv k="Excluded assets">
                  <span class="ria-chips">
                    @for (asset of acc.restrictions.excludedAssets; track asset) {
                      <span class="ria-chip bad">{{ asset }}</span>
                    } @empty {
                      <span class="ria-muted">—</span>
                    }
                  </span>
                </app-ria-kv>
                <app-ria-kv k="Max weight overrides">
                  <span class="ria-chips">
                    @for (entry of maxWeights(); track entry.asset) {
                      <span class="ria-chip"
                        >{{ entry.asset }} <b>{{ pct(entry.weight, 0) }}</b></span
                      >
                    } @empty {
                      <span class="ria-muted">—</span>
                    }
                  </span>
                </app-ria-kv>
                <app-ria-kv k="Derivatives">{{
                  acc.derivativesAllowed ? 'Allowed' : 'Not allowed'
                }}</app-ria-kv>
                <app-ria-kv k="Options">{{
                  acc.optionsAllowed ? 'Allowed' : 'Not allowed'
                }}</app-ria-kv>
              </div>
            </app-ria-card>

            <app-ria-card title="Activity" testId="account-activity">
              <app-ria-timeline [items]="activity()" />
            </app-ria-card>
          </div>
        </div>
      }
    </div>
  `,
  styles: [
    `
      .kind-select {
        min-width: 160px;
      }
      .grow {
        flex: 1;
        min-width: 160px;
      }
    `,
  ],
})
export class AccountDetailComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly usd: typeof usd = usd;
  public readonly usdCompact: typeof usdCompact = usdCompact;
  public readonly pct: typeof pct = pct;
  public readonly pp: typeof pp = pp;
  public readonly num: typeof num = num;
  public readonly words: typeof words = words;
  public readonly kindLabel: typeof kindLabel = kindLabel;
  public readonly dateTime: typeof dateTime = dateTime;
  public readonly tokenColor: typeof tokenColor = tokenColor;
  public readonly accountTypes: typeof ACCOUNT_TYPE_LABELS = ACCOUNT_TYPE_LABELS;
  public readonly modeTiles: ModeTile[] = MODE_TILES;
  public readonly ranges: NavRange[] = ['1M', '3M', '1Y', 'All'];

  public readonly account = signal<AccountDetail | null>(null);
  public readonly model = signal<ModelDetail | null>(null);
  public readonly firm = signal<FirmDetail | null>(null);
  public readonly models = signal<ModelSummary[]>([]);
  public readonly proposals = signal<ProposalSummary[]>([]);
  public readonly audit = signal<AuditEvent[]>([]);
  public readonly availableWallets = signal<AvailableWallet[]>([]);
  public readonly loading = signal<boolean>(true);
  public readonly notFound = signal<boolean>(false);
  public readonly busy = signal<string | null>(null);
  public readonly generation = signal<ProposalGenerationResult | null>(null);

  public readonly proposalKind = signal<ProposalKind>('Rebalance');
  public readonly targetMode = signal<ExecutionMode>('Paper');
  public readonly linkRole = signal<WalletRole>('Spot');
  public readonly linkWalletId = signal<number | null>(null);
  public readonly subscribeModelId = signal<number | null>(null);
  public readonly navRange = signal<NavRange>('All');

  /**
   * Tolerance band in percentage points of the version the account actually follows (the API's drift status uses it),
   * falling back to the model's current definition when the subscription carries none.
   */
  public readonly bandPp = computed<number | null>(() => {
    const band: number | undefined =
      this.account()?.subscription?.band ?? this.model()?.definition.rebalance?.band;
    return band === undefined ? null : band * 100;
  });

  /** True when the model has a newer approved version than the one this account follows. */
  public readonly newerVersionAvailable = computed<boolean>(() => {
    const sub: AccountSubscription | null | undefined = this.account()?.subscription;
    const current: number | null | undefined = this.model()?.currentVersion;
    return !!sub?.version && !!current && sub.version !== current && !!sub.modelId;
  });

  public readonly holdingRows = computed<HoldingRow[]>(() => {
    const holdings: Holding[] = this.account()?.holdings ?? [];
    const band: number | null = this.bandPp();
    return holdings.map((holding: Holding): HoldingRow => {
      if (holding.targetWeight === null) {
        return { holding, driftPp: null, status: 'NoModel' };
      }
      const driftPp: number = holding.driftPp ?? (holding.weight - holding.targetWeight) * 100;
      return {
        holding,
        driftPp,
        status: band === null ? 'NoModel' : lineDriftStatus(driftPp, band),
      };
    });
  });

  public readonly navPoints = computed<NavPoint[]>(() => {
    const history: NavPoint[] = this.account()?.history ?? [];
    const days: number = RANGE_DAYS[this.navRange()];
    if (days === 0 || history.length === 0) {
      return history;
    }
    const last: number = Date.parse(history[history.length - 1].asOf);
    return history.filter((p) => Date.parse(p.asOf) >= last - days * DAY_MS);
  });
  public readonly navLabels = computed<string[]>(() => this.navPoints().map((p) => p.asOf));
  public readonly navSeries = computed<RiaChartSeries[]>(() => [
    {
      label: 'NAV',
      color: '#1b7a3a',
      fill: true,
      data: this.navPoints().map((p) => p.navUsd),
    },
  ]);
  public readonly navSpark = computed<number[]>(() =>
    (this.account()?.history ?? []).slice(-40).map((p) => p.navUsd),
  );

  public readonly cashWeight = computed<number | null>(() => {
    const acc: AccountDetail | null = this.account();
    const cash: Holding | undefined = acc?.holdings.find((h) => h.asset === acc.cashAsset);
    return cash ? cash.weight : null;
  });
  public readonly pendingProposals = computed<ProposalSummary[]>(() =>
    this.proposals().filter((p) => p.status === 'PendingApproval'),
  );
  public readonly modelWeights = computed<WeightSlice[]>(() => {
    const weights: Record<string, number> = this.model()?.definition.weights ?? {};
    return Object.entries(weights)
      .filter(([, w]) => w > 0)
      .map(([asset, weight]) => ({ asset, weight }));
  });
  public readonly maxWeights = computed<{ asset: string; weight: number }[]>(() =>
    Object.entries(this.account()?.restrictions.maxWeights ?? {}).map(([asset, weight]) => ({
      asset,
      weight,
    })),
  );
  public readonly activity = computed<TimelineItem[]>(() =>
    activityTimeline(this.audit(), dateTime),
  );

  public readonly eligibleModels = computed<ModelSummary[]>(() => {
    const firm: FirmDetail | null = this.firm();
    const account: AccountDetail | null = this.account();
    if (!firm || !account) {
      return [];
    }
    return this.models().filter(
      (m) =>
        m.status === 'Approved' &&
        firm.policy.approvedModelCodes.includes(m.code) &&
        (!m.requiresDerivatives || account.derivativesAllowed) &&
        (!m.requiresOptions || account.optionsAllowed),
    );
  });

  private readonly _route: ActivatedRoute = inject(ActivatedRoute);
  private readonly _router: Router = inject(Router);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);
  private _id: number = 0;

  ngOnInit(): void {
    this._id = Number(this._route.snapshot.paramMap.get('id'));
    this.load();
  }

  public liveSwitchText(pending: PendingLiveSwitch): string {
    const by: string = pending.requestedByUserId
      ? ` Requested by ${userLabel(pending.requestedByUserId)}`
      : '';
    return `Waiting for an Admin approval.${by}${
      pending.requestedAt ? ' · ' + dateTime(pending.requestedAt) : ''
    }`;
  }

  public navHint(): string {
    const history: NavPoint[] = this.account()?.history ?? [];
    if (history.length < 2) {
      return usd(this.account()?.navUsd);
    }
    const last: NavPoint = history[history.length - 1];
    const cutoff: number = Date.parse(last.asOf) - 30 * DAY_MS;
    const base: NavPoint = history.find((p) => Date.parse(p.asOf) >= cutoff) ?? history[0];
    if (base.navUsd <= 0) {
      return usd(last.navUsd);
    }
    const delta: number = (last.navUsd / base.navUsd - 1) * 100;
    return `${delta >= 0 ? '+' : ''}${num(delta, 1)}% · 30 d`;
  }

  public driftTone(): '' | 'good' | 'warn' | 'bad' {
    switch (this.account()?.driftStatus) {
      case 'OutOfBand':
        return 'bad';
      case 'AtEdge':
        return 'warn';
      case 'InBand':
        return 'good';
      default:
        return '';
    }
  }

  public driftLabel(): string {
    switch (this.account()?.driftStatus) {
      case 'OutOfBand':
        return 'Out of band';
      case 'AtEdge':
        return 'At the band edge';
      case 'InBand':
        return 'In band';
      default:
        return 'No model';
    }
  }

  public cashHint(): string {
    const acc: AccountDetail | null = this.account();
    const cash: Holding | undefined = acc?.holdings.find((h) => h.asset === acc.cashAsset);
    const target: string =
      cash?.targetWeight === null || cash?.targetWeight === undefined
        ? 'no target'
        : `target ${pct(cash.targetWeight, 1)}`;
    return `${target} · ${acc?.cashAsset ?? ''}`;
  }

  public rebalanceWord(): string {
    const calendar: string | undefined = this.model()?.definition.rebalance?.calendar;
    return calendar ? words(calendar) : '—';
  }

  public rebalanceHint(): string {
    const model: ModelDetail | null = this.model();
    if (!model) {
      return this.account()?.modelId ? '' : 'no model';
    }
    const band: number | null = this.bandPp();
    const twap: number = model.definition.rebalance?.twapMinutes ?? 0;
    return `band ±${num(band ?? 0, 1)} pp${twap ? ` · TWAP ${twap} min` : ''}`;
  }

  /** The account has an active wallet link: its funds are read on the venue, not from the paper ledger. */
  public readonly hasWallets = computed<boolean>(() =>
    (this.account()?.wallets ?? []).some((w) => w.isActive),
  );

  public holdingsSub(): string {
    const band: number | null = this.bandPp();
    const asOf: string | undefined = this.account()?.history.at(-1)?.asOf;
    const parts: string[] = [this.hasWallets() ? 'from linked wallets' : 'paper ledger'];
    if (asOf) {
      parts.push(`valued ${dateTime(asOf)}`);
    }
    if (band !== null) {
      parts.push(`band ±${num(band, 1)} pp`);
    }
    return parts.join(' · ');
  }

  public modelMeta(): string {
    const model: ModelDetail | null = this.model();
    const version: number | undefined =
      this.account()?.subscription?.version ?? model?.currentVersion;
    const parts: string[] = [];
    if (version) {
      parts.push(`v${version}`);
    }
    if (model) {
      parts.push(MODEL_KIND_LABELS[model.kind]);
    }
    return parts.join(' · ');
  }

  public weightsSummary(): string {
    const weights: WeightSlice[] = this.modelWeights();
    const band: number | null = this.bandPp();
    const list: string =
      weights.length > 0
        ? weights.map((w) => `${w.asset} ${Math.round(w.weight * 100)}`).join(' · ')
        : 'rule-based targets';
    return band === null ? list : `${list} · band ±${num(band, 1)} pp`;
  }

  public failedChecks(
    result: ProposalGenerationResult,
  ): { code: string; title: string; detail: string }[] {
    return result.checks.filter((c) => !c.passed);
  }

  public walletLabel(wallet: AvailableWallet): string {
    const flags: string[] = [wallet.marketName];
    if (wallet.isTestnet) {
      flags.push('testnet');
    }
    if (wallet.inUseBy) {
      flags.push(`in use by ${wallet.inUseBy}`);
    } else if (wallet.linkedToAccountId !== null) {
      flags.push(`linked to account #${wallet.linkedToAccountId}`);
    }
    return `${wallet.name} (${flags.join(', ')})`;
  }

  public load(): void {
    this._api.account(this._id).subscribe({
      next: (account: AccountDetail) => {
        this.account.set(account);
        this.targetMode.set(account.mode);
        this.subscribeModelId.set(account.modelId);
        this.loading.set(false);
        this.loadRelated(account);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        if (this.session.isNotFound(err)) {
          this.notFound.set(true);
          return;
        }
        this.session.fail(err, 'Could not load the account.');
      },
    });
  }

  public selectLinkRole(role: WalletRole): void {
    this.linkRole.set(role);
    this.linkWalletId.set(null);
    this.loadWallets();
  }

  /** POST accounts/{id}/valuation: a snapshot now instead of at the next hourly run. */
  public refreshFunds(): void {
    if (this.busy() !== null) {
      return;
    }
    this.busy.set('revalue');
    this._api.revalue(this._id).subscribe({
      next: (account: AccountDetail) => {
        this.busy.set(null);
        this.account.set(account);
        this.targetMode.set(account.mode);
        this.session.success(`Funds refreshed: ${usd(account.navUsd)}.`);
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not refresh the funds.');
      },
    });
  }

  public generate(): void {
    this.busy.set('proposal');
    this.generation.set(null);
    this._api.generateProposal(this._id, this.proposalKind()).subscribe({
      next: (result: ProposalGenerationResult) => {
        this.busy.set(null);
        if (result.success && result.proposalId !== null) {
          void this._router.navigate(['/orbit/proposals', result.proposalId]);
        } else {
          this.generation.set(result);
        }
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not generate a proposal.');
      },
    });
  }

  public async haltOrResume(action: 'halt' | 'resume'): Promise<void> {
    const reason: string | null = await this._prompt.ask(
      action === 'halt'
        ? {
            title: 'Halt this account',
            message:
              'Open orders of this account are cancelled and no new proposal can run until it is resumed.',
            label: 'Reason',
            okText: 'Halt account',
            danger: true,
            required: true,
          }
        : {
            title: 'Resume this account',
            label: 'Reason',
            okText: 'Resume account',
            required: true,
          },
    );
    if (reason === null) {
      return;
    }
    this.busy.set(action);
    (action === 'halt'
      ? this._api.haltAccount(this._id, reason)
      : this._api.resumeAccount(this._id, reason)
    ).subscribe({
      next: (account: AccountDetail) => {
        this.busy.set(null);
        this.account.set(account);
        this.loadAudit();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, `Could not ${action} the account.`);
      },
    });
  }

  public async changeMode(): Promise<void> {
    const target: ExecutionMode = this.targetMode();
    if (target === 'Live') {
      const ok: string | null = await this._prompt.ask({
        title: 'Switch to Live',
        message:
          'Live uses real money. The switch takes effect once an Admin approves the request.',
        okText: 'Request Live switch',
        confirmOnly: true,
        danger: true,
      });
      if (ok === null) {
        return;
      }
    }
    this.busy.set('mode');
    this._api.setMode(this._id, target).subscribe({
      next: (result: ModeResult) => {
        this.busy.set(null);
        this.session.success(
          result.pendingApproval
            ? 'Live switch requested. Waiting for an Admin approval.'
            : `Mode is now ${result.mode}.`,
        );
        this.reload();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not change the mode.');
      },
    });
  }

  /** Hard delete of the account and all its rows (Admin). The API refuses while a proposal is in flight. */
  public async remove(): Promise<void> {
    const acc: AccountDetail | null = this.account();
    if (!acc) {
      return;
    }
    const ok: string | null = await this._prompt.ask({
      title: `Delete ${acc.name}`,
      message:
        'Deletes the account with its wallet links, proposals, orders and history. Positions on the venue are not touched. This cannot be undone.',
      okText: 'Delete account',
      confirmWord: 'DELETE',
      confirmOnly: true,
      danger: true,
    });
    if (ok === null) {
      return;
    }
    this.busy.set('delete');
    this._api.deleteAccount(acc.id).subscribe({
      next: () => {
        this.busy.set(null);
        this.session.success(`${acc.name} was deleted.`);
        void this._router.navigate(['/orbit/firms', acc.firmId]);
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not delete the account.');
      },
    });
  }

  public async approveLive(): Promise<void> {
    const comment: string | null = await this._prompt.ask({
      title: 'Approve the Live switch',
      message: 'Approving switches the account to real money on its next proposal.',
      label: 'Comment',
      okText: 'Approve',
    });
    if (comment === null) {
      return;
    }
    this.busy.set('approve-live');
    this._api.approveMode(this._id, comment).subscribe({
      next: (result: ModeResult) => {
        this.busy.set(null);
        this.session.success(
          result.pendingApproval ? 'Approval recorded.' : `Mode is now ${result.mode}.`,
        );
        this.reload();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not approve the Live switch.');
      },
    });
  }

  public subscribe(): void {
    const modelId: number | null = this.subscribeModelId();
    if (modelId === null) {
      return;
    }
    this.busy.set('subscribe');
    this._api.subscribe(this._id, modelId).subscribe({
      next: () => {
        this.busy.set(null);
        this.reload();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not subscribe the account.');
      },
    });
  }

  public link(): void {
    const walletId: number | null = this.linkWalletId();
    if (walletId === null) {
      return;
    }
    this.busy.set('link');
    this._api.linkWallet(this._id, walletId, this.linkRole()).subscribe({
      next: () => {
        this.busy.set(null);
        this.linkWalletId.set(null);
        this.reload();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not link the wallet.');
      },
    });
  }

  public async unlink(linkId: number, name: string): Promise<void> {
    const ok: string | null = await this._prompt.ask({
      title: 'Unlink wallet',
      message: `Unlink ${name} from this account? Orders can no longer be placed through it.`,
      okText: 'Unlink',
      confirmOnly: true,
      danger: true,
    });
    if (ok === null) {
      return;
    }
    this.busy.set('unlink');
    this._api.unlinkWallet(this._id, linkId).subscribe({
      next: () => {
        this.busy.set(null);
        this.reload();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not unlink the wallet.');
      },
    });
  }

  /** The client statement is a same-origin page; it opens in its own tab with the session cookie. */
  public openStatement(): void {
    window.open(`/api/orbit/accounts/${this._id}/statement`, '_blank', 'noopener');
  }

  public reload(): void {
    this._api.account(this._id).subscribe({
      next: (account: AccountDetail) => {
        this.account.set(account);
        this.targetMode.set(account.mode);
        this.loadRelated(account);
      },
      error: (err: unknown) => this.session.fail(err, 'Could not refresh the account.'),
    });
  }

  /** Model (band), RIA policy, model list, proposals, audit and wallets: nice to have, so failures only show a notification. */
  private loadRelated(account: AccountDetail): void {
    if (account.modelId) {
      this._api.model(account.modelId).subscribe({
        next: (model: ModelDetail) => this.model.set(model),
        error: () => this.model.set(null),
      });
    } else {
      this.model.set(null);
    }
    this._api.firm(account.firmId).subscribe({
      next: (firm: FirmDetail) => this.firm.set(firm),
      error: () => this.firm.set(null),
    });
    this._api.models().subscribe({
      next: (models: ModelSummary[]) => this.models.set(models),
      error: () => this.models.set([]),
    });
    this._api.proposals({ accountId: account.id }).subscribe({
      next: (proposals: ProposalSummary[]) => this.proposals.set(proposals),
      error: (err: unknown) =>
        this.session.fail(err, 'Could not load the proposals of the account.'),
    });
    this.loadAudit();
    // Paper only: the wallets card is hidden, so the available wallets are not asked for.
  }

  private loadAudit(): void {
    this._api.audit('Account', this._id).subscribe({
      next: (events: AuditEvent[]) => this.audit.set(events),
      error: () => this.audit.set([]),
    });
  }

  private loadWallets(): void {
    if (!this.session.canWrite()) {
      return;
    }
    this._api.availableWallets(this.linkRole()).subscribe({
      next: (wallets: AvailableWallet[]) => this.availableWallets.set(wallets),
      error: () => this.availableWallets.set([]),
    });
  }
}
