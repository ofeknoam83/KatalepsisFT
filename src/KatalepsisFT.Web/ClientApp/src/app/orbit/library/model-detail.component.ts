// Copied from Katalepsis Rest/ClientApp/src/app/ria/library/model-detail.component.ts at commit 9847e4f.
import { DecimalPipe } from '@angular/common';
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
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { forkJoin, interval, of } from 'rxjs';
import { catchError, map } from 'rxjs/operators';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { Coin } from '../../shared/coin';
import { NzEmptyModule } from 'ng-zorro-antd/empty';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzInputNumberModule } from 'ng-zorro-antd/input-number';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountSummary,
  AuditEvent,
  BacktestListItem,
  BacktestRequest,
  ModelDefinition,
  ModelDetail,
  ModelPreview,
  ModelRequirements,
  ModelSummary,
  ModelVersion,
  PerpSleeve,
  RebalancePolicy,
} from '../models/ria.models';
import { activityTimeline } from '../shared/ria-activity';
import { DefinitionSection, describeDefinition } from '../shared/ria-definition';
import {
  MODEL_KIND_LABELS,
  dateTime,
  isoDay,
  num,
  pct,
  tokenColor as tokenColorFn,
  usd,
  usdCompact,
  words,
} from '../shared/ria-format';
import {
  RiaAvatarComponent,
  RiaCardComponent,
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

interface Chip {
  label: string;
  value: string;
}

interface PerpSignal {
  asset: string;
  weight: number;
  signal: string;
  on: boolean;
}

const PREVIEW_NAV: number = 1_000_000;

/**
 * One model: definition as sleeves (chips and weight bars), target preview with signals, backtests and the run form,
 * versions with approvals, requirements, accounts following and the audit trail.
 */
@Component({
  selector: 'app-ria-model-detail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    Coin,
    DecimalPipe,
    FormsModule,
    RouterModule,
    NzButtonModule,
    NzEmptyModule,
    NzIconModule,
    NzInputModule,
    NzInputNumberModule,
    NzSelectModule,
    NzSkeletonModule,
    RiaAvatarComponent,
    RiaCardComponent,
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
    <div data-testid="model-detail">
      @if (loading()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 10 }" />
      } @else if (notFound()) {
        <nz-empty nzNotFoundContent="This model does not exist." />
      } @else if (model(); as m) {
        <app-ria-page-head [title]="m.name" testId="model-name">
          <ng-container eyebrow>
            <a [routerLink]="['/orbit/models']">Models</a>
            <span class="sep">/</span>
            {{ kindLabels[m.kind] }}
          </ng-container>
          <ng-container pills>
            <app-ria-status of="kind" [value]="m.kind" />
            <app-ria-status of="version" [value]="m.status" />
            @if (m.currentVersion) {
              <app-ria-pill kind="outline">v{{ m.currentVersion }} · current</app-ria-pill>
            }
          </ng-container>
          <ng-container meta>
            <span class="mono">{{ m.code }}</span>
            <span>{{ m.description }}</span>
          </ng-container>
          <ng-container actions>
            @if (session.canWrite()) {
              <button nz-button nzType="primary" data-testid="jump-run" (click)="jumpToRun()">
                <span nz-icon nzType="bar-chart"></span>Run backtest
              </button>
            }
          </ng-container>
        </app-ria-page-head>

        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-following"
            label="Accounts following"
            [value]="m.accountsFollowing"
            [hint]="followingHint()"
          />
          <app-ria-kpi testId="kpi-needs" label="Needs" [value]="needs()" [hint]="needsHint()" />
          <app-ria-kpi
            testId="kpi-cagr"
            label="Latest backtest · CAGR*"
            [value]="m.latestBacktest ? pct(m.latestBacktest.cagr, 1) : '—'"
            [tone]="m.latestBacktest ? (m.latestBacktest.cagr >= 0 ? 'good' : 'bad') : ''"
            [hint]="
              m.latestBacktest ? 'Sharpe ' + num(m.latestBacktest.sharpe) : 'no completed run'
            "
            [spark]="m.sparkline"
          />
          <app-ria-kpi
            testId="kpi-dd"
            label="Max drawdown*"
            [value]="m.latestBacktest ? pct(m.latestBacktest.maxDrawdown, 1) : '—'"
            [tone]="m.latestBacktest ? 'bad' : ''"
            [hint]="m.latestBacktest ? 'Volatility ' + pct(m.latestBacktest.volatility, 1) : ''"
          />
          <app-ria-kpi
            testId="kpi-rebalance"
            label="Rebalance"
            [value]="words(m.definition.rebalance.calendar)"
            [hint]="rebalanceHint()"
          />
        </div>

        <div class="ria-main">
          <div>
            <app-ria-card title="Definition" testId="definition-card">
              <span class="ria-segs" extra>
                <button
                  type="button"
                  [class.on]="view() === 'summary'"
                  (click)="view.set('summary')"
                >
                  Summary
                </button>
                <button
                  type="button"
                  [class.on]="view() === 'json'"
                  data-testid="definition-json"
                  (click)="view.set('json')"
                >
                  JSON
                </button>
              </span>
              @if (view() === 'json') {
                <pre class="ria-json">{{ definitionJson() }}</pre>
              } @else {
                <div class="sleeves">
                  <div class="sleeve" data-testid="spot-sleeve">
                    <div class="ria-plabel">{{ spotTitle() }}</div>
                    @if (spotWeights().length) {
                      <app-ria-weight-bar [weights]="spotWeights()" [legend]="true" />
                    } @else {
                      <div class="ria-empty-line">
                        Weights come from the rule at each rebalance.
                      </div>
                    }
                    <div class="ria-chips ria-mt">
                      @for (c of ruleChips(); track c.label) {
                        <span class="ria-chip"
                          >{{ c.label }} <b>{{ c.value }}</b></span
                        >
                      }
                    </div>
                  </div>
                  @if (m.definition.perp; as perp) {
                    <div class="sleeve" data-testid="perp-sleeve">
                      <div class="ria-plabel">Perp sleeve · {{ words(perp.mode) }}</div>
                      @if (perpWeights().length) {
                        <app-ria-weight-bar [weights]="perpWeights()" [legend]="true" />
                        <div class="ria-hint">of NAV, when the signal is on</div>
                      }
                      <div class="ria-chips ria-mt">
                        @for (c of perpChips(); track c.label) {
                          <span class="ria-chip"
                            >{{ c.label }} <b>{{ c.value }}</b></span
                          >
                        }
                      </div>
                    </div>
                  }
                  @if (m.definition.options; as options) {
                    <div class="sleeve" data-testid="options-sleeve">
                      <div class="ria-plabel">Options sleeve · {{ words(options.strategy) }}</div>
                      <div class="ria-chips">
                        @for (c of optionChips(); track c.label) {
                          <span class="ria-chip"
                            >{{ c.label }} <b>{{ c.value }}</b></span
                          >
                        }
                      </div>
                    </div>
                  }
                  @if (m.definition.index; as index) {
                    <div class="sleeve" data-testid="index-sleeve">
                      <div class="ria-plabel">Index rules</div>
                      <div class="ria-chips">
                        @for (c of indexChips(); track c.label) {
                          <span class="ria-chip"
                            >{{ c.label }} <b>{{ c.value }}</b></span
                          >
                        }
                      </div>
                    </div>
                  }
                </div>
                <div class="ria-pdiv"></div>
                <div class="ria-kvl">
                  <app-ria-kv k="Rebalance calendar"
                    >{{ words(m.definition.rebalance.calendar) }} · tolerance band ±{{
                      num(m.definition.rebalance.band * 100, 1)
                    }}
                    pp</app-ria-kv
                  >
                  <app-ria-kv k="Minimum trade">{{
                    usd(m.definition.rebalance.minTradeUsd, 0)
                  }}</app-ria-kv>
                  <app-ria-kv k="Execution window"
                    >TWAP {{ m.definition.rebalance.twapMinutes }} min</app-ria-kv
                  >
                  <app-ria-kv k="Definition hash"
                    ><span class="mono">{{ hashShort() }}</span></app-ria-kv
                  >
                </div>
              }
            </app-ria-card>

            <app-ria-card
              title="Target preview"
              [sub]="preview() ? 'as of ' + dateTime(preview()!.asOf) : ''"
              testId="preview-card"
            >
              @if (preview(); as p) {
                <app-ria-pill extra [kind]="p.rebalanceDue ? 'warn' : 'ok'">{{
                  p.rebalanceDue ? 'Rebalance due' : 'No rebalance due'
                }}</app-ria-pill>
              }
              @if (previewLoading()) {
                <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 4 }" />
              } @else if (preview(); as p) {
                <div class="sleeves">
                  <div>
                    @for (row of spotRows(); track row.asset) {
                      <div class="trow">
                        <span class="ria-tok"
                          ><app-coin [symbol]="row.asset" />{{ row.asset }}</span
                        >
                        <app-ria-weight-track [asset]="row.asset" [actual]="row.weight" />
                        <span class="num pct ria-dark">{{ pct(row.weight, 1) }}</span>
                        <span class="num ria-muted small">{{
                          usdCompact(row.weight * previewNav)
                        }}</span>
                      </div>
                    } @empty {
                      <div class="ria-empty-line">No spot targets.</div>
                    }
                    <div class="ria-hint">
                      Spot targets for an illustrative
                      {{ usdCompact(previewNav) }} account.
                    </div>
                  </div>
                  <div>
                    @if (perpSignals().length) {
                      <table class="ria-rt dense small-table">
                        <thead>
                          <tr>
                            <th>Perp</th>
                            <th>Signal</th>
                            <th class="num">Target</th>
                          </tr>
                        </thead>
                        <tbody>
                          @for (s of perpSignals(); track s.asset) {
                            <tr>
                              <td class="ria-dark">{{ s.asset }}-PERP</td>
                              <td>
                                {{ s.signal }}
                                <app-ria-pill [kind]="s.on ? 'bad' : 'neutral'">{{
                                  s.on ? 'hedge on' : 'hedge off'
                                }}</app-ria-pill>
                              </td>
                              <td class="num" [class.side-sell]="s.weight < 0">
                                {{ pct(s.weight, 1) }}
                              </td>
                            </tr>
                          }
                        </tbody>
                      </table>
                    }
                    @if (p.optionLegs.length) {
                      <table class="ria-rt dense small-table">
                        <thead>
                          <tr>
                            <th>Option</th>
                            <th class="num">Strike</th>
                            <th>Expiry</th>
                            <th class="num">Qty</th>
                          </tr>
                        </thead>
                        <tbody>
                          @for (
                            leg of p.optionLegs;
                            track leg.instrumentName ?? leg.strike + leg.right + leg.expiry
                          ) {
                            <tr>
                              <td>
                                <span class="ria-dark">{{ leg.underlying }} {{ leg.right }}</span>
                                <div class="small ria-muted">
                                  {{ leg.purpose }}
                                </div>
                              </td>
                              <td class="num">{{ usd(leg.strike, 0) }}</td>
                              <td class="ria-cell-tight">
                                {{ leg.expiry.slice(0, 10) }}
                              </td>
                              <td class="num" [class.side-sell]="leg.quantity < 0">
                                {{ leg.quantity | number: '1.0-4' }}
                              </td>
                            </tr>
                          }
                        </tbody>
                      </table>
                    }
                    @if (explanationChips().length) {
                      <div
                        class="ria-chips"
                        [class.ria-mt]="perpSignals().length || p.optionLegs.length"
                      >
                        @for (c of explanationChips(); track c.label) {
                          <span class="ria-chip"
                            >{{ c.label }} <b>{{ c.value }}</b></span
                          >
                        }
                      </div>
                    }
                  </div>
                </div>
              } @else {
                <app-ria-empty icon="line-chart">{{
                  previewError() || 'No preview available.'
                }}</app-ria-empty>
              }
            </app-ria-card>

            <app-ria-card title="Backtests" [flush]="true" testId="backtests-card">
              @if (backtests().length) {
                <table class="ria-rt dense">
                  <thead>
                    <tr>
                      <th>Run</th>
                      <th>Version</th>
                      <th class="num">CAGR*</th>
                      <th class="num">Volatility*</th>
                      <th class="num">Sharpe*</th>
                      <th class="num">Max DD*</th>
                      <th>Status</th>
                      <th>Finished</th>
                      <th></th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (b of backtests(); track b.id) {
                      <tr [attr.data-testid]="'backtest-' + b.id">
                        <td class="ria-dark">#{{ b.id }}</td>
                        <td>{{ versionLabel(b.versionId) }}</td>
                        <td class="num" [class.pos]="b.metrics && b.metrics.cagr >= 0">
                          {{ b.metrics ? pct(b.metrics.cagr, 1) : '—' }}
                        </td>
                        <td class="num">
                          {{ b.metrics ? pct(b.metrics.volatility, 1) : '—' }}
                        </td>
                        <td class="num">
                          {{ b.metrics ? num(b.metrics.sharpe) : '—' }}
                        </td>
                        <td class="num neg">
                          {{ b.metrics ? pct(b.metrics.maxDrawdown, 1) : '—' }}
                        </td>
                        <td class="ria-cell-tight">
                          <app-ria-status of="backtest" [value]="b.status" />
                          @if (b.isApproximate) {
                            <app-ria-pill kind="warn">Approximate</app-ria-pill>
                          }
                        </td>
                        <td class="ria-muted ria-cell-tight">
                          {{ b.finishedAt ? dateTime(b.finishedAt) : '—' }}
                        </td>
                        <td class="act">
                          <a [routerLink]="['/orbit/backtests', b.id]"
                            >Report <span nz-icon nzType="right"></span
                          ></a>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty icon="bar-chart">No backtests yet.</app-ria-empty>
              }
              @if (session.canWrite()) {
                <div class="run-form" id="run-backtest" data-testid="run-backtest">
                  <div class="field">
                    <label for="bt-start">Start</label>
                    <input
                      id="bt-start"
                      nz-input
                      type="date"
                      [ngModel]="start()"
                      (ngModelChange)="start.set($event)"
                      data-testid="bt-start"
                    />
                  </div>
                  <div class="field">
                    <label for="bt-end">End</label>
                    <input
                      id="bt-end"
                      nz-input
                      type="date"
                      [ngModel]="end()"
                      (ngModelChange)="end.set($event)"
                      data-testid="bt-end"
                    />
                  </div>
                  <div class="field">
                    <label for="bt-nav">Initial NAV (USD)</label>
                    <nz-input-number
                      id="bt-nav"
                      [ngModel]="initialNav()"
                      (ngModelChange)="initialNav.set($event)"
                      [nzMin]="1000"
                      [nzStep]="10000"
                      data-testid="bt-nav"
                    />
                  </div>
                  <div class="field">
                    <label for="bt-version">Version</label>
                    <nz-select
                      id="bt-version"
                      [ngModel]="versionId()"
                      (ngModelChange)="versionId.set($event)"
                      data-testid="bt-version"
                    >
                      <nz-option [nzValue]="null" nzLabel="Current" />
                      @for (v of m.versions; track v.id) {
                        <nz-option
                          [nzValue]="v.id"
                          [nzLabel]="'v' + v.version + ' · ' + words(v.status)"
                        />
                      }
                    </nz-select>
                  </div>
                  <div class="field">
                    <button
                      nz-button
                      nzType="primary"
                      data-testid="bt-run"
                      [nzLoading]="busy() === 'backtest'"
                      [disabled]="busy() !== null || !!runError()"
                      (click)="runBacktest()"
                    >
                      <span nz-icon nzType="play-circle"></span>Run backtest
                    </button>
                  </div>
                  <span class="ria-hint foot"
                    >* Hypothetical, net of modelled costs. Not a record of actual trading.</span
                  >
                </div>
                @if (runError()) {
                  <div class="run-error small neg">{{ runError() }}</div>
                }
              }
            </app-ria-card>
          </div>

          <div>
            <app-ria-card title="Versions" testId="versions-card">
              <div class="ria-side-list">
                @for (v of m.versions; track v.id) {
                  <div class="li" [attr.data-testid]="'version-' + v.version">
                    <app-ria-avatar [name]="'v' + v.version" size="sm" [round]="true" />
                    <div>
                      <div class="lt">
                        v{{ v.version }}
                        @if (v.version === m.currentVersion) {
                          <span class="ria-muted small">· current</span>
                        }
                      </div>
                      <div class="ls">
                        {{ v.changeNote || 'No change note' }} ·
                        {{ dateTime(v.createdAt) }}
                      </div>
                      @if (v.status === 'PendingApproval') {
                        <div class="ls">Waiting for an Admin approval</div>
                      }
                      @if (v.approvals.length) {
                        <div class="ls">
                          @for (a of v.approvals; track a.id; let first = $first) {
                            @if (!first) {
                              ·
                            }
                            <span [class.neg]="a.decision === 'Rejected'"
                              >{{ a.decision === 'Approved' ? '✓' : '✗' }} {{ a.userName }}</span
                            >
                          }
                        </div>
                      }
                      @if (session.isAdmin()) {
                        <div class="ria-row version-actions">
                          @if (v.status === 'Draft') {
                            <button
                              nz-button
                              nzSize="small"
                              [attr.data-testid]="'submit-' + v.version"
                              [disabled]="busy() !== null"
                              (click)="act(v, 'submit')"
                            >
                              Submit
                            </button>
                          }
                          @if (v.status === 'PendingApproval') {
                            <button
                              nz-button
                              nzSize="small"
                              nzType="primary"
                              [attr.data-testid]="'approve-' + v.version"
                              [disabled]="busy() !== null || decided(v)"
                              (click)="act(v, 'approve')"
                            >
                              Approve
                            </button>
                            <button
                              nz-button
                              nzSize="small"
                              nzDanger
                              [attr.data-testid]="'reject-' + v.version"
                              [disabled]="busy() !== null || decided(v)"
                              (click)="act(v, 'reject')"
                            >
                              Reject
                            </button>
                          }
                        </div>
                      }
                    </div>
                    <span class="lx"><app-ria-status of="version" [value]="v.status" /></span>
                  </div>
                }
              </div>
              <div class="ria-hint ria-mt">
                A new version starts as Draft, then needs one Admin approval. The previous version
                is retired when the new one is approved; subscribed accounts keep the version they
                follow until they are moved on their account page.
              </div>
            </app-ria-card>

            <app-ria-card title="Requirements" testId="requirements-card">
              <div class="ria-kvl">
                <app-ria-kv k="Market data">{{ marketDataText() }}</app-ria-kv>
                <app-ria-kv k="Assets">{{
                  m.requirements.spotAssets.join(', ') || 'from the rule'
                }}</app-ria-kv>
                <app-ria-kv k="Firm policy">{{ policyText() }}</app-ria-kv>
              </div>
            </app-ria-card>

            <app-ria-card title="Accounts following" testId="following-card">
              <div class="ria-side-list">
                @for (a of m.accounts; track a.id) {
                  <div class="li">
                    <app-ria-avatar [name]="a.name" size="sm" [round]="true" />
                    <div>
                      <div class="lt">
                        <a class="ria-dark" [routerLink]="['/orbit/accounts', a.id]">{{
                          a.name
                        }}</a>
                      </div>
                      <div class="ls">{{ a.firmName }} · {{ usdCompact(a.navUsd) }}</div>
                    </div>
                    <span class="lx"><app-ria-status of="drift" [value]="a.driftStatus" /></span>
                  </div>
                } @empty {
                  <div class="ria-empty-line">No account follows this model.</div>
                }
              </div>
            </app-ria-card>

            <app-ria-card title="Audit" testId="model-audit">
              <app-ria-timeline [items]="activity()" />
            </app-ria-card>
          </div>
        </div>
      }
    </div>
  `,
  styles: [
    `
      .sleeves {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(280px, 1fr));
        gap: 20px 24px;
      }
      .trow {
        display: grid;
        grid-template-columns: 70px minmax(0, 1fr) 56px 64px;
        gap: 10px;
        align-items: center;
        padding: 7px 0;
        border-bottom: 1px solid var(--line);
        font-size: 13px;
      }
      .trow:last-of-type {
        border-bottom: none;
      }
      .small-table {
        font-size: 13px;
      }
      .ria-json {
        max-height: 420px;
        margin: 0;
        padding: 12px;
        overflow: auto;
        border-radius: 8px;
        background: #f7f9f8;
        font-size: 12px;
      }
      .run-form {
        display: flex;
        flex-wrap: wrap;
        align-items: flex-end;
        gap: 10px 14px;
        padding: 12px 14px;
        border-top: 1px solid var(--line);
      }
      .run-form .field label {
        display: block;
        margin-bottom: 4px;
        font-size: 11.5px;
        color: var(--muted);
      }
      .run-form nz-select {
        min-width: 160px;
      }
      .run-form .foot {
        margin: 0 0 8px auto;
      }
      .run-error {
        padding: 0 14px 12px;
      }
      .version-actions {
        margin-top: 6px;
      }
    `,
  ],
})
export class ModelDetailComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly kindLabels: typeof MODEL_KIND_LABELS = MODEL_KIND_LABELS;
  public readonly pct: typeof pct = pct;
  public readonly num: typeof num = num;
  public readonly usd: typeof usd = usd;
  public readonly usdCompact: typeof usdCompact = usdCompact;
  public readonly words: typeof words = words;
  public readonly dateTime: typeof dateTime = dateTime;
  public readonly tokenColor: typeof tokenColorFn = tokenColorFn;
  public readonly previewNav: number = PREVIEW_NAV;
  public readonly model = signal<ModelDetail | null>(null);
  public readonly baseDefinition = signal<ModelDefinition | null>(null);
  public readonly loading = signal<boolean>(true);
  public readonly notFound = signal<boolean>(false);
  public readonly busy = signal<string | null>(null);
  public readonly preview = signal<ModelPreview | null>(null);
  public readonly previewLoading = signal<boolean>(true);
  public readonly previewError = signal<string>('');
  public readonly backtests = signal<BacktestListItem[]>([]);
  public readonly audit = signal<AuditEvent[]>([]);
  public readonly view = signal<'summary' | 'json'>('summary');

  public readonly start = signal<string>(isoDay(new Date(Date.now() - 3 * 365 * 24 * 3600 * 1000)));
  public readonly end = signal<string>(isoDay(new Date(Date.now() - 24 * 3600 * 1000)));
  public readonly initialNav = signal<number>(100000);
  public readonly versionId = signal<number | null>(null);

  private readonly sections = computed<DefinitionSection[]>(() => {
    const model: ModelDetail | null = this.model();
    return model ? describeDefinition(model.definition) : [];
  });
  /** Weights of the spot sleeve: the model's own, else those of its base model. */
  public readonly spotWeights = computed<WeightSlice[]>(() => {
    const own: Record<string, number> = this.model()?.definition.weights ?? {};
    const source: Record<string, number> =
      Object.keys(own).length > 0 ? own : (this.baseDefinition()?.weights ?? {});
    return Object.entries(source)
      .filter(([, w]) => w > 0)
      .sort((a, b) => b[1] - a[1])
      .map(([asset, weight]) => ({ asset, weight }));
  });
  /** Hedge size per perp asset: hedge ratio times the spot weight (the live preview replaces it when loaded). */
  public readonly perpWeights = computed<WeightSlice[]>(() => {
    const perp: PerpSleeve | null | undefined = this.model()?.definition.perp;
    if (!perp) {
      return [];
    }
    const live: Record<string, number> = this.preview()?.perpWeights ?? {};
    if (Object.keys(live).length) {
      return Object.entries(live).map(([asset, weight]) => ({
        asset: `${asset}-PERP`,
        weight,
      }));
    }
    const spot: Map<string, number> = new Map(this.spotWeights().map((w) => [w.asset, w.weight]));
    const assets: string[] = perp.assets.length ? perp.assets : [...spot.keys()];
    return assets.map((asset) => ({
      asset: `${asset}-PERP`,
      weight: -(spot.get(asset) ?? 0) * perp.hedgeRatio,
    }));
  });
  public readonly spotRows = computed<WeightSlice[]>(() =>
    Object.entries(this.preview()?.spotWeights ?? {})
      .map(([asset, weight]) => ({ asset, weight }))
      .sort((a, b) => b.weight - a.weight),
  );
  public readonly perpSignals = computed<PerpSignal[]>(() => {
    const p: ModelPreview | null = this.preview();
    if (!p) {
      return [];
    }
    return Object.entries(p.perpWeights).map(([asset, weight]): PerpSignal => {
      const key: string = asset.toLowerCase();
      const close: string = p.explanation[`${key}_close`] ?? '';
      const sma: string = p.explanation[`${key}_sma30`] ?? p.explanation[`${key}_ma`] ?? '';
      const trend: string = p.explanation[`${key}_trend`] ?? '';
      const signal: string = close && sma ? `close ${close} vs MA ${sma}` : trend || 'per rule';
      return { asset, weight, signal, on: weight !== 0 };
    });
  });
  public readonly explanationChips = computed<Chip[]>(() =>
    Object.entries(this.preview()?.explanation ?? {})
      .filter(
        ([key]) =>
          !/_close$|_sma\d*$|_trend$|_perp_weight$|^as_of$|^base_rule$|^rule$|^base_model$/.test(
            key,
          ),
      )
      .map(([key, value]): Chip => ({
        label: words(key.replace(/_/g, ' ')),
        value,
      })),
  );
  public readonly ruleChips = computed<Chip[]>(() => {
    const m: ModelDetail | null = this.model();
    if (!m) {
      return [];
    }
    const chips: Chip[] = [{ label: 'Rule', value: words(m.definition.rule) }];
    if (m.definition.baseModelCode) {
      chips.push({ label: 'Base', value: m.definition.baseModelCode });
    }
    chips.push({ label: 'Cash', value: m.definition.cashAsset });
    for (const row of this.sections().find((s) => s.title === 'Rule')?.rows ?? []) {
      if (row.label !== 'Method' && row.label !== 'Base model') {
        chips.push({ label: row.label, value: row.value });
      }
    }
    chips.push({
      label: 'Max weight per asset',
      value: pct(m.definition.constraints?.maxWeightPerAsset ?? 1, 0),
    });
    if (m.definition.constraints?.longOnlySpot !== false) {
      chips.push({ label: 'Long-only', value: 'spot' });
    }
    return chips;
  });
  public readonly perpChips = computed<Chip[]>(() => this.chipsOf('Perpetual sleeve', ['Mode']));
  public readonly optionChips = computed<Chip[]>(() =>
    this.chipsOf('Options sleeve', ['Strategy']),
  );
  public readonly indexChips = computed<Chip[]>(() => this.chipsOf('Index rules', []));
  public readonly definitionJson = computed<string>(() =>
    JSON.stringify(this.model()?.definition ?? {}, null, 2),
  );
  public readonly activity = computed<TimelineItem[]>(() =>
    activityTimeline(this.audit(), dateTime),
  );
  public readonly needs = computed<string>(() => {
    const m: ModelDetail | null = this.model();
    if (!m) {
      return '';
    }
    return m.requiresOptions ? 'Options' : m.requiresDerivatives ? 'Perps' : 'Spot';
  });
  public readonly runError = computed<string>(() => {
    if (!this.start() || !this.end()) {
      return 'Choose a start and an end date.';
    }
    if (this.start() >= this.end()) {
      return 'The start date must be before the end date.';
    }
    if (this.end() > isoDay(new Date())) {
      return 'The end date cannot be in the future.';
    }
    if (!this.initialNav() || this.initialNav() <= 0) {
      return 'Initial NAV must be positive.';
    }
    return '';
  });

  private readonly _route: ActivatedRoute = inject(ActivatedRoute);
  private readonly _router: Router = inject(Router);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);
  private readonly _destroyRef: DestroyRef = inject(DestroyRef);
  private _id: number = 0;

  ngOnInit(): void {
    this._id = Number(this._route.snapshot.paramMap.get('id'));
    this.load();
    // refresh the backtest list while a run is queued or running
    interval(5000)
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(() => {
        if (this.backtests().some((b) => b.status === 'Queued' || b.status === 'Running')) {
          this.loadBacktests();
        }
      });
  }

  public followingHint(): string {
    const first: AccountSummary | undefined = this.model()?.accounts[0];
    return first ? `${first.name} · ${usdCompact(first.navUsd)}` : 'no account yet';
  }

  public needsHint(): string {
    const m: ModelDetail | null = this.model();
    return m?.requiresOptions
      ? 'spot and options'
      : m?.requiresDerivatives
        ? 'spot and perpetuals'
        : 'spot only';
  }

  public rebalanceHint(): string {
    const r: RebalancePolicy | undefined = this.model()?.definition.rebalance;
    return r ? `band ±${num(r.band * 100, 1)} pp · TWAP ${r.twapMinutes} min` : '';
  }

  public spotTitle(): string {
    const m: ModelDetail | null = this.model();
    if (!m) {
      return '';
    }
    return m.definition.baseModelCode
      ? `Spot sleeve · overlay on ${m.definition.baseModelCode}`
      : `Spot sleeve · ${words(m.definition.rule)}`;
  }

  public hashShort(): string {
    const hash: string | undefined =
      this.model()?.versions.find((v) => v.version === this.model()?.currentVersion)
        ?.definitionHash ?? this.model()?.versions[0]?.definitionHash;
    return hash ? `${hash.slice(0, 8)}…${hash.slice(-6)}` : '—';
  }

  public marketDataText(): string {
    const r: ModelRequirements | undefined = this.model()?.requirements;
    if (!r) {
      return '';
    }
    const parts: string[] = ['prices', `${r.historyDays} daily closes`];
    if (r.fundingAssets.length || r.fundingForAllSpotAssets) {
      parts.push('funding');
    }
    if (r.needsMarketCaps) {
      parts.push('market caps');
    }
    if (r.optionUnderlyings.length) {
      parts.push(`option chains (${r.optionUnderlyings.join(', ')})`);
    }
    return parts.join(' · ');
  }

  public policyText(): string {
    const m: ModelDetail | null = this.model();
    if (!m) {
      return '';
    }
    if (m.requiresOptions) {
      return 'options must be allowed';
    }
    return m.requiresDerivatives
      ? 'derivatives must be allowed'
      : 'spot only · no policy flag needed';
  }

  /** The current user already approved or rejected this version. */
  public decided(version: ModelVersion): boolean {
    const id: number | null = this.session.userId();
    return id !== null && version.approvals.some((a) => a.userId === id);
  }

  public versionLabel(versionId: number): string {
    const v: ModelVersion | undefined = this.model()?.versions.find((x) => x.id === versionId);
    return v ? `v${v.version}` : `#${versionId}`;
  }

  public jumpToRun(): void {
    document
      .getElementById('run-backtest')
      ?.scrollIntoView({ behavior: 'smooth', block: 'center' });
  }

  public async act(version: ModelVersion, action: 'submit' | 'approve' | 'reject'): Promise<void> {
    const titles: Record<typeof action, string> = {
      submit: `Submit v${version.version} for approval`,
      approve: `Approve v${version.version}`,
      reject: `Reject v${version.version}`,
    };
    const comment: string | null = await this._prompt.ask({
      title: titles[action],
      message:
        action === 'approve'
          ? 'Approving makes this version current and retires the previous one.'
          : undefined,
      label: 'Comment',
      okText: words(action),
      danger: action === 'reject',
      required: action === 'reject',
    });
    if (comment === null) {
      return;
    }
    this.busy.set(action);
    this._api.versionAction(this._id, version.id, action, comment).subscribe({
      next: (model: ModelDetail) => {
        this.busy.set(null);
        this.model.set(model);
        this.loadAudit();
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, `Could not ${action} the version.`);
      },
    });
  }

  public runBacktest(): void {
    if (this.runError()) {
      return;
    }
    const body: BacktestRequest = {
      versionId: this.versionId(),
      start: this.start(),
      end: this.end(),
      initialNavUsd: this.initialNav(),
    };
    this.busy.set('backtest');
    this._api.runBacktest(this._id, body).subscribe({
      next: (result: { id: number }) => {
        this.busy.set(null);
        void this._router.navigate(['/orbit/backtests', result.id]);
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not start the backtest.');
      },
    });
  }

  private chipsOf(title: string, skip: string[]): Chip[] {
    return (this.sections().find((s) => s.title === title)?.rows ?? [])
      .filter((row) => !skip.includes(row.label))
      .map((row): Chip => ({ label: row.label, value: row.value }));
  }

  private load(): void {
    this._api.model(this._id).subscribe({
      next: (model: ModelDetail) => {
        this.model.set(model);
        this.loading.set(false);
        this.loadBase(model);
        this.loadAudit(); // needs the version ids of the model
      },
      error: (err: unknown) => {
        this.loading.set(false);
        if (this.session.isNotFound(err)) {
          this.notFound.set(true);
          return;
        }
        this.session.fail(err, 'Could not load the model.');
      },
    });
    this._api.preview(this._id).subscribe({
      next: (preview: ModelPreview) => {
        this.preview.set(preview);
        this.previewLoading.set(false);
      },
      error: (err: unknown) => {
        this.previewLoading.set(false);
        this.previewError.set(
          `Preview unavailable: ${this.session.messageOf(err, 'the engine could not compute targets right now.')}`,
        );
      },
    });
    this.loadBacktests();
  }

  /** The base model of an overlay, for the spot sleeve bar (nice to have). */
  private loadBase(model: ModelDetail): void {
    const code: string | null | undefined = model.definition.baseModelCode;
    if (!code || Object.keys(model.definition.weights ?? {}).length > 0) {
      this.baseDefinition.set(null);
      return;
    }
    this._api.models().subscribe({
      next: (models: ModelSummary[]) => {
        const base: ModelSummary | undefined = models.find((m) => m.code === code);
        if (!base) {
          return;
        }
        this._api.model(base.id).subscribe({
          next: (detail: ModelDetail) => this.baseDefinition.set(detail.definition),
          error: () => this.baseDefinition.set(null),
        });
      },
      error: () => this.baseDefinition.set(null),
    });
  }

  private loadBacktests(): void {
    this._api.backtests(this._id).subscribe({
      next: (list: BacktestListItem[]) => this.backtests.set(list),
      error: (err: unknown) => this.session.fail(err, 'Could not load the backtests.'),
    });
  }

  private loadAudit(): void {
    // Version events (submitted, approved, rejected) are filed under the version's id.
    const versionIds: Set<number> = new Set((this.model()?.versions ?? []).map((v) => v.id));
    // One request per version: the API caps each answer at its newest events, so an unscoped ModelVersion query
    // would drop this model's events once other models have produced enough activity.
    forkJoin({
      model: this._api.audit('Model', this._id).pipe(catchError(() => of<AuditEvent[]>([]))),
      versions:
        versionIds.size === 0
          ? of<AuditEvent[]>([])
          : forkJoin(
              [...versionIds].map((id) =>
                this._api.audit('ModelVersion', id).pipe(catchError(() => of<AuditEvent[]>([]))),
              ),
            ).pipe(map((lists) => lists.flat())),
    }).subscribe({
      next: ({ model, versions }) =>
        this.audit.set(
          [
            ...model.filter((e) => e.subjectType === 'Model' && e.subjectId === this._id),
            ...versions.filter((e) => versionIds.has(e.subjectId)),
          ]
            .sort((a, b) => b.id - a.id)
            .slice(0, 10),
        ),
      error: () => this.audit.set([]),
    });
  }
}
