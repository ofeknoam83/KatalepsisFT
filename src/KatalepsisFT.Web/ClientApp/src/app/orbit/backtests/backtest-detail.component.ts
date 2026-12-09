// Copied from Katalepsis Rest/ClientApp/src/app/ria/backtests/backtest-detail.component.ts at commit 9847e4f.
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
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { interval } from 'rxjs';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzEmptyModule } from 'ng-zorro-antd/empty';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { NzSpinModule } from 'ng-zorro-antd/spin';
import { RiaApiService } from '../api/ria-api.service';
import {
  BacktestDetail,
  BacktestMetrics,
  BacktestRequest,
  BacktestSeriesSet,
} from '../models/ria.models';
import { dateTime, num, pct, pp, usd } from '../shared/ria-format';
import { RiaChartComponent, RiaChartSeries } from '../../shared/ria-chart.component';
import {
  RiaBannerComponent,
  RiaCardComponent,
  RiaEmptyComponent,
  RiaKpiComponent,
  RiaPageHeadComponent,
  RiaPillComponent,
  RiaStatusComponent,
} from '../shared/ria-kit.components';
import { RiaSessionService } from '../shared/ria-session.service';

interface MetricRow {
  name: string;
  role: 'Model' | 'Benchmark';
  metrics: BacktestMetrics;
  color: string;
  dash: boolean;
}

const COLORS: string[] = ['#1b7a3a', '#f7931a', '#8c8c8c', '#1677ff', '#722ed1', '#eb2f96'];

/** Growth of 1 unit: every series starts at 1.0 whatever unit the engine returns. */
function rebase(values: number[]): (number | null)[] {
  const first: number | undefined = values.find((v) => Number.isFinite(v) && v !== 0);
  return values.map((v) => (first && Number.isFinite(v) ? v / first : null));
}

/** Drawdowns are fractions (-0.36); an engine that sends percent points (-36) is converted. */
function asFraction(values: number[]): (number | null)[] {
  const percent: boolean = values.some((v) => v < -1.5);
  return values.map((v) => (Number.isFinite(v) ? (percent ? v / 100 : v) : null));
}

