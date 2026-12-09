// Written here, not copied from Katalepsis.
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  OnInit,
  computed,
  inject,
  input,
  output,
  signal,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputNumberModule } from 'ng-zorro-antd/input-number';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzTagModule } from 'ng-zorro-antd/tag';
import { NzTooltipModule } from 'ng-zorro-antd/tooltip';
import { EMPTY, Subject, catchError, debounceTime, switchMap } from 'rxjs';
import { Coin } from '../../shared/coin';
import { RiaApiService } from '../api/ria-api.service';
import { DirectIndex, DirectIndexLine, DirectIndexRules, DriftStatus } from '../models/ria.models';
import { RiaCardComponent } from '../shared/ria-kit.components';
import { pct } from '../shared/ria-format';
import { RiaSessionService } from '../shared/ria-session.service';

interface CapRow {
  asset: string | null;
  percent: number | null;
}

interface Preset {
  label: string;
  tickers: string[];
}

const MAX_EXCLUSIONS = 40;

const PRESETS: Preset[] = [
  { label: 'Privacy coins', tickers: ['XMR', 'ZEC', 'DASH'] },
  {
    label: 'Exchange tokens',
    tickers: ['BNB', 'LEO', 'OKB', 'CRO', 'BGB', 'GT', 'KCS', 'WBT', 'HTX'],
  },
  { label: 'Meme coins', tickers: ['DOGE', 'SHIB', 'PEPE'] },
];

/**
 * The client's own version of an index model: the published weights next to the weights this account follows,
 * with the adviser's exclusions and caps. Customising previews every change before anything is stored.
 */
