// Copied from Katalepsis Rest/ClientApp/src/app/ria/library/model-library.component.ts at commit 9847e4f.
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { RouterModule } from '@angular/router';
import { NzCardModule } from 'ng-zorro-antd/card';
import { NzEmptyModule } from 'ng-zorro-antd/empty';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { NzTagModule } from 'ng-zorro-antd/tag';
import { RiaApiService } from '../api/ria-api.service';
import { ModelKind, ModelSummary } from '../models/ria.models';
import {
  MODEL_KINDS,
  MODEL_KIND_LABELS,
  pct,
  versionStatusColor,
  words,
} from '../shared/ria-format';
import { RiaSparklineComponent } from '../../shared/ria-chart.component';
import { RiaSessionService } from '../shared/ria-session.service';

type KindFilter = ModelKind | 'All';

interface KindGroup {
  kind: ModelKind;
  models: ModelSummary[];
}

/** One line per kind, shown above its group so the library reads as a menu of approaches. */
const KIND_BLURBS: Record<ModelKind, string> = {
  Static: 'Fixed target weights, rebalanced on a calendar or when a holding leaves its band.',
  Threshold: 'Fixed weights, traded only when a holding drifts beyond its band.',
  RuleBased: 'Weights recomputed from market data: volatility, trend, momentum and risk.',
  Index: 'Rules-based baskets from the market-cap ranking, reconstituted on a schedule.',
  SpotPerp: 'Spot holdings plus a perpetual-futures sleeve for hedging or funding yield.',
  Options: 'Spot holdings plus a covered option sleeve: income, collars, buffers and tail hedges.',
};

/** Accent per kind (the same hues as the kind tags elsewhere in the module). */
const KIND_ACCENTS: Record<ModelKind, string> = {
  Static: '#1677ff',
  Threshold: '#2f54eb',
  RuleBased: '#722ed1',
  Index: '#d48806',
  SpotPerp: '#08979c',
  Options: '#c41d7f',
};