/** One backtest run: KPIs against the first benchmark, equity (log scale) and drawdown charts, the metrics table, notes. */
@Component({
  selector: 'app-ria-backtest-detail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    RouterModule,
    NzButtonModule,
    NzEmptyModule,
    NzIconModule,
    NzSkeletonModule,
    NzSpinModule,
    RiaBannerComponent,
    RiaCardComponent,
    RiaChartComponent,
    RiaEmptyComponent,
    RiaKpiComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
  ],
  template: `
    <div data-testid="backtest-detail">
      @if (loading()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 10 }" />
      } @else if (notFound()) {
        <nz-empty nzNotFoundContent="This backtest does not exist." />
      } @else if (run(); as bt) {
        <app-ria-page-head [title]="'Backtest #' + bt.id">
          <ng-container eyebrow>
            <a [routerLink]="['/orbit/models']">Models</a>
            @if (bt.modelId) {
              <span class="sep">/</span>
              <a [routerLink]="['/orbit/models', bt.modelId]">{{ bt.modelName }}</a>
            }
          </ng-container>
          <ng-container pills>
            <app-ria-status of="backtest" [value]="bt.status" testId="backtest-status" />
            @if (bt.isApproximate) {
              <app-ria-pill kind="warn">Approximate</app-ria-pill>
            }
            @if (bt.engineVersion) {
              <app-ria-pill kind="outline">engine {{ bt.engineVersion }}</app-ria-pill>
            }
          </ng-container>
          <ng-container meta>
            @if (period(); as p) {
              <span>Period {{ p }}</span>
            }
            @if (bt.request?.initialNavUsd) {
              <span>Initial NAV {{ usd(bt.request!.initialNavUsd!, 0) }}</span>
            }
            @if (bt.version) {
              <span>Version v{{ bt.version }}</span>
            }
            <span>{{
              bt.finishedAt
                ? 'Run by worker ' + dateTime(bt.finishedAt)
                : 'Queued ' + dateTime(bt.createdAt)
            }}</span>
          </ng-container>
          <ng-container actions>
            @if (bt.modelId && session.canWrite()) {
              <a
                nz-button
                nzType="primary"
                data-testid="rerun"
                [routerLink]="['/orbit/models', bt.modelId]"
                ><span nz-icon nzType="reload"></span>Re-run</a
              >
            }
          </ng-container>
        </app-ria-page-head>

        @if (bt.isApproximate) {
          <app-ria-banner
            kind="warn"
            title="Approximate result"
            desc="Some inputs were approximated (for example market-cap history for index models or funding data). Read the numbers as indicative only."
            testId="approximate-banner"
          />
        }
        <app-ria-banner
          kind="info"
          title="Hypothetical performance"
          desc="Simulated results net of modelled costs, not actual trading. Past simulated performance does not predict future results."
        />

        @if (bt.status === 'Queued' || bt.status === 'Running') {
          <app-ria-card testId="backtest-running">
            <div class="ria-row">
              <nz-spin nzSimple />
              <span>
                {{
                  bt.status === 'Queued'
                    ? 'Waiting for a worker to pick up this run.'
                    : 'Running the backtest.'
                }}
                This page refreshes by itself.
              </span>
            </div>
          </app-ria-card>
        } @else if (bt.status === 'Failed') {
          <app-ria-banner
            kind="bad"
            title="The backtest failed"
            [desc]="bt.error ?? 'No error was recorded.'"
            testId="failed-banner"
          />
        } @else if (bt.metrics; as metrics) {
          <div class="ria-kpis">
            <app-ria-kpi
              testId="kpi-cagr"
              label="CAGR*"
              [value]="pct(metrics.cagr, 1)"
              [tone]="metrics.cagr >= 0 ? 'good' : 'bad'"
              [accent]="true"
              [hint]="'Total return ' + pct(metrics.totalReturn, 1)"
            />
            <app-ria-kpi
              testId="kpi-vol"
              label="Volatility*"
              [value]="pct(metrics.volatility, 1)"
              hint="annualised, daily returns"
            />
            <app-ria-kpi
              testId="kpi-sharpe"
              label="Sharpe*"
              [value]="num(metrics.sharpe)"
              [hint]="'Sortino ' + num(metrics.sortino)"
            />
            <app-ria-kpi
              testId="kpi-dd"
              label="Max drawdown*"
              [value]="pct(metrics.maxDrawdown, 1)"
              tone="bad"
              [accent]="true"
              [hint]="'Calmar ' + num(metrics.calmar)"
            />
            <app-ria-kpi
              testId="kpi-turnover"
              label="Turnover"
              [value]="num(metrics.turnover) + '×'"
              [hint]="'Cost drag ' + pct(metrics.costDrag, 1)"
            />
            @if (benchmark(); as b) {
              <app-ria-kpi
                testId="kpi-vs"
                [label]="'vs ' + b.name"
                [value]="pp((metrics.cagr - b.metrics.cagr) * 100)"
                [tone]="metrics.cagr >= b.metrics.cagr ? 'good' : 'bad'"
                [hint]="'CAGR · ' + b.name + ' ' + pct(b.metrics.cagr, 1)"
              />
            }
          </div>

          <div class="ria-grid2 charts">
            <app-ria-card
              title="Equity, net of costs"
              sub="log scale · growth of 1"
              testId="equity-card"
            >
              @if (equityLabels().length) {
                <app-ria-chart
                  [labels]="equityLabels()"
                  [series]="equitySeries()"
                  yFormat="multiple"
                  [log]="true"
                  [height]="300"
                  ariaLabel="Equity curve of the model and benchmarks, log scale"
                  testId="equity-chart"
                />
              } @else {
                <app-ria-empty icon="line-chart">No equity series.</app-ria-empty>
              }
            </app-ria-card>
            <app-ria-card title="Drawdown" sub="from the previous peak" testId="drawdown-card">
              @if (drawdownLabels().length) {
                <app-ria-chart
                  [labels]="drawdownLabels()"
                  [series]="drawdownSeries()"
                  yFormat="percent"
                  [height]="300"
                  ariaLabel="Drawdown of the model and benchmarks"
                  testId="drawdown-chart"
                />
              } @else {
                <app-ria-empty icon="line-chart">No drawdown series.</app-ria-empty>
              }
            </app-ria-card>
          </div>

          <app-ria-card title="Model and benchmarks" [flush]="true" testId="metrics-table">
            <table class="ria-rt dense">
              <thead>
                <tr>
                  <th>Strategy</th>
                  <th>Role</th>
                  <th class="num">CAGR</th>
                  <th class="num">Volatility</th>
                  <th class="num">Sharpe</th>
                  <th class="num">Sortino</th>
                  <th class="num">Max DD</th>
                  <th class="num">Calmar</th>
                  <th class="num">Turnover</th>
                  <th class="num">Cost drag</th>
                  <th class="num">Total return</th>
                </tr>
              </thead>
              <tbody>
                @for (row of rows(); track row.name) {
                  <tr [class.hl]="row.role === 'Model'">
                    <td>
                      <span
                        class="sline"
                        [class.dashed]="row.dash"
                        [style.border-color]="row.color"
                      ></span
                      >{{ row.name }}
                    </td>
                    <td>
                      <app-ria-pill [kind]="row.role === 'Model' ? 'ok' : 'info'">{{
                        row.role
                      }}</app-ria-pill>
                    </td>
                    <td class="num">{{ pct(row.metrics.cagr, 1) }}</td>
                    <td class="num">{{ pct(row.metrics.volatility, 1) }}</td>
                    <td class="num">{{ num(row.metrics.sharpe) }}</td>
                    <td class="num">{{ num(row.metrics.sortino) }}</td>
                    <td class="num neg">
                      {{ pct(row.metrics.maxDrawdown, 1) }}
                    </td>
                    <td class="num">{{ num(row.metrics.calmar) }}</td>
                    <td class="num">{{ num(row.metrics.turnover) }}×</td>
                    <td class="num">{{ pct(row.metrics.costDrag, 1) }}</td>
                    <td class="num">{{ pct(row.metrics.totalReturn, 1) }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </app-ria-card>
        }

        @if (noteList().length) {
          <app-ria-card title="Notes" testId="backtest-notes">
            <ul class="notes">
              @for (note of noteList(); track $index) {
                <li>{{ note }}</li>
              }
            </ul>
          </app-ria-card>
        }
        <p class="ria-hint foot">
          * Hypothetical, net of modelled costs. Not a record of actual trading.
        </p>
      }
    </div>
  `,
  styles: [
    `
      .charts {
        margin-bottom: 16px;
      }
      .sline {
        display: inline-block;
        width: 18px;
        margin-right: 8px;
        border-top: 2px solid;
        vertical-align: middle;
      }
      .sline.dashed {
        border-top-style: dashed;
      }
      tr.hl td {
        background: rgba(27, 122, 58, 0.06);
        font-weight: 500;
        color: var(--ink);
      }
      tr.hl td:first-child {
        box-shadow: inset 3px 0 0 var(--ria);
      }
      .notes {
        margin: 0;
        padding-left: 18px;
        font-size: 13.5px;
        line-height: 1.9;
        color: var(--ink-2);
      }
      .foot {
        text-align: right;
      }
    `,
  ],
})
export class BacktestDetailComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly pct: typeof pct = pct;
  public readonly pp: typeof pp = pp;
  public readonly num: typeof num = num;
  public readonly usd: typeof usd = usd;
  public readonly dateTime: typeof dateTime = dateTime;

  public readonly run = signal<BacktestDetail | null>(null);
  public readonly loading = signal<boolean>(true);
  public readonly notFound = signal<boolean>(false);

  public readonly rows = computed<MetricRow[]>(() => {
    const run: BacktestDetail | null = this.run();
    if (!run?.metrics) {
      return [];
    }
    return [
      {
        name: run.modelName ?? 'Model',
        role: 'Model',
        metrics: run.metrics,
        color: COLORS[0],
        dash: false,
      },
      ...run.benchmarks.map((b, i): MetricRow => ({
        name: b.name,
        role: 'Benchmark',
        metrics: b.metrics,
        color: COLORS[(i + 1) % COLORS.length],
        dash: i === 0,
      })),
    ];
  });
  public readonly benchmark = computed<MetricRow | null>(
    () => this.rows().find((r) => r.role === 'Benchmark') ?? null,
  );
  public readonly equityLabels = computed<string[]>(() => this.run()?.equity?.dates ?? []);
  public readonly equitySeries = computed<RiaChartSeries[]>(() =>
    this.toSeries(this.run()?.equity ?? null, rebase),
  );
  public readonly drawdownLabels = computed<string[]>(() => this.run()?.drawdown?.dates ?? []);
  public readonly drawdownSeries = computed<RiaChartSeries[]>(() =>
    this.toSeries(this.run()?.drawdown ?? null, asFraction),
  );
  public readonly period = computed<string>(() => {
    const run: BacktestDetail | null = this.run();
    const req: Partial<BacktestRequest> | null = run?.request ?? null;
    const start: string | undefined = req?.start ?? run?.equity?.dates[0];
    const end: string | undefined = req?.end ?? run?.equity?.dates.at(-1);
    return start && end ? `${day(start)} → ${day(end)}` : '';
  });
  public readonly noteList = computed<string[]>(() => {
    const notes: string[] | string | null | undefined = this.run()?.notes;
    if (!notes) {
      return [];
    }
    return Array.isArray(notes) ? notes : [notes];
  });

  private readonly _route: ActivatedRoute = inject(ActivatedRoute);
  private readonly _router: Router = inject(Router);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _destroyRef: DestroyRef = inject(DestroyRef);
  private _id: number = 0;

  ngOnInit(): void {
    this._id = Number(this._route.snapshot.paramMap.get('id'));
    this.load();
    // poll while the run is queued or running; nothing is requested once it is finished
    interval(3000)
      .pipe(takeUntilDestroyed(this._destroyRef))
      .subscribe(() => {
        const status: string | undefined = this.run()?.status;
        if (status === 'Queued' || status === 'Running') {
          this.load();
        }
      });
  }

  private toSeries(
    set: BacktestSeriesSet | null,
    transform: (values: number[]) => (number | null)[],
  ): RiaChartSeries[] {
    return (set?.series ?? []).map((s, i): RiaChartSeries => ({
      label: s.name,
      data: transform(s.values),
      color: COLORS[i % COLORS.length],
      dash: i === 1 ? [5, 4] : undefined,
      width: i === 0 ? 2.2 : 1.4,
      fill: false,
    }));
  }

  private load(): void {
    this._api.backtest(this._id).subscribe({
      next: (run: BacktestDetail) => {
        this.run.set(run);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        if (this.session.isNotFound(err)) {
          this.notFound.set(true);
          return;
        }
        this.session.fail(err, 'Could not load the backtest.');
      },
    });
  }
}

/** MM-dd-yyyy of an ISO date. */
function day(iso: string): string {
  const [y, m, d]: string[] = iso.slice(0, 10).split('-');
  return d ? `${m}-${d}-${y}` : iso;
}