@Component({
  selector: 'app-ria-direct-index',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    FormsModule,
    NzButtonModule,
    NzIconModule,
    NzInputNumberModule,
    NzSelectModule,
    NzTagModule,
    NzTooltipModule,
    Coin,
    RiaCardComponent,
  ],
  styles: `
    .di-figs {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 0;
      border-bottom: 1px solid var(--line);
    }
    .di-fig {
      padding: 14px 18px;
      border-right: 1px solid var(--line);
      min-width: 0;
    }
    .di-fig:last-child {
      border-right: 0;
    }
    .di-fig .k {
      font-size: 12px;
      color: var(--muted);
    }
    .di-fig .v {
      margin-top: 2px;
      font-size: 22px;
      font-weight: 650;
      letter-spacing: -0.01em;
      color: var(--ink);
      white-space: nowrap;
    }
    .di-fig .v small {
      font-size: 12.5px;
      font-weight: 500;
      color: var(--muted);
      margin-left: 4px;
    }
    .di-fig .h {
      margin-top: 2px;
      font-size: 12px;
      color: var(--muted);
    }
    .di-fig .was {
      color: var(--warn);
    }
    .di-load-err {
      margin-bottom: 16px;
      font-size: 13px;
      color: var(--muted);
    }
    .di-note {
      padding: 10px 18px;
      font-size: 13px;
      color: var(--muted);
      border-bottom: 1px solid var(--line);
    }
    .di-note.act {
      display: flex;
      align-items: center;
      gap: 10px;
      color: var(--warn);
      background: var(--warn-bg);
    }
    .di-note.err {
      color: var(--bad);
    }
    .di-table {
      transition: opacity 0.15s;
    }
    .di-table.busy {
      opacity: 0.5;
    }
    .di-cell {
      display: grid;
      grid-template-columns: minmax(60px, 1fr) 52px;
      align-items: center;
      gap: 8px;
    }
    .di-cell .pct {
      text-align: right;
      font-variant-numeric: tabular-nums;
    }
    .di-bar {
      height: 6px;
      border-radius: 3px;
      background: var(--kft-fill);
      overflow: hidden;
    }
    .di-bar i {
      display: block;
      height: 100%;
      border-radius: 3px;
      transition: width 0.25s;
    }
    .di-bar.idx i {
      background: #98a2b3;
    }
    .di-bar.me i {
      background: var(--ria);
    }
    tr.out .nm {
      color: var(--muted);
      text-decoration: line-through;
    }
    .tag {
      display: inline-block;
      margin-left: 8px;
      padding: 0 8px;
      border-radius: 999px;
      font-size: 11.5px;
      font-weight: 500;
      line-height: 20px;
      vertical-align: middle;
      white-space: nowrap;
      background: var(--kft-fill);
      color: var(--ink-2);
    }
    .tag.cap {
      background: var(--info-bg);
      color: var(--info);
    }
    .tag.add {
      background: var(--ok-bg);
      color: var(--ok);
    }
    .di-edit {
      display: grid;
      grid-template-columns: minmax(0, 1.4fr) minmax(0, 1fr);
      gap: 24px;
      padding: 16px 18px;
      border-bottom: 1px solid var(--line);
      background: #fafbfc;
    }
    @media (max-width: 1300px) {
      .di-edit {
        grid-template-columns: minmax(0, 1fr);
      }
    }
    .di-edit h5 {
      margin: 0 0 8px;
      font-size: 12px;
      font-weight: 600;
      letter-spacing: 0.04em;
      text-transform: uppercase;
      color: var(--muted);
    }
    .di-edit nz-select {
      width: 100%;
    }
    .di-presets {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      margin-top: 8px;
    }
    .di-fixed {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: 4px;
      margin-top: 8px;
    }
    .di-fixed nz-tag {
      margin: 0;
    }
    .di-cap {
      display: flex;
      align-items: center;
      gap: 8px;
      margin-bottom: 8px;
    }
    .di-cap nz-select {
      width: 120px;
    }
    .di-cap nz-input-number {
      width: 90px;
    }
    .di-cap .unit {
      color: var(--muted);
      font-size: 13px;
    }
    .di-foot {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 8px;
      padding: 12px 18px;
      border-top: 1px solid var(--line);
    }
    .di-foot .grow {
      flex: 1;
    }
    @media (max-width: 1300px) {
      .di-figs {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
      .di-fig:nth-child(2) {
        border-right: 0;
      }
      .di-fig:nth-child(-n + 2) {
        border-bottom: 1px solid var(--line);
      }
    }
  `,
  template: `
    @if (loadError(); as message) {
      <div class="di-load-err" data-testid="di-load-error">Direct index: {{ message }}</div>
    }
    @if (view(); as di) {
      @if (di.applies) {
        <app-ria-card
          title="Direct index"
          [sub]="'This client\\'s own version of ' + di.modelName"
          [flush]="true"
          testId="direct-index-card"
        >
          @if (session.canWrite() && !editing()) {
            <button nz-button nzSize="small" extra data-testid="di-customise" (click)="startEdit()">
              Customise
            </button>
          }

          <div class="di-figs" data-testid="di-figures">
            <div class="di-fig">
              <div class="k">Holdings</div>
              <div class="v">
                {{ di.clientHoldings }}
                @if (di.clientHoldings !== di.indexHoldings) {
                  <small>· index {{ di.indexHoldings }}</small>
                }
              </div>
              <div class="h">assets this client owns</div>
            </div>
            <div class="di-fig">
              <div class="k">Excluded</div>
              <div class="v">{{ excludedCount() || 'None' }}</div>
              <div class="h">left out of the index</div>
            </div>
            <div class="di-fig">
              <div class="k">Active share</div>
              <div class="v">{{ pct(di.activeShare, 1) }}</div>
              <div class="h">share of the account that differs from the index</div>
              @if (changedFromSaved() && saved(); as s) {
                <div class="h was">saved: {{ pct(s.activeShare, 1) }}</div>
              }
            </div>
            <div class="di-fig">
              <div class="k">Tracking error</div>
              <div class="v">{{ trackingText(di.trackingError) }}</div>
              <div class="h">expected, from the last 90 days</div>
              @if (changedFromSaved() && saved(); as s) {
                <div class="h was">saved: {{ trackingText(s.trackingError) }}</div>
              }
            </div>
          </div>

          @if (error(); as message) {
            <div class="di-note err" data-testid="di-error">{{ message }}</div>
          }
          @if (nudge()) {
            <div class="di-note act" data-testid="di-nudge">
              The holdings are now outside the band.
              <button
                nz-button
                nzSize="small"
                nzType="primary"
                [nzLoading]="proposing()"
                (click)="propose.emit()"
              >
                Generate a rebalance proposal
              </button>
            </div>
          }
          @if (!hasRules() && !editing()) {
            <div class="di-note">This account follows the index as published.</div>
          }

          @if (editing()) {
            <div class="di-edit" data-testid="di-edit">
              <div>
                <h5>Leave out</h5>
                <nz-select
                  nzMode="tags"
                  nzPlaceHolder="Type a ticker, for example XRP"
                  [nzTokenSeparators]="[',', ' ']"
                  [ngModel]="excluded()"
                  (ngModelChange)="setExcluded($event)"
                  data-testid="di-exclude"
                >
                  @for (asset of constituents(); track asset) {
                    <nz-option [nzValue]="asset" [nzLabel]="asset" />
                  }
                </nz-select>
                <div class="di-presets">
                  @for (preset of presets; track preset.label) {
                    <button nz-button nzSize="small" (click)="addPreset(preset)">
                      <span nz-icon nzType="plus"></span>{{ preset.label }}
                    </button>
                  }
                </div>
                @if (di.firmRestrictedAssets.length) {
                  <div class="di-fixed">
                    <span class="ria-muted small">Restricted by the firm:</span>
                    @for (asset of di.firmRestrictedAssets; track asset) {
                      <nz-tag nz-tooltip nzTooltipTitle="Restricted by the firm">{{
                        asset
                      }}</nz-tag>
                    }
                  </div>
                }
              </div>
              <div>
                <h5>Largest weight</h5>
                @for (row of caps(); track $index) {
                  <div class="di-cap">
                    <nz-select
                      nzShowSearch
                      nzPlaceHolder="Asset"
                      [ngModel]="row.asset"
                      (ngModelChange)="setCap($index, { asset: $event })"
                    >
                      @for (asset of capChoices(row.asset); track asset) {
                        <nz-option [nzValue]="asset" [nzLabel]="asset" />
                      }
                    </nz-select>
                    <nz-input-number
                      [nzMin]="1"
                      [nzMax]="100"
                      [nzStep]="1"
                      [ngModel]="row.percent"
                      (ngModelChange)="setCap($index, { percent: $event })"
                    />
                    <span class="unit">%</span>
                    <button
                      nz-button
                      nzSize="small"
                      nzType="text"
                      aria-label="Remove this limit"
                      (click)="removeCap($index)"
                    >
                      <span nz-icon nzType="close"></span>
                    </button>
                  </div>
                }
                <button nz-button nzSize="small" data-testid="di-add-cap" (click)="addCap()">
                  <span nz-icon nzType="plus"></span>Add a limit
                </button>
              </div>
            </div>
          }

          <div class="di-table" [class.busy]="loading()">
            <table class="ria-rt dense" data-testid="di-table">
              <thead>
                <tr>
                  <th>Asset</th>
                  <th style="width: 27%">Index</th>
                  <th style="width: 27%">This client</th>
                  <th class="num" style="width: 100px">Difference</th>
                </tr>
              </thead>
              <tbody>
                @for (line of di.lines; track line.asset) {
                  <tr [class.out]="line.excluded" [attr.data-testid]="'di-row-' + line.asset">
                    <td>
                      <span class="ria-tok"
                        ><app-coin [symbol]="line.asset" /><span class="nm">{{
                          line.asset
                        }}</span></span
                      >
                      @if (line.excluded) {
                        <span class="tag">{{
                          line.excludedByFirm ? 'Excluded by the firm' : 'Excluded'
                        }}</span>
                      } @else if (line.maxWeight !== null) {
                        <span class="tag cap">Max {{ pct(line.maxWeight, 0) }}</span>
                      } @else if (line.indexWeight === 0 && line.clientWeight > 0) {
                        <span class="tag add">Added</span>
                      }
                    </td>
                    <td>
                      <div class="di-cell">
                        <div class="di-bar idx">
                          <i [style.width.%]="barWidth(line.indexWeight)"></i>
                        </div>
                        <span class="pct ria-muted">{{ pct(line.indexWeight, 1) }}</span>
                      </div>
                    </td>
                    <td>
                      <div class="di-cell">
                        <div class="di-bar me">
                          <i [style.width.%]="barWidth(line.clientWeight)"></i>
                        </div>
                        <span class="pct">{{ pct(line.clientWeight, 1) }}</span>
                      </div>
                    </td>
                    <td class="num" [class.pos]="diff(line) > 0" [class.neg]="diff(line) < 0">
                      {{ diffText(line) }}
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>

          @if (editing()) {
            <div class="di-foot">
              <button
                nz-button
                nzType="primary"
                data-testid="di-save"
                [nzLoading]="saving()"
                [disabled]="saving() || loading() || !valid()"
                (click)="save()"
              >
                Save rules
              </button>
              <button nz-button [disabled]="saving()" (click)="cancel()">Cancel</button>
              <span class="grow"></span>
              <button
                nz-button
                nzType="link"
                [disabled]="saving() || (excluded().length === 0 && caps().length === 0)"
                (click)="clearAll()"
              >
                Clear all rules
              </button>
            </div>
          }
        </app-ria-card>
      }
    }
  `,
})
export class RiaDirectIndexComponent implements OnInit {
  public readonly accountId = input.required<number>();
  /** The account's drift status as the page last loaded it: after a save it tells whether a rebalance is due. */
  public readonly driftStatus = input<DriftStatus>('NoModel');
  public readonly proposing = input<boolean>(false);
  /** The rules were stored: the page reloads the account. */
  public readonly changed = output<void>();
  /** The adviser asked for a rebalance proposal. */
  public readonly propose = output<void>();

  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly pct: typeof pct = pct;
  public readonly presets: Preset[] = PRESETS;

