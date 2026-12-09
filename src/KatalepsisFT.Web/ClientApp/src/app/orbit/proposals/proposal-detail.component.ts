// Copied from Katalepsis Rest/ClientApp/src/app/ria/proposals/proposal-detail.component.ts at commit 9847e4f.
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
import { FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { RiaHarvestComponent } from './harvest-card.component';
import { DynamicDecimalPipe } from '../../shared/dynamic-decimal.pipe';
import { Observable, interval } from 'rxjs';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzEmptyModule } from 'ng-zorro-antd/empty';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputNumberModule } from 'ng-zorro-antd/input-number';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountDetail,
  Approval,
  ExecutionParameters,
  ExecutionParametersInput,
  ExecutionStyle,
  PreTradeCheckResult,
  PricingMode,
  ProposalDetail,
  TimelineEntry,
  ProposalOrder,
  ProposalStatus,
} from '../models/ria.models';
import {
  dateTime,
  num,
  pct,
  pp,
  usd,
  usdCompact,
  userLabel,
  words,
  kindLabel,
} from '../shared/ria-format';
import {
  RiaAvatarComponent,
  RiaBannerComponent,
  RiaCardComponent,
  RiaCheckComponent,
  RiaDriftComponent,
  RiaEmptyComponent,
  RiaEntityComponent,
  RiaKpiComponent,
  RiaKvComponent,
  RiaPageHeadComponent,
  RiaPillComponent,
  RiaStatusComponent,
  RiaTimelineComponent,
  TimelineItem,
} from '../shared/ria-kit.components';
import { RiaDemoIndexService } from '../shared/ria-demo-index.service';
import { RiaPromptService } from '../shared/ria-prompt.service';
import { RiaSessionService } from '../shared/ria-session.service';

type ProposalAction = 'approve' | 'reject' | 'cancel';
/** What the page is busy with: a proposal action or saving execution parameters. */
type Busy = ProposalAction | 'execution';
type CheckFilter = 'all' | 'blocking' | 'failed';

/** Editor of one order's execution parameters (percentages in the form, fractions in the API). */
type ExecutionForm = {
  style: FormControl<ExecutionStyle>;
  pricing: FormControl<PricingMode>;
  limitPrice: FormControl<number | null>;
  sliceMinQuantity: FormControl<number | null>;
  sliceMaxQuantity: FormControl<number | null>;
  twapMinutes: FormControl<number>;
  waitSecondsBetweenOrders: FormControl<number | null>;
  keepAliveSeconds: FormControl<number | null>;
  pausePrice: FormControl<number | null>;
  maxPauses: FormControl<number | null>;
  maxPriceDeviationPct: FormControl<number | null>;
  leverage: FormControl<number | null>;
};

/** The batch values of the fix-balance form: applied to every order of the proposal. */
type ExecutionFormValue = ReturnType<FormGroup<ExecutionForm>['getRawValue']>;
type BatchFormValue = ReturnType<FormGroup<BatchForm>['getRawValue']>;

type BatchForm = {
  pricing: FormControl<PricingMode | null>;
  waitSecondsBetweenOrders: FormControl<number | null>;
  keepAliveSeconds: FormControl<number | null>;
};

const STYLES: { value: ExecutionStyle; label: string; hint: string }[] = [
  {
    value: 'Twap',
    label: 'TWAP',
    hint: 'child limit orders from the live quote, in slices',
  },
  {
    value: 'Limit',
    label: 'Limit',
    hint: 'child orders at the one price below',
  },
  { value: 'Market', label: 'Market', hint: 'child market orders' },
];

interface Banner {
  kind: 'ok' | 'warn' | 'bad' | 'info';
  title: string;
  desc: string;
  testId: string;
}

const BLOCKED_DESC: string =
  'The proposal cannot be approved until these are resolved. Cancel it and generate a new one.';

const HIDDEN_CHECKS: ReadonlySet<string> = new Set([
  'WALLET_LINKED',
  'WALLET_FREE',
  'WALLET_USAGE',
  'MODE_VENUE',
]);