/** Model library: models grouped by kind, with search, requirements, accounts following and the latest backtest. */
@Component({
  selector: 'app-ria-model-library',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    RouterModule,
    NzCardModule,
    NzEmptyModule,
    NzIconModule,
    NzInputModule,
    NzSkeletonModule,
    NzTagModule,
    RiaSparklineComponent,
  ],
  template: `
    <div data-testid="model-library">
      <div class="ria-head">
        <div>
          <h3>Model library</h3>
          <div class="muted small subtitle">
            {{ models().length }} models · {{ followed() }} followed by accounts ·
            {{ backtested() }} with a backtest
          </div>
        </div>
        <nz-input-group nzPrefixIcon="search" class="search">
          <input
            nz-input
            placeholder="Search models"
            data-testid="model-search"
            [value]="query()"
            (input)="onSearch($event)"
          />
        </nz-input-group>
      </div>

      <div
        class="kind-filter ria-section"
        role="group"
        aria-label="Filter by model kind"
        data-testid="kind-filter"
      >
        <button
          type="button"
          class="kind-chip"
          [class.active]="filter() === 'All'"
          data-testid="kind-All"
          (click)="filter.set('All')"
        >
          All <span class="count">{{ models().length }}</span>
        </button>
        @for (kind of kinds; track kind) {
          @if (count(kind) > 0) {
            <button
              type="button"
              class="kind-chip"
              [class.active]="filter() === kind"
              [style.--accent]="accents[kind]"
              [attr.data-testid]="'kind-' + kind"
              (click)="filter.set(kind)"
            >
              <span class="dot"></span>{{ kindLabels[kind] }}
              <span class="count">{{ count(kind) }}</span>
            </button>
          }
        }
      </div>

      @if (loading()) {
        <div class="model-grid">
          @for (i of [1, 2, 3, 4, 5, 6]; track i) {
            <nz-card><nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 4 }" /></nz-card>
          }
        </div>
      } @else {
        @for (group of groups(); track group.kind) {
          <section
            class="kind-group"
            [style.--accent]="accents[group.kind]"
            [attr.data-testid]="'group-' + group.kind"
          >
            <div class="group-head">
              <h4>
                <span class="dot"></span>{{ kindLabels[group.kind] }}
                <span class="muted count">{{ group.models.length }}</span>
              </h4>
              <span class="muted small">{{ blurbs[group.kind] }}</span>
            </div>
            <div class="model-grid">
              @for (model of group.models; track model.id) {
                <a
                  class="model-card"
                  [routerLink]="['/orbit/models', model.id]"
                  [attr.data-testid]="'model-card-' + model.code"
                >
                  <div class="mc-top">
                    <span class="mc-name">{{ model.name }}</span>
                    <span class="mc-version">{{
                      model.currentVersion ? 'v' + model.currentVersion : 'no approved version'
                    }}</span>
                  </div>
                  <p class="mc-desc">{{ model.description }}</p>

                  <div class="mc-chips">
                    @if (model.requiresDerivatives) {
                      <span class="chip">Needs perps</span>
                    }
                    @if (model.requiresOptions) {
                      <span class="chip">Needs options</span>
                    }
                    @if (!model.requiresDerivatives && !model.requiresOptions) {
                      <span class="chip">Spot only</span>
                    }
                    @if (model.status !== 'Approved') {
                      <nz-tag [nzColor]="statusColor(model.status)">{{
                        words(model.status)
                      }}</nz-tag>
                    }
                    @if (model.latestBacktest?.isApproximate) {
                      <nz-tag nzColor="gold">Approximate</nz-tag>
                    }
                  </div>

                  @if (model.latestBacktest; as bt) {
                    <div class="mc-perf">
                      <app-ria-sparkline [values]="model.sparkline" />
                      <div class="metrics">
                        <div>
                          <div class="label">CAGR*</div>
                          <div class="value" [class.pos]="bt.cagr > 0" [class.neg]="bt.cagr < 0">
                            {{ pct(bt.cagr) }}
                          </div>
                        </div>
                        <div>
                          <div class="label">Volatility*</div>
                          <div class="value">{{ pct(bt.volatility) }}</div>
                        </div>
                        <div>
                          <div class="label">Max drawdown*</div>
                          <div class="value neg">
                            {{ pct(bt.maxDrawdown) }}
                          </div>
                        </div>
                      </div>
                    </div>
                  } @else {
                    <div class="mc-perf empty">
                      <span nz-icon nzType="line-chart"></span>
                      Not backtested yet
                    </div>
                  }

                  <div class="mc-foot">
                    <span class="muted small">
                      <span nz-icon nzType="team"></span>
                      @if (model.accountsFollowing > 0) {
                        {{ model.accountsFollowing }}
                        {{ model.accountsFollowing === 1 ? 'account' : 'accounts' }}
                      } @else {
                        No accounts yet
                      }
                    </span>
                    <span class="mc-open">Open <span nz-icon nzType="right"></span></span>
                  </div>
                </a>
              }
            </div>
          </section>
        } @empty {
          <nz-empty
            [nzNotFoundContent]="
              models().length === 0
                ? 'No models yet. An Admin can add the catalogue with Sync catalogue on the overview.'
                : 'No models match the filter.'
            "
          />
        }
        <p class="muted small footnote">
          * Hypothetical performance from a backtest, net of modelled costs. Not a record of actual
          trading.
        </p>
      }
    </div>
  `,
  styles: [
    `
      .subtitle {
        margin-top: 2px;
      }
      .search {
        width: 280px;
        max-width: 100%;
      }
      .kind-filter {
        display: flex;
        flex-wrap: wrap;
        gap: 8px;
      }
      .kind-chip {
        --accent: #1b7a3a;
        display: inline-flex;
        align-items: center;
        gap: 6px;
        padding: 4px 12px;
        border: 1px solid #d9d9d9;
        border-radius: 999px;
        background: #fff;
        font: inherit;
        cursor: pointer;
        transition:
          border-color 0.15s,
          background 0.15s;
      }
      .kind-chip:hover {
        border-color: var(--accent);
      }
      .kind-chip.active {
        border-color: var(--accent);
        background: color-mix(in srgb, var(--accent) 10%, #fff);
        font-weight: 500;
      }
      .kind-chip .count {
        opacity: 0.6;
        font-variant-numeric: tabular-nums;
      }
      .dot {
        display: inline-block;
        width: 8px;
        height: 8px;
        border-radius: 50%;
        background: var(--accent);
      }
      .kind-group {
        margin-bottom: 28px;
      }
      .group-head {
        display: flex;
        flex-wrap: wrap;
        align-items: baseline;
        gap: 4px 12px;
        margin-bottom: 12px;
      }
      .group-head h4 {
        display: flex;
        align-items: center;
        gap: 8px;
        margin: 0;
        font-size: 16px;
      }
      .group-head .count {
        font-weight: 400;
        font-size: 13px;
      }
      .model-grid {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(300px, 1fr));
        gap: 16px;
      }
      .model-card {
        display: flex;
        flex-direction: column;
        gap: 10px;
        padding: 16px 16px 12px;
        border: 1px solid #ececec;
        border-top: 3px solid var(--accent);
        border-radius: 10px;
        background: #fff;
        color: inherit;
        transition:
          box-shadow 0.15s,
          transform 0.15s;
      }
      .model-card:hover {
        box-shadow: 0 6px 18px rgb(0 0 0 / 8%);
        transform: translateY(-1px);
        color: inherit;
      }
      .mc-top {
        display: flex;
        align-items: baseline;
        justify-content: space-between;
        gap: 8px;
      }
      .mc-name {
        font-size: 16px;
        font-weight: 600;
        color: #1b7a3a;
      }
      .mc-version {
        font-size: 12px;
        opacity: 0.6;
      }
      .mc-desc {
        display: -webkit-box;
        margin: 0;
        min-height: 40px;
        overflow: hidden;
        font-size: 13px;
        line-height: 20px;
        opacity: 0.75;
        -webkit-line-clamp: 2;
        -webkit-box-orient: vertical;
      }
      .mc-chips {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 6px;
      }
      .chip {
        padding: 1px 8px;
        border-radius: 999px;
        background: #f5f5f5;
        font-size: 12px;
      }
      .mc-perf {
        padding: 10px 12px;
        border-radius: 8px;
        background: #fafafa;
      }
      .mc-perf.empty {
        display: flex;
        align-items: center;
        gap: 8px;
        min-height: 52px;
        font-size: 13px;
        opacity: 0.6;
      }
      .metrics {
        display: grid;
        grid-template-columns: repeat(3, 1fr);
        gap: 8px;
        margin-top: 6px;
      }
      .metrics .label {
        font-size: 11px;
        opacity: 0.6;
      }
      .metrics .value {
        font-weight: 500;
        font-variant-numeric: tabular-nums;
      }
      .pos {
        color: #389e0d;
      }
      .neg {
        color: #cf1322;
      }
      .mc-foot {
        display: flex;
        align-items: center;
        justify-content: space-between;
        margin-top: auto;
        padding-top: 8px;
        border-top: 1px solid #f0f0f0;
      }
      .mc-open {
        font-size: 13px;
        color: #1b7a3a;
      }
      .footnote {
        margin-top: 8px;
      }
      .muted {
        opacity: 0.7;
      }
      .small {
        font-size: 12px;
      }
    `,
  ],
})
export class ModelLibraryComponent implements OnInit {
  public readonly kinds: ModelKind[] = MODEL_KINDS;
  public readonly kindLabels: typeof MODEL_KIND_LABELS = MODEL_KIND_LABELS;
  public readonly blurbs: Record<ModelKind, string> = KIND_BLURBS;
  public readonly accents: Record<ModelKind, string> = KIND_ACCENTS;
  public readonly pct: typeof pct = pct;
  public readonly words: typeof words = words;
  public readonly statusColor: typeof versionStatusColor = versionStatusColor;

  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly models = signal<ModelSummary[]>([]);
  public readonly loading = signal<boolean>(true);
  public readonly filter = signal<KindFilter>('All');
  public readonly query = signal<string>('');