  /** What the server has stored. */
  public readonly saved = signal<DirectIndex | null>(null);
  /** The index being drawn: the stored one, or the preview of the rules being edited. */
  public readonly view = signal<DirectIndex | null>(null);
  public readonly editing = signal<boolean>(false);
  public readonly loading = signal<boolean>(false);
  public readonly saving = signal<boolean>(false);
  public readonly error = signal<string | null>(null);
  /** The card could not be loaded: a quiet line, the rest of the page carries on. */
  public readonly loadError = signal<string | null>(null);
  public readonly excluded = signal<string[]>([]);
  public readonly caps = signal<CapRow[]>([]);
  private readonly _justSaved = signal<boolean>(false);

  /** The tickers the index is made of, for the pickers (the stored index, so choices do not move while editing). */
  public readonly constituents = computed<string[]>(() =>
    (this.saved()?.lines ?? [])
      .filter((l) => l.indexWeight > 0 && !l.excludedByFirm)
      .map((l) => l.asset),
  );
  public readonly excludedCount = computed<number>(
    () => (this.view()?.lines ?? []).filter((l) => l.excluded).length,
  );
  public readonly hasRules = computed<boolean>(() => {
    const di: DirectIndex | null = this.view();
    return !!di && (di.excludedAssets.length > 0 || Object.keys(di.maxWeights).length > 0);
  });
  public readonly changedFromSaved = computed<boolean>(() => {
    const s: DirectIndex | null = this.saved();
    const v: DirectIndex | null = this.view();
    return (
      this.editing() &&
      !!s &&
      !!v &&
      (s.activeShare !== v.activeShare || s.trackingError !== v.trackingError)
    );
  });
  public readonly valid = computed<boolean>(
    () =>
      this.caps().every(
        (c) =>
          (c.asset === null && c.percent === null) ||
          (c.asset !== null && c.percent !== null && c.percent >= 1 && c.percent <= 100),
      ) && this.excluded().length <= MAX_EXCLUSIONS,
  );
  /** After a save that left the account outside its band, offer the rebalance. */
  public readonly nudge = computed<boolean>(
    () => this._justSaved() && !this.editing() && this.driftStatus() === 'OutOfBand',
  );