/** One proposal: orders with weight changes, pre-trade checks, the approval, account and timeline. */
@Component({
  selector: 'app-ria-proposal-detail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    RouterModule,
    ReactiveFormsModule,
    NzButtonModule,
    NzEmptyModule,
    NzIconModule,
    NzInputNumberModule,
    NzSelectModule,
    NzSkeletonModule,
    DynamicDecimalPipe,
    RiaHarvestComponent,
    RiaAvatarComponent,
    RiaBannerComponent,
    RiaCardComponent,
    RiaCheckComponent,
    RiaDriftComponent,
    RiaEmptyComponent,
    RiaEntityComponent,
    RiaKpiComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
    RiaTimelineComponent,
  ],
  template: `
    <div data-testid="proposal-detail">
      @if (loading()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 10 }" />
      } @else if (notFound()) {
        <nz-empty nzNotFoundContent="This proposal does not exist." />
      } @else if (proposal(); as p) {
        <app-ria-page-head [title]="kindLabel(p.kind) + ' proposal #' + p.id">
          <ng-container eyebrow>
            <a [routerLink]="['/orbit/proposals']">Proposals</a>
            <span class="sep">/</span>
            <a [routerLink]="['/orbit/accounts', p.accountId]">{{ p.accountName }}</a>
          </ng-container>
          <ng-container pills>
            <app-ria-status of="proposal" [value]="p.status" testId="proposal-status" />
            <app-ria-status of="mode" [value]="p.mode" />
            @if (demo.isDemo(p.accountId)) {
              <app-ria-pill kind="demo" testId="demo-tag">Demo</app-ria-pill>
            }
          </ng-container>
          <ng-container meta>
            <span>{{ p.firmName }} · {{ p.modelName ?? 'no model' }}</span>
            <span>NAV {{ usd(p.navUsd) }}</span>
            <span
              >Generated by <b class="ria-dark">{{ makerName() }}</b> ·
              {{ dateTime(p.createdAt) }}</span
            >
          </ng-container>
          <ng-container actions>
            @if (canCancel()) {
              <button
                nz-button
                data-testid="cancel-proposal"
                [nzLoading]="busy() === 'cancel'"
                [disabled]="busy() !== null"
                (click)="act('cancel')"
              >
                Cancel proposal
              </button>
            }
            @if (canDecide()) {
              <button
                nz-button
                nzDanger
                data-testid="reject-proposal"
                [nzLoading]="busy() === 'reject'"
                [disabled]="busy() !== null"
                (click)="act('reject')"
              >
                <span nz-icon nzType="close"></span>Reject
              </button>
              @if (!hasDecided()) {
                <button
                  nz-button
                  nzType="primary"
                  data-testid="approve-proposal"
                  [nzLoading]="busy() === 'approve'"
                  [disabled]="busy() !== null || blocking().length > 0"
                  (click)="act('approve')"
                >
                  <span nz-icon nzType="check"></span>Approve
                </button>
              }
            }
          </ng-container>
        </app-ria-page-head>

        @if (banner(); as b) {
          <app-ria-banner [kind]="b.kind" [title]="b.title" [desc]="b.desc" [testId]="b.testId" />
        }

        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-orders"
            label="Orders"
            [value]="p.orderCount"
            [hint]="ordersHint()"
          />
          <app-ria-kpi
            testId="kpi-notional"
            label="Notional"
            [value]="usdCompact(p.notionalUsd)"
            [hint]="turnoverHint()"
          />
          <app-ria-kpi
            testId="kpi-cost"
            label="Est. all-in cost"
            [value]="num(p.estimatedCostBps, 1)"
            unit="bps"
            [hint]="costHint()"
          />
          <app-ria-kpi
            testId="kpi-largest"
            label="Largest order"
            [value]="usdCompact(largestOrder())"
            [hint]="largestHint()"
          />
          <app-ria-kpi
            testId="kpi-checks"
            label="Checks"
            [value]="passedChecks().length + ' / ' + shownChecks().length"
            [tone]="blocking().length ? 'bad' : failedChecks().length ? 'warn' : 'good'"
            [accent]="true"
            [hint]="checksHint()"
          />
          <app-ria-kpi
            testId="kpi-approvals"
            label="Approval"
            [value]="p.approvalCount >= p.requiredApprovals ? 'Given' : 'Waiting'"
            [tone]="p.approvalCount >= p.requiredApprovals ? 'good' : 'warn'"
            [accent]="true"
            hint="one Admin or Trader"
          />
        </div>

        <div class="ria-main">
          <div>
            @if (p.kind === 'TaxLossHarvest') {
              <app-ria-harvest [proposalId]="p.id" [status]="p.status" />
            }
            <app-ria-card
              title="Orders"
              sub="spot legs run first"
              [flush]="true"
              testId="orders-card"
            >
              @if (canEditExecution()) {
                <form
                  extra
                  class="ria-exec-batch"
                  [formGroup]="batch"
                  (ngSubmit)="applyBatch()"
                  data-testid="execution-batch"
                >
                  <span class="ria-muted small">All orders:</span>
                  <nz-select
                    formControlName="pricing"
                    nzPlaceHolder="pricing"
                    nzSize="small"
                    nzAllowClear
                    style="width: 110px"
                    data-testid="batch-pricing"
                  >
                    <nz-option nzValue="Maker" nzLabel="Maker" />
                    <nz-option nzValue="Taker" nzLabel="Taker" />
                  </nz-select>
                  <nz-input-number
                    formControlName="waitSecondsBetweenOrders"
                    nzSize="small"
                    [nzMin]="0"
                    [nzMax]="86400"
                    nzPlaceHolder="wait s"
                    style="width: 90px"
                    data-testid="batch-wait"
                  />
                  <nz-input-number
                    formControlName="keepAliveSeconds"
                    nzSize="small"
                    [nzMin]="5"
                    [nzMax]="86400"
                    [nzPlaceHolder]="'keep-alive ' + p.executionDefaults.keepAliveSeconds + ' s'"
                    style="width: 120px"
                    data-testid="batch-keepalive"
                  />
                  <button
                    nz-button
                    nzSize="small"
                    type="submit"
                    [disabled]="busy() !== null || batchEmpty()"
                    [nzLoading]="busy() === 'execution'"
                    data-testid="batch-apply"
                  >
                    Apply to all
                  </button>
                </form>
              }
              @if (p.orders.length) {
                <table class="ria-rt dense ord" data-testid="orders-table">
                  <thead>
                    <tr>
                      <th>Instrument</th>
                      <th>Side</th>
                      <th class="num">Quantity</th>
                      <th class="num">Ref. price</th>
                      <th class="num">Notional</th>
                      <th style="width: 120px">Weight before → after</th>
                      <th style="width: 90px">Execution</th>
                      <th>Status</th>
                      <th class="num">Filled</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (o of p.orders; track o.id) {
                      <tr [attr.data-testid]="'order-' + o.sequence">
                        <td>
                          <div class="ria-dark">{{ o.symbol }}</div>
                          <div class="small ria-muted">
                            {{ instrumentText(o) }}
                          </div>
                        </td>
                        <td [class]="o.side === 'Buy' ? 'side-buy' : 'side-sell'">
                          {{ o.side }}
                        </td>
                        <td class="num mono">
                          {{ o.quantity | dynamicDecimal }}
                        </td>
                        <td class="num">
                          {{ o.referencePrice | dynamicDecimal }}
                        </td>
                        <td class="num">{{ usd(o.notionalUsd) }}</td>
                        <td>
                          @if (o.weightBefore !== null && o.weightAfter !== null) {
                            <div class="ria-wdelta">
                              <span class="pct ria-muted">{{ pct(o.weightBefore, 1) }}</span>
                              <div class="ria-wb thin">
                                <i
                                  [style.width.%]="
                                    Math.min(Math.abs(o.weightBefore), Math.abs(o.weightAfter)) *
                                    100
                                  "
                                  [style.background]="sideColor(o)"
                                  style="opacity: 0.35"
                                ></i>
                                <i
                                  [style.width.%]="Math.abs(o.weightAfter - o.weightBefore) * 100"
                                  [style.background]="sideColor(o)"
                                ></i>
                              </div>
                              <span class="pct ria-dark">{{ pct(o.weightAfter, 1) }}</span>
                            </div>
                          } @else {
                            <span class="ria-muted">—</span>
                          }
                        </td>
                        <td [attr.data-testid]="'execution-' + o.sequence">
                          <div class="small ria-dark">
                            {{ executionTitle(o) }}
                          </div>
                          @for (line of executionDetails(o); track line) {
                            <div class="small ria-muted">{{ line }}</div>
                          }
                          @if (canEditExecution()) {
                            <button
                              type="button"
                              class="link-button small"
                              [attr.data-testid]="'execution-edit-' + o.sequence"
                              (click)="editing() === o.id ? closeEditor() : openEditor(o)"
                            >
                              {{ editing() === o.id ? 'Close' : 'Edit' }}
                            </button>
                          }
                        </td>
                        <td>
                          <app-ria-status of="order" [value]="o.status" />
                          @if (o.error) {
                            <!-- A note on a filled order is information; on any other order it is an error. -->
                            <div
                              class="small"
                              [class.neg]="o.status !== 'Filled'"
                              [class.ria-muted]="o.status === 'Filled'"
                            >
                              {{ o.error }}
                            </div>
                          }
                        </td>
                        <td class="num fill">
                          {{ qty(o.filledQuantity) }}
                          @if (o.averagePrice) {
                            <div class="small ria-muted">@ {{ px(o.averagePrice) }}</div>
                          }
                          <div class="small ria-muted">fees {{ usd(o.feesUsd, 2) }}</div>
                        </td>
                      </tr>
                      @if (editing() === o.id && editor) {
                        <tr
                          class="ria-exec-editor-row"
                          [attr.data-testid]="'execution-editor-' + o.sequence"
                        >
                          <td colspan="9">
                            <form
                              class="ria-exec-editor"
                              [formGroup]="editor"
                              (ngSubmit)="saveEditor(o)"
                            >
                              <div class="field">
                                <label>Order type</label>
                                <nz-select formControlName="style" data-testid="exec-style">
                                  @for (s of styleOptions; track s.value) {
                                    <nz-option [nzValue]="s.value" [nzLabel]="s.label" />
                                  }
                                </nz-select>
                                <div class="hint">{{ styleHint() }}</div>
                              </div>
                              @if (editor.controls.style.value === 'Limit') {
                                <div class="field">
                                  <label>Limit price</label>
                                  <nz-input-number
                                    formControlName="limitPrice"
                                    [nzMin]="0"
                                    [nzStep]="o.referencePrice / 1000"
                                    data-testid="exec-limit"
                                  />
                                  <div class="hint">
                                    reference
                                    {{ o.referencePrice | dynamicDecimal }}
                                  </div>
                                </div>
                              }
                              @if (editor.controls.style.value === 'Twap') {
                                <div class="field">
                                  <label>Pricing</label>
                                  <nz-select formControlName="pricing" data-testid="exec-pricing">
                                    <nz-option
                                      nzValue="Maker"
                                      nzLabel="Maker (inside the spread first)"
                                    />
                                    <nz-option nzValue="Taker" nzLabel="Taker (cross at once)" />
                                  </nz-select>
                                </div>
                                <div class="field">
                                  <label>TWAP window (min)</label>
                                  <nz-input-number
                                    formControlName="twapMinutes"
                                    [nzMin]="0"
                                    [nzMax]="1440"
                                    data-testid="exec-twap"
                                  />
                                  <div class="hint">
                                    one slice per
                                    {{ p.executionDefaults.minutesPerSlice }}
                                    min, at most
                                    {{ p.executionDefaults.maxSlices }}
                                  </div>
                                </div>
                              }
                              <div class="field">
                                <label>Slice min (units)</label>
                                <nz-input-number
                                  formControlName="sliceMinQuantity"
                                  [nzMin]="0"
                                  [nzStep]="o.quantity / 20"
                                  data-testid="exec-slice-min"
                                />
                              </div>
                              <div class="field">
                                <label>Slice max (units)</label>
                                <nz-input-number
                                  formControlName="sliceMaxQuantity"
                                  [nzMin]="0"
                                  [nzStep]="o.quantity / 20"
                                  data-testid="exec-slice-max"
                                />
                                <div class="hint">
                                  order quantity
                                  {{ o.quantity | dynamicDecimal }}
                                </div>
                              </div>
                              <div class="field">
                                <label>Wait between orders (s)</label>
                                <nz-input-number
                                  formControlName="waitSecondsBetweenOrders"
                                  [nzMin]="0"
                                  [nzMax]="86400"
                                  nzPlaceHolder="spread over the window"
                                  data-testid="exec-wait"
                                />
                              </div>
                              <div class="field">
                                <label>Keep-alive (s)</label>
                                <nz-input-number
                                  formControlName="keepAliveSeconds"
                                  [nzMin]="5"
                                  [nzMax]="86400"
                                  [nzPlaceHolder]="'' + p.executionDefaults.keepAliveSeconds"
                                  data-testid="exec-keepalive"
                                />
                                <div class="hint">
                                  a child order is cancelled and re-placed after this
                                </div>
                              </div>
                              <div class="field">
                                <label>Pause price</label>
                                <nz-input-number
                                  formControlName="pausePrice"
                                  [nzMin]="0"
                                  [nzStep]="o.referencePrice / 1000"
                                  nzPlaceHolder="none"
                                  data-testid="exec-pause"
                                />
                                <div class="hint">
                                  {{
                                    o.side === 'Buy'
                                      ? 'pauses while the quote is above'
                                      : 'pauses while the quote is below'
                                  }}
                                </div>
                              </div>
                              <div class="field">
                                <label>Max pauses</label>
                                <nz-input-number
                                  formControlName="maxPauses"
                                  [nzMin]="0"
                                  [nzMax]="1000"
                                  nzPlaceHolder="unlimited"
                                  data-testid="exec-max-pauses"
                                />
                                <div class="hint">stops the order past this many pauses</div>
                              </div>
                              @if (o.instrument !== 'Option') {
                                <div class="field">
                                  <label>Max price deviation (%)</label>
                                  <nz-input-number
                                    formControlName="maxPriceDeviationPct"
                                    [nzMin]="0.01"
                                    [nzMax]="100"
                                    [nzPlaceHolder]="
                                      '' + p.executionDefaults.maxPriceDeviation * 100
                                    "
                                    data-testid="exec-collar"
                                  />
                                  <div class="hint">
                                    from the reference price; the order stops beyond it
                                  </div>
                                </div>
                              }
                              @if (o.instrument === 'Perp') {
                                <div class="field">
                                  <label>Leverage</label>
                                  <nz-input-number
                                    formControlName="leverage"
                                    [nzMin]="1"
                                    [nzMax]="10"
                                    data-testid="exec-leverage"
                                  />
                                </div>
                              }
                              <div class="ria-exec-actions">
                                <button
                                  nz-button
                                  nzType="primary"
                                  type="submit"
                                  [disabled]="editor.invalid || busy() !== null"
                                  [nzLoading]="busy() === 'execution'"
                                  data-testid="exec-save"
                                >
                                  Save for this order
                                </button>
                                <button nz-button type="button" (click)="closeEditor()">
                                  Cancel
                                </button>
                                <span class="small ria-muted">
                                  Saving withdraws approvals already given.
                                </span>
                              </div>
                            </form>
                          </td>
                        </tr>
                      }
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty>This proposal has no orders.</app-ria-empty>
              }
            </app-ria-card>

            <app-ria-card
              title="Pre-trade checks"
              [sub]="passedChecks().length + ' passed · ' + failedChecks().length + ' failed'"
              testId="checks-card"
            >
              <span class="ria-segs" extra>
                @for (f of checkFilters; track f.key) {
                  <button
                    type="button"
                    [class.on]="checkFilter() === f.key"
                    [attr.data-testid]="'checks-' + f.key"
                    (click)="checkFilter.set(f.key)"
                  >
                    {{ f.label }}
                  </button>
                }
              </span>
              @if (visibleChecks().length) {
                <div class="ria-checks">
                  @for (check of visibleChecks(); track check.code) {
                    <app-ria-check
                      [state]="checkState(check)"
                      [title]="check.title"
                      [detail]="check.detail"
                      [code]="check.code.toUpperCase()"
                    />
                  }
                </div>
              } @else {
                <app-ria-empty icon="safety">No checks for this filter.</app-ria-empty>
              }
            </app-ria-card>
          </div>

          <div>
            <app-ria-card title="Approval" testId="approvals-card">
              <div class="ria-side-list">
                <div class="li">
                  <app-ria-avatar [name]="makerName()" size="sm" [round]="true" />
                  <div>
                    <div class="lt">
                      {{ makerName() }}
                      <span class="ria-muted small">· maker</span>
                    </div>
                    <div class="ls">Generated {{ dateTime(p.createdAt) }}</div>
                  </div>
                </div>
                @for (a of p.approvals; track a.id) {
                  <div class="li" [attr.data-testid]="'approval-' + a.id">
                    <app-ria-avatar [name]="a.userName" size="sm" [round]="true" />
                    <div>
                      <div class="lt">
                        {{ a.userName }}
                        <span class="ria-muted small">· checker</span>
                      </div>
                      <div class="ls">
                        @if (a.comment) {
                          “{{ a.comment }}” ·
                        }
                        {{ dateTime(a.createdAt) }}
                      </div>
                    </div>
                    <span class="lx"
                      ><app-ria-pill
                        [kind]="a.decision === 'Approved' ? 'ok' : 'bad'"
                        [dot]="true"
                        >{{ a.decision }}</app-ria-pill
                      ></span
                    >
                  </div>
                }
                @if (awaitingApproval()) {
                  <div class="li">
                    <span class="ria-av sm round ria-ghost">?</span>
                    <div>
                      <div class="lt ria-muted">Checker</div>
                      <div class="ls">Any Admin or Trader</div>
                    </div>
                    <span class="lx"><app-ria-pill kind="warn">Waiting</app-ria-pill></span>
                  </div>
                }
              </div>
              @if (canDecide() && !hasDecided()) {
                <div class="ria-row ria-mt">
                  <button
                    nz-button
                    nzType="primary"
                    [disabled]="busy() !== null || blocking().length > 0"
                    (click)="act('approve')"
                  >
                    <span nz-icon nzType="check"></span>Approve
                  </button>
                  <button nz-button nzDanger [disabled]="busy() !== null" (click)="act('reject')">
                    Reject
                  </button>
                </div>
                <div class="ria-hint">
                  Approving starts execution on the next worker poll (≤ 10 s).
                  {{
                    p.mode === 'Paper' ? 'Paper fills are simulated at the reference price.' : ''
                  }}
                </div>
              }
            </app-ria-card>

            <app-ria-card title="Account" testId="account-card">
              <app-ria-entity [name]="p.accountName" size="lg"
                >{{ p.firmName }}
                @if (account(); as acc) {
                  · {{ words(acc.accountType) }}
                }
              </app-ria-entity>
              <div class="ria-kvl ria-mt">
                <app-ria-kv k="Mode"><app-ria-status of="mode" [value]="p.mode" /></app-ria-kv>
                <app-ria-kv k="NAV">{{ usd(p.navUsd) }}</app-ria-kv>
                <app-ria-kv k="Model">{{ p.modelName ?? '—' }}</app-ria-kv>
                @if (account(); as acc) {
                  <app-ria-kv k="Drift now"
                    ><app-ria-drift
                      [pp]="acc.modelId ? acc.maxDriftPp : null"
                      [status]="acc.driftStatus"
                  /></app-ria-kv>
                  <app-ria-kv k="Halted">
                    @if (acc.isHalted) {
                      <app-ria-pill kind="bad" [dot]="true">Yes</app-ria-pill>
                    } @else {
                      No
                    }
                  </app-ria-kv>
                  @if (acc.isHalted && acc.haltReason) {
                    <div class="ria-hint">{{ acc.haltReason }}</div>
                  }
                }
              </div>
              <div class="ria-row ria-mt">
                <a nz-button nzSize="small" [routerLink]="['/orbit/accounts', p.accountId]"
                  ><span nz-icon nzType="eye"></span>Open account</a
                >
              </div>
            </app-ria-card>

            <app-ria-card title="Timeline" testId="timeline-card">
              <app-ria-timeline [items]="timeline()" />
            </app-ria-card>
          </div>
        </div>
      }
    </div>
  `,
  styles: [
    `
      .ria-mb {
        margin-bottom: 12px;
      }
      .ria-exec-batch {
        display: flex;
        gap: 8px;
        align-items: center;
        flex-wrap: wrap;
      }
      .ria-exec-editor-row td {
        padding: 0 !important;
      }
      .ria-exec-editor {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(200px, 1fr));
        gap: 0 16px;
        padding: 12px 16px 4px;
        background: #fafafa;
        border-top: 1px solid #f0f0f0;
      }
      .ria-exec-editor .field {
        margin-bottom: 10px;
      }
      .ria-exec-editor nz-input-number {
        width: 100%;
      }
      .ria-exec-actions {
        grid-column: 1 / -1;
        display: flex;
        gap: 8px;
        align-items: center;
        margin: 4px 0 8px;
      }
    `,
  ],
})
export class ProposalDetailComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly demo: RiaDemoIndexService = inject(RiaDemoIndexService);
  public readonly usd: typeof usd = usd;
  public readonly usdCompact: typeof usdCompact = usdCompact;
  public readonly num: typeof num = num;
  public readonly pct: typeof pct = pct;
  public readonly pp: typeof pp = pp;
  public readonly words: typeof words = words;
  public readonly kindLabel: typeof kindLabel = kindLabel;
  public readonly dateTime: typeof dateTime = dateTime;
  public readonly Math: Math = Math;

  /** A filled quantity with at most four decimals (two from 1000 up), no trailing zeros. */
  public qty(value: number): string {
    return String(Number(value.toFixed(value >= 1000 ? 2 : 4)));
  }

  /** An average fill price with a sensible number of decimals for its size. */
  public px(value: number): string {
    return String(Number(value.toFixed(value >= 10 ? 2 : value >= 1 ? 4 : 5)));
  }
  public readonly checkFilters: { key: CheckFilter; label: string }[] = [
    { key: 'all', label: 'All' },
    { key: 'blocking', label: 'Blocking' },
    { key: 'failed', label: 'Failed' },
  ];

  public readonly proposal = signal<ProposalDetail | null>(null);
  public readonly styleOptions = STYLES;
  /** Order whose execution editor is open. */
  public readonly editing = signal<number | null>(null);
  public editor: FormGroup<ExecutionForm> | null = null;
  public readonly batch = new FormGroup<BatchForm>({
    pricing: new FormControl<PricingMode | null>(null),
    waitSecondsBetweenOrders: new FormControl<number | null>(null),
    keepAliveSeconds: new FormControl<number | null>(null),
  });
  /** Parameters may change while the proposal waits for approval (an approval given is withdrawn by a change). */
  public readonly canEditExecution = computed<boolean>(
    () => this.session.canWrite() && this.proposal()?.status === 'PendingApproval',
  );
  public readonly account = signal<AccountDetail | null>(null);
  public readonly loading = signal<boolean>(true);
  public readonly notFound = signal<boolean>(false);
  public readonly busy = signal<Busy | null>(null);
  public readonly checkFilter = signal<CheckFilter>('all');

  /** Paper only: the wallet and venue checks always pass, so they are left out of the tiles and the counts. */
  public readonly shownChecks = computed<PreTradeCheckResult[]>(() =>
    (this.proposal()?.checks ?? []).filter((c) => !HIDDEN_CHECKS.has(c.code.toUpperCase())),
  );
  public readonly blocking = computed<PreTradeCheckResult[]>(() =>
    this.shownChecks().filter((c) => !c.passed && c.blocking),
  );
  public readonly failedChecks = computed<PreTradeCheckResult[]>(() =>
    this.shownChecks().filter((c) => !c.passed),
  );
  public readonly passedChecks = computed<PreTradeCheckResult[]>(() =>
    this.shownChecks().filter((c) => c.passed),
  );
  public readonly visibleChecks = computed<PreTradeCheckResult[]>(() => {
    const checks: PreTradeCheckResult[] = this.shownChecks();
    switch (this.checkFilter()) {
      case 'blocking':
        return checks.filter((c) => c.blocking);
      case 'failed':
        return checks.filter((c) => !c.passed);
      default:
        return checks;
    }
  });
  public readonly largestOrder = computed<number>(() =>
    (this.proposal()?.orders ?? []).reduce(
      (max: number, o: ProposalOrder) => Math.max(max, o.notionalUsd),
      0,
    ),
  );
  /** Pending approval and the user may approve / reject. */
  public readonly canDecide = computed<boolean>(
    () => this.proposal()?.status === 'PendingApproval' && this.session.canWrite(),
  );
  public readonly canCancel = computed<boolean>(() => {
    const status: string | undefined = this.proposal()?.status;
    // The API cancels only before execution starts; an executing proposal is stopped by halting the account.
    return this.session.canWrite() && (status === 'PendingApproval' || status === 'Approved');
  });
  public readonly hasDecided = computed<boolean>(() => {
    const me: number | null = this.session.userId();
    return me !== null && (this.proposal()?.approvals ?? []).some((a) => a.userId === me);
  });
  /** Pending and nobody approved yet (a rejection ends the proposal, so this is the only open state). */
  public readonly awaitingApproval = computed<boolean>(() => {
    const p: ProposalDetail | null = this.proposal();
    return (
      !!p &&
      p.status === 'PendingApproval' &&
      !p.approvals.some((a: Approval) => a.decision === 'Approved')
    );
  });
  public readonly banner = computed<Banner | null>(() => {
    const p: ProposalDetail | null = this.proposal();
    if (!p) {
      return null;
    }
    const status: ProposalStatus = p.status;
    if (status === 'PendingApproval') {
      if (this.blocking().length) {
        return {
          kind: 'bad',
          title: 'Blocked by pre-trade checks',
          desc: BLOCKED_DESC,
          testId: 'blocking-checks',
        };
      }
      return {
        kind: 'warn',
        title: 'Waiting for approval',
        desc: `One approval from an Admin or Trader starts execution.${
          this.session.canWrite() ? ' You can approve it.' : ''
        }`,
        testId: 'pending-banner',
      };
    }
    const rejection: Approval | undefined = p.approvals.find(
      (a: Approval) => a.decision === 'Rejected',
    );
    const byStatus: Record<string, Banner> = {
      Approved: {
        kind: 'info',
        title: 'Approved, waiting for the worker',
        desc: 'Approved proposals are picked up within 10 seconds.',
        testId: 'approved-banner',
      },
      Executing: {
        kind: 'info',
        title: 'Executing',
        desc: 'Orders are being placed. This page refreshes every 5 seconds.',
        testId: 'executing-banner',
      },
      Completed: {
        kind: 'ok',
        title: 'Completed',
        desc: 'Every order filled.',
        testId: 'completed-banner',
      },
      PartiallyCompleted: {
        kind: 'warn',
        title: 'Partially completed',
        desc: 'Some orders did not fill; the account keeps the executed legs.',
        testId: 'partial-banner',
      },
      Failed: {
        kind: 'bad',
        title: 'Execution failed',
        desc: p.error ?? 'See the orders for the error.',
        testId: 'failed-banner',
      },
      Rejected: {
        kind: 'bad',
        title: 'Rejected',
        desc: rejection
          ? `${rejection.userName}: ${rejection.comment ?? 'no comment'}`
          : this.blocking().length
            ? 'The blocking pre-trade checks failed.'
            : 'Rejected before execution.',
        testId: 'rejected-banner',
      },
      Cancelled: {
        kind: 'info',
        title: 'Cancelled',
        desc: 'No order of this proposal runs.',
        testId: 'cancelled-banner',
      },
      Halted: {
        kind: 'bad',
        title: 'Halted',
        desc: 'Execution stopped by a halt; open orders were cancelled.',
        testId: 'halted-banner',
      },
    };
    return byStatus[status] ?? null;
  });
  public readonly timeline = computed<TimelineItem[]>(() => {
    const p: ProposalDetail | null = this.proposal();
    if (!p) {
      return [];
    }
    // The API lists some events twice: as the raw event name ("ExecutionFinished") and as a sentence
    // ("Execution finished: Completed"). A raw name that has a sentence beginning with it is dropped.
    const sentences: string[] = p.timeline
      .filter((t) => /\s/.test(t.text))
      .map((t) => t.text.toLowerCase());
    const shown: TimelineEntry[] = p.timeline
      .filter(
        (t) =>
          /\s/.test(t.text) || !sentences.some((x) => x.startsWith(words(t.text).toLowerCase())),
      )
      .map((t) => (/\s/.test(t.text) ? t : { ...t, text: words(t.text) }));
    const items: TimelineItem[] = [...shown].reverse().map((t) => ({
      state: /fail|reject|cancel|halt/i.test(t.text)
        ? 'bad'
        : /approved|completed|finished|passed/i.test(t.text)
          ? 'ok'
          : '',
      title: t.text.replace('TaxLossHarvest', 'Tax-loss harvest'),
      sub: dateTime(t.at),
    }));
    if (p.status === 'PendingApproval') {
      items.unshift({
        state: 'now',
        title: 'Waiting for approval',
        sub: `since ${dateTime(p.createdAt)}`,
      });
    } else if (p.status === 'Executing' || p.status === 'Approved') {
      items.unshift({
        state: 'now',
        title: words(p.status),
        sub: 'in progress',
      });
    }
    return items;
  });

  private readonly _route: ActivatedRoute = inject(ActivatedRoute);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);
  private readonly _destroyRef: DestroyRef = inject(DestroyRef);
  private _id: number = 0;

  ngOnInit(): void {
    this._id = Number(this._route.snapshot.paramMap.get('id'));
    this.demo.load();
    this.load();
    // keep fills and status fresh while the proposal is being executed
    interval(5000)
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(() => {
        const status: string | undefined = this.proposal()?.status;
        if (status === 'Approved' || status === 'Executing') {
          this.load();
        }
      });
  }

  public makerName(): string {
    const p: ProposalDetail | null = this.proposal();
    if (p?.createdByUserName) {
      return p.createdByUserName;
    }
    return p ? userLabel(p.createdByUserId) : 'the platform';
  }

  public ordersHint(): string {
    const orders: ProposalOrder[] = this.proposal()?.orders ?? [];
    const sells: number = orders.filter((o) => o.side === 'Sell').length;
    const buys: number = orders.length - sells;
    const kinds: Set<string> = new Set(orders.map((o) => o.instrument));
    const scope: string =
      kinds.size === 1 && kinds.has('Spot')
        ? 'spot only'
        : [...kinds].map((k) => k.toLowerCase()).join(' + ');
    return orders.length
      ? `${sells} sell · ${buys} buy${scope ? ' · ' + scope : ''}`
      : 'nothing to trade';
  }

  public turnoverHint(): string {
    const p: ProposalDetail | null = this.proposal();
    if (!p || p.navUsd <= 0) {
      return '';
    }
    return `${num((p.notionalUsd / p.navUsd) * 100, 1)}% of NAV turns over`;
  }

  public costHint(): string {
    const p: ProposalDetail | null = this.proposal();
    return p ? `≈ ${usd((p.notionalUsd * p.estimatedCostBps) / 10000)} · fee + half spread` : '';
  }

  public largestHint(): string {
    const p: ProposalDetail | null = this.proposal();
    const cap: PreTradeCheckResult | undefined = p?.checks.find(
      (c) => c.code.toLowerCase() === 'max_order',
    );
    return cap ? this.moneyIn(cap.detail) : `of ${p?.orders.length ?? 0} orders`;
  }

  /** The backend's check text carries bare amounts ("at most 1212500 USD"): show them as money. */
  private moneyIn(text: string): string {
    return text.replace(/(\d+(?:\.\d+)?) USD/g, (_m: string, amount: string) =>
      usd(Number(amount)),
    );
  }

  public checksHint(): string {
    const blocking: number = this.blocking().length;
    const failed: number = this.failedChecks().length;
    if (blocking) {
      return `${blocking} blocking`;
    }
    return failed ? `${failed} failed · none blocking` : 'passed · none blocking';
  }

  // ---------------------------------------------------------------- execution parameters

  public executionTitle(order: ProposalOrder): string {
    const e: ExecutionParameters = order.execution;
    switch (e.style) {
      case 'Market':
        return 'Market';
      case 'Limit':
        return `Limit @ ${e.limitPrice ?? '—'}`;
      default:
        return `TWAP ${e.twapMinutes} min · ${e.pricing.toLowerCase()}`;
    }
  }

  /** The values an order sets on its own (nothing listed = the executor's defaults). */
  public executionDetails(order: ProposalOrder): string[] {
    const e: ExecutionParameters = order.execution;
    const lines: string[] = [];
    if (e.sliceMinQuantity !== null || e.sliceMaxQuantity !== null) {
      lines.push(`slices ${e.sliceMinQuantity ?? '…'}–${e.sliceMaxQuantity ?? '…'}`);
    }
    if (e.waitSecondsBetweenOrders !== null) {
      lines.push(`wait ${e.waitSecondsBetweenOrders} s`);
    }
    if (e.keepAliveSeconds !== null) {
      lines.push(`keep-alive ${e.keepAliveSeconds} s`);
    }
    if (e.pausePrice !== null) {
      lines.push(`pause @ ${e.pausePrice}${e.maxPauses !== null ? ` (max ${e.maxPauses})` : ''}`);
    }
    if (e.maxPriceDeviation !== null) {
      lines.push(`collar ${num(e.maxPriceDeviation * 100, 2)} %`);
    }
    if (order.instrument === 'Perp' && e.leverage !== null && e.leverage !== 1) {
      lines.push(`${e.leverage}x`);
    }
    return lines;
  }

  public styleHint(): string {
    const style: ExecutionStyle | undefined = this.editor?.controls.style.value;
    return STYLES.find((s) => s.value === style)?.hint ?? '';
  }

  public openEditor(order: ProposalOrder): void {
    const e: ExecutionParameters = order.execution;
    this.editor = new FormGroup<ExecutionForm>({
      style: new FormControl<ExecutionStyle>(e.style, { nonNullable: true }),
      pricing: new FormControl<PricingMode>(e.pricing, { nonNullable: true }),
      limitPrice: new FormControl<number | null>(e.limitPrice),
      sliceMinQuantity: new FormControl<number | null>(e.sliceMinQuantity),
      sliceMaxQuantity: new FormControl<number | null>(e.sliceMaxQuantity),
      twapMinutes: new FormControl<number>(e.twapMinutes, {
        nonNullable: true,
        validators: [Validators.min(0), Validators.max(1440)],
      }),
      waitSecondsBetweenOrders: new FormControl<number | null>(e.waitSecondsBetweenOrders),
      keepAliveSeconds: new FormControl<number | null>(e.keepAliveSeconds),
      pausePrice: new FormControl<number | null>(e.pausePrice),
      maxPauses: new FormControl<number | null>(e.maxPauses),
      maxPriceDeviationPct: new FormControl<number | null>(
        e.maxPriceDeviation === null ? null : e.maxPriceDeviation * 100,
      ),
      leverage: new FormControl<number | null>(e.leverage),
    });
    this.editing.set(order.id);
  }

  public closeEditor(): void {
    this.editing.set(null);
    this.editor = null;
  }

  public saveEditor(order: ProposalOrder): void {
    if (!this.editor || this.editor.invalid) {
      return;
    }
    const v: ExecutionFormValue = this.editor.getRawValue();
    const input: ExecutionParametersInput = {
      style: v.style,
      pricing: v.pricing,
      limitPrice: v.style === 'Limit' ? v.limitPrice : null,
      sliceMinQuantity: v.sliceMinQuantity,
      sliceMaxQuantity: v.sliceMaxQuantity,
      twapMinutes: v.twapMinutes,
      waitSecondsBetweenOrders: v.waitSecondsBetweenOrders,
      keepAliveSeconds: v.keepAliveSeconds,
      pausePrice: v.pausePrice,
      maxPauses: v.maxPauses,
      // Option quotes are in the underlying, so the collar is not enforced (nor accepted) on option orders.
      maxPriceDeviation:
        order.instrument === 'Option' || v.maxPriceDeviationPct === null
          ? null
          : v.maxPriceDeviationPct / 100,
      leverage: order.instrument === 'Perp' ? v.leverage : null,
    };
    this.submitExecution(
      this._api.setOrderExecution(this._id, order.id, input),
      `Execution parameters of ${order.symbol} saved.`,
    );
  }

  public batchEmpty(): boolean {
    const v: BatchFormValue = this.batch.getRawValue();
    return v.pricing === null && v.waitSecondsBetweenOrders === null && v.keepAliveSeconds === null;
  }

  public applyBatch(): void {
    if (this.batchEmpty()) {
      return;
    }
    const v: BatchFormValue = this.batch.getRawValue();
    const input: ExecutionParametersInput = {};
    if (v.pricing !== null) {
      input.pricing = v.pricing;
    }
    if (v.waitSecondsBetweenOrders !== null) {
      input.waitSecondsBetweenOrders = v.waitSecondsBetweenOrders;
    }
    if (v.keepAliveSeconds !== null) {
      input.keepAliveSeconds = v.keepAliveSeconds;
    }
    this.submitExecution(
      this._api.setProposalExecution(this._id, input),
      'Execution parameters applied to every order.',
    );
  }

  private submitExecution(request: Observable<ProposalDetail>, done: string): void {
    const hadApprovals: boolean = (this.proposal()?.approvals.length ?? 0) > 0;
    this.busy.set('execution');
    request.subscribe({
      next: (proposal: ProposalDetail) => {
        this.busy.set(null);
        this.closeEditor();
        this.batch.reset();
        this.proposal.set(proposal);
        this.session.success(
          hadApprovals ? `${done} The approvals given before were withdrawn.` : done,
        );
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, 'Could not save the execution parameters.');
      },
    });
  }

  public sideColor(order: ProposalOrder): string {
    return order.side === 'Sell' ? 'var(--bad)' : 'var(--ok)';
  }

  public instrumentText(order: ProposalOrder): string {
    const venue: string = order.marketName ? ` · ${order.marketName}` : '';
    if (order.instrument === 'Option') {
      const expiry: string = order.expiry ? order.expiry.slice(0, 10) : '';
      return `Option · ${order.optionRight ?? ''} ${order.strike ?? ''} ${expiry}${venue}`.trim();
    }
    return `${order.instrument}${venue}`;
  }

  public checkState(check: PreTradeCheckResult): 'ok' | 'bad' | 'info' {
    return check.passed ? 'ok' : check.blocking ? 'bad' : 'info';
  }

  public async act(action: ProposalAction): Promise<void> {
    const options: Record<ProposalAction, { title: string; ok: string; message?: string }> = {
      approve: {
        title: 'Approve this proposal',
        ok: 'Approve',
        message: 'Orders are executed once the proposal is approved.',
      },
      reject: { title: 'Reject this proposal', ok: 'Reject' },
      cancel: {
        title: 'Cancel this proposal',
        ok: 'Cancel proposal',
        message: 'Orders that are not filled yet are cancelled.',
      },
    };
    const comment: string | null = await this._prompt.ask({
      title: options[action].title,
      message: options[action].message,
      label: 'Comment',
      okText: options[action].ok,
      danger: action !== 'approve',
      required: action === 'reject',
    });
    if (comment === null) {
      return;
    }
    this.busy.set(action);
    this._api.proposalAction(this._id, action, comment).subscribe({
      next: (proposal: ProposalDetail) => {
        this.busy.set(null);
        this.proposal.set(proposal);
      },
      error: (err: unknown) => {
        this.busy.set(null);
        this.session.fail(err, `Could not ${action} the proposal.`);
      },
    });
  }

  private load(): void {
    this._api.proposal(this._id).subscribe({
      next: (proposal: ProposalDetail) => {
        const first: boolean = this.proposal() === null;
        this.proposal.set(proposal);
        this.loading.set(false);
        if (first) {
          this._api.account(proposal.accountId).subscribe({
            next: (account: AccountDetail) => this.account.set(account),
            error: () => this.account.set(null),
          });
        }
      },
      error: (err: unknown) => {
        this.loading.set(false);
        if (this.session.isNotFound(err)) {
          this.notFound.set(true);
          return;
        }
        this.session.fail(err, 'Could not load the proposal.');
      },
    });
  }
}