  public readonly followed = computed<number>(
    () => this.models().filter((m) => m.accountsFollowing > 0).length,
  );
  public readonly backtested = computed<number>(
    () => this.models().filter((m) => !!m.latestBacktest).length,
  );

  /** Kind groups in catalogue order, after the kind filter and the search; empty groups are left out. */
  public readonly groups = computed<KindGroup[]>(() => {
    const query: string = this.query().trim().toLowerCase();
    const matches: (m: ModelSummary) => boolean = (m: ModelSummary): boolean =>
      !query || `${m.name} ${m.code} ${m.description}`.toLowerCase().includes(query);
    return this.kinds
      .filter((kind) => this.filter() === 'All' || this.filter() === kind)
      .map((kind) => ({
        kind,
        models: this.models().filter((m) => m.kind === kind && matches(m)),
      }))
      .filter((group) => group.models.length > 0);
  });

  private readonly _api: RiaApiService = inject(RiaApiService);

  ngOnInit(): void {
    this._api.models().subscribe({
      next: (models: ModelSummary[]) => {
        this.models.set(models);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        this.session.fail(err, 'Could not load the model library.');
      },
    });
  }

  public count(kind: ModelKind): number {
    return this.models().filter((m) => m.kind === kind).length;
  }

  public onSearch(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
  }
}