  private readonly _scale = computed<number>(() =>
    Math.max(
      0.0001,
      ...(this.view()?.lines ?? []).map((l) => Math.max(l.indexWeight, l.clientWeight)),
    ),
  );

  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _destroyRef: DestroyRef = inject(DestroyRef);
  private readonly _edits: Subject<void> = new Subject<void>();

  ngOnInit(): void {
    this._api.directIndex(this.accountId()).subscribe({
      next: (di: DirectIndex) => {
        this.saved.set(di);
        this.view.set(di);
      },
      error: (err: unknown) => {
        this.loadError.set(this.session.messageOf(err, 'Could not load the direct index.'));
      },
    });
    this._edits
      .pipe(
        debounceTime(350),
        // switchMap drops the call still in flight when a newer edit arrives; a failure keeps the stream alive.
        switchMap(() => {
          this.loading.set(true);
          return this._api.previewDirectIndex(this.accountId(), this.rules()).pipe(
            catchError((err: unknown) => {
              this.loading.set(false);
              this.error.set(this.session.messageOf(err, 'Could not preview these rules.'));
              return EMPTY;
            }),
          );
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe((di: DirectIndex) => {
        this.loading.set(false);
        this.error.set(null);
        this.view.set(di);
      });
  }

  public startEdit(): void {
    const s: DirectIndex | null = this.saved();
    if (!s) {
      return;
    }
    this._justSaved.set(false);
    this.excluded.set([...s.excludedAssets]);
    this.caps.set(
      Object.entries(s.maxWeights).map(([asset, weight]) => ({
        asset,
        percent: Math.round(weight * 10000) / 100,
      })),
    );
    this.error.set(null);
    this.editing.set(true);
  }

  public cancel(): void {
    this.editing.set(false);
    this.error.set(null);
    this.loading.set(false);
    this.view.set(this.saved());
  }

  public clearAll(): void {
    this.excluded.set([]);
    this.caps.set([]);
    this._edits.next();
  }

  public setExcluded(values: string[]): void {
    const firm: string[] = this.view()?.firmRestrictedAssets ?? [];
    const clean: string[] = [
      ...new Set(
        values.map((v) => v.trim().toUpperCase()).filter((v) => v !== '' && !firm.includes(v)),
      ),
    ].slice(0, MAX_EXCLUSIONS);
    this.excluded.set(clean);
    this._edits.next();
  }

  public addPreset(preset: Preset): void {
    this.setExcluded([...this.excluded(), ...preset.tickers]);
  }

  public addCap(): void {
    this.caps.update((rows) => [...rows, { asset: null, percent: 20 }]);
  }

  public removeCap(index: number): void {
    this.caps.update((rows) => rows.filter((_, i) => i !== index));
    this._edits.next();
  }

  public setCap(index: number, change: Partial<CapRow>): void {
    this.caps.update((rows) => rows.map((row, i) => (i === index ? { ...row, ...change } : row)));
    this._edits.next();
  }

  /** The assets a limit row may name: the index constituents that are not left out, and the row's own asset. */
  public capChoices(current: string | null): string[] {
    const taken: Set<string> = new Set(this.caps().map((c) => c.asset ?? ''));
    return this.constituents().filter(
      (a) => a === current || (!this.excluded().includes(a) && !taken.has(a)),
    );
  }

  public save(): void {
    if (this.saving()) {
      return;
    }
    this.saving.set(true);
    this._api.saveDirectIndex(this.accountId(), this.rules()).subscribe({
      next: (di: DirectIndex) => {
        this.saving.set(false);
        this.saved.set(di);
        this.view.set(di);
        this.editing.set(false);
        this.error.set(null);
        this._justSaved.set(true);
        this.session.success('Rules saved. The account is now measured against its own index.');
        this.changed.emit();
      },
      error: (err: unknown) => {
        this.saving.set(false);
        this.error.set(this.session.messageOf(err, 'Could not save the rules.'));
      },
    });
  }

  public barWidth(weight: number): number {
    return Math.min(100, (weight / this._scale()) * 100);
  }

  public diff(line: DirectIndexLine): number {
    const points: number = (line.clientWeight - line.indexWeight) * 100;
    return Math.abs(points) < 0.05 ? 0 : points;
  }

  public diffText(line: DirectIndexLine): string {
    const points: number = this.diff(line);
    return points === 0 ? '—' : `${points > 0 ? '+' : ''}${points.toFixed(1)} pp`;
  }

  public trackingText(value: number | null): string {
    return value === null ? '—' : `${(value * 100).toFixed(1)}% a year`;
  }

  private rules(): DirectIndexRules {
    const maxWeights: Record<string, number> = {};
    for (const row of this.caps()) {
      if (row.asset && row.percent !== null && row.percent >= 1 && row.percent <= 100) {
        maxWeights[row.asset] = row.percent / 100;
      }
    }
    return { excludedAssets: this.excluded(), maxWeights };
  }
}
