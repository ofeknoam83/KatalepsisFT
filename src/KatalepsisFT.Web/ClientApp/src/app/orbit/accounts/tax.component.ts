// Written here, not copied from Katalepsis.
import { DecimalPipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  input,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzInputNumberModule } from 'ng-zorro-antd/input-number';
import { NzTooltipModule } from 'ng-zorro-antd/tooltip';
import { Coin } from '../../shared/coin';
import { RiaApiService } from '../api/ria-api.service';
import { ProposalGenerationResult, Tax, TaxAsset, TaxLot } from '../models/ria.models';
import { dayOnly, signedUsd, usd, usdCompact, words } from '../shared/ria-format';
import { RiaCardComponent } from '../shared/ria-kit.components';
import { RiaPromptService } from '../shared/ria-prompt.service';
import { RiaSessionService } from '../shared/ria-session.service';

/** A rate as a percentage without a trailing ".0" (0.37 is "37%", 0.238 is "23.8%"). */
function rate(value: number): string {
  return `${parseFloat((value * 100).toFixed(1))}%`;
}

/**
 * The tax picture of a taxable account: lots by asset, losses that can be harvested and what that saves,
 * realised gains, and the one button that builds the harvest proposal.
 */
@Component({
  selector: 'app-ria-tax',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    DecimalPipe,
    FormsModule,
    RouterLink,
    NzButtonModule,
    NzInputNumberModule,
    NzTooltipModule,
    Coin,
    RiaCardComponent,
  ],
  styles: `
    .tx-figs {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      border-bottom: 1px solid var(--line);
    }
    .tx-fig {
      min-width: 0;
      padding: 14px 18px;
      border-right: 1px solid var(--line);
    }
    .tx-fig:last-child {
      border-right: 0;
    }
    .tx-fig .k {
      font-size: 12px;
      color: var(--muted);
    }
    .tx-fig .v {
      margin-top: 2px;
      font-size: 22px;
      font-weight: 650;
      letter-spacing: -0.01em;
      white-space: nowrap;
      color: var(--ink);
    }
    .tx-fig .h {
      margin-top: 2px;
      font-size: 12px;
      color: var(--muted);
    }
    @media (max-width: 1300px) {
      .tx-figs {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
      .tx-fig:nth-child(2) {
        border-right: 0;
      }
      .tx-fig:nth-child(-n + 2) {
        border-bottom: 1px solid var(--line);
      }
    }
    .tx-bar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 10px;
      padding: 12px 18px;
      border-bottom: 1px solid var(--line);
      font-size: 13px;
      color: var(--muted);
    }
    .tx-bar .grow {
      flex: 1;
    }
    .tx-err {
      padding: 10px 18px;
      font-size: 13px;
      color: var(--bad);
      border-bottom: 1px solid var(--line);
    }
    .tx-quiet {
      padding: 16px 18px;
      font-size: 13.5px;
      color: var(--muted);
    }
    .chev {
      width: 22px;
      height: 22px;
      padding: 0;
      border: 0;
      border-radius: 6px;
      background: transparent;
      color: var(--muted);
      cursor: pointer;
    }
    .chev:hover {
      background: var(--kft-fill);
    }
    .chev svg {
      transition: transform 0.15s;
    }
    .chev.open svg {
      transform: rotate(90deg);
    }
    tr.assetrow {
      cursor: pointer;
    }
    tr.lotsrow > td {
      padding: 0;
      background: #fafbfc;
    }
    table.lots {
      width: 100%;
      border-collapse: collapse;
      font-size: 12.5px;
    }
    table.lots th {
      padding: 6px 8px;
      font-size: 11px;
      font-weight: 500;
      letter-spacing: 0.04em;
      text-transform: uppercase;
      text-align: left;
      color: var(--muted);
      white-space: nowrap;
    }
    table.lots td {
      padding: 6px 8px;
      border-top: 1px solid var(--line);
      white-space: nowrap;
      color: var(--ink-2);
    }
    table.lots th.num,
    table.lots td.num {
      text-align: right;
    }
    table.lots th:first-child,
    table.lots td:first-child {
      padding-left: 48px;
    }
    table.lots th:last-child,
    table.lots td:last-child {
      padding-right: 14px;
    }
    .tag {
      display: inline-block;
      margin-left: 6px;
      padding: 0 7px;
      border-radius: 999px;
      font-size: 11px;
      font-weight: 500;
      line-height: 18px;
      background: var(--kft-fill);
      color: var(--ink-2);
    }
    .tag.harv {
      background: var(--ok-bg);
      color: var(--ok);
    }
    .tx-sec {
      display: flex;
      align-items: center;
      gap: 8px;
      width: 100%;
      padding: 12px 18px;
      border: 0;
      border-top: 1px solid var(--line);
      background: transparent;
      font: inherit;
      font-size: 13.5px;
      font-weight: 600;
      color: var(--ink);
      text-align: left;
      cursor: pointer;
    }
    .tx-set {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-end;
      gap: 16px;
      padding: 14px 18px;
      border-bottom: 1px solid var(--line);
      background: #fafbfc;
    }
    .tx-set label {
      display: block;
      margin-bottom: 4px;
      font-size: 12px;
      color: var(--muted);
    }
    .tx-set nz-input-number {
      width: 110px;
    }
    .tx-set .method {
      flex: 1 1 100%;
      font-size: 12.5px;
      color: var(--muted);
    }
    .tx-print {
      padding: 12px 18px;
      border-top: 1px solid var(--line);
      font-size: 11.5px;
      color: var(--muted);
    }
  `,
  template: `
    @if (loadError(); as message) {
      <div class="ria-muted small" style="margin-bottom: 16px" data-testid="tax-load-error">
        Tax: {{ message }}
      </div>
    }
    @if (tax(); as t) {
      <app-ria-card title="Tax" sub="" [flush]="true" testId="tax-card">
        <span extra class="ria-row">
          @if (t.taxable) {
            <button
              nz-button
              nzType="link"
              nzSize="small"
              data-testid="tax-settings"
              (click)="toggleSettings()"
            >
              Tax settings
            </button>
            @if (session.canWrite()) {
              <span nz-tooltip [nzTooltipTitle]="harvestBlocked()">
                <button
                  nz-button
                  nzType="primary"
                  data-testid="harvest-losses"
                  [nzLoading]="harvesting()"
                  [disabled]="harvestBlocked() !== null || harvesting()"
                  (click)="harvest()"
                >
                  Harvest losses
                </button>
              </span>
            }
          }
        </span>
        @if (!t.taxable) {
          <div class="tx-quiet" data-testid="tax-not-taxable">{{ t.notTaxableReason }}</div>
        } @else {
          <div class="tx-figs" data-testid="tax-figures">
            <div class="tx-fig">
              <div class="k">Unrealised gain / loss</div>
              <div class="v" [class.pos]="net() > 0" [class.neg]="net() < 0">
                {{ signed(net()) }}
              </div>
              <div class="h">
                value {{ compact(t.valueUsd) }} on a cost of {{ compact(t.costUsd) }}
              </div>
            </div>
            <div class="tx-fig">
              <div class="k">Losses available to harvest</div>
              <div class="v" [class.neg]="t.harvestableLossUsd > 0">
                {{ usd(t.harvestableLossUsd) }}
              </div>
              <div class="h">
                {{ harvestableLots() }} {{ harvestableLots() === 1 ? 'lot' : 'lots' }} at a loss of
                {{ usd(t.settings.harvestThresholdUsd) }} or more
              </div>
            </div>
            <div class="tx-fig">
              <div class="k">Estimated tax saved</div>
              <div class="v pos">{{ usd(t.estimatedTaxSavingUsd) }}</div>
              <div class="h">
                at {{ rate(t.settings.shortTermRate) }} short-term,
                {{ rate(t.settings.longTermRate) }} long-term
              </div>
            </div>
            <div class="tx-fig">
              <div class="k">Realised this year</div>
              <div
                class="v"
                [class.pos]="t.realisedThisYear.totalUsd > 0"
                [class.neg]="t.realisedThisYear.totalUsd < 0"
              >
                {{ signed(t.realisedThisYear.totalUsd) }}
              </div>
              <div class="h">
                short {{ signed(t.realisedThisYear.shortTermUsd) }} · long
                {{ signed(t.realisedThisYear.longTermUsd) }}
              </div>
            </div>
          </div>

          @if (error(); as message) {
            <div class="tx-err" data-testid="tax-error">{{ message }}</div>
          }

          @if (settingsOpen()) {
            <div class="tx-set" data-testid="tax-settings-form">
              <div>
                <label>Short-term rate</label>
                <nz-input-number [(ngModel)]="shortPercent" [nzMin]="0" [nzMax]="70" [nzStep]="1" />
                %
              </div>
              <div>
                <label>Long-term rate</label>
                <nz-input-number [(ngModel)]="longPercent" [nzMin]="0" [nzMax]="70" [nzStep]="1" />
                %
              </div>
              <div>
                <label>Harvest lots at a loss of at least</label>
                <nz-input-number [(ngModel)]="threshold" [nzMin]="0" [nzStep]="100" />
                USD
              </div>
              @if (session.canWrite()) {
                <button
                  nz-button
                  nzType="primary"
                  [nzLoading]="saving()"
                  [disabled]="saving() || !settingsValid()"
                  (click)="saveSettings()"
                >
                  Save
                </button>
              }
              <button nz-button (click)="settingsOpen.set(false)">Close</button>
              <div class="method">{{ methodText() }}</div>
            </div>
          }

          @if (t.assets.length) {
            <table class="ria-rt dense" data-testid="tax-assets">
              <thead>
                <tr>
                  <th style="width: 40px"></th>
                  <th>Asset</th>
                  <th class="num">Lots</th>
                  <th class="num">Cost</th>
                  <th class="num">Value</th>
                  <th class="num">Unrealised</th>
                  <th class="num">Available to harvest</th>
                </tr>
              </thead>
              <tbody>
                @for (a of t.assets; track a.asset) {
                  <tr
                    class="assetrow"
                    [attr.data-testid]="'tax-asset-' + a.asset"
                    (click)="toggle(a.asset)"
                  >
                    <td>
                      <button
                        type="button"
                        class="chev"
                        [class.open]="isOpen(a.asset)"
                        [attr.aria-expanded]="isOpen(a.asset)"
                        [attr.aria-label]="'Lots of ' + a.asset"
                      >
                        <svg
                          width="12"
                          height="12"
                          viewBox="0 0 12 12"
                          fill="none"
                          stroke="currentColor"
                          stroke-width="1.6"
                          stroke-linecap="round"
                          stroke-linejoin="round"
                        >
                          <path d="M4.500 2.500L8 6l-3.500 3.500" />
                        </svg>
                      </button>
                    </td>
                    <td>
                      <span class="ria-tok"><app-coin [symbol]="a.asset" />{{ a.asset }}</span>
                    </td>
                    <td class="num">{{ a.lots }}</td>
                    <td class="num">{{ usd(a.costUsd) }}</td>
                    <td class="num">{{ usd(a.valueUsd) }}</td>
                    <td
                      class="num"
                      [class.pos]="a.unrealisedGainUsd > 0"
                      [class.neg]="a.unrealisedGainUsd < 0"
                    >
                      {{ signed(a.unrealisedGainUsd) }}
                    </td>
                    <td class="num" [class.neg]="a.harvestableLossUsd > 0">
                      {{ a.harvestableLossUsd > 0 ? usd(a.harvestableLossUsd) : '—' }}
                    </td>
                  </tr>
                  @if (isOpen(a.asset)) {
                    <tr class="lotsrow">
                      <td colspan="7">
                        <table class="lots">
                          <thead>
                            <tr>
                              <th>Acquired</th>
                              <th>Held</th>
                              <th class="num">Quantity</th>
                              <th class="num">Cost / unit</th>
                              <th class="num">Price</th>
                              <th class="num">Cost</th>
                              <th class="num">Value</th>
                              <th class="num">Gain / loss</th>
                            </tr>
                          </thead>
                          <tbody>
                            @for (lot of lotsOf(a); track lot.id) {
                              <tr [attr.data-testid]="'tax-lot-' + lot.id">
                                <td>{{ day(lot.acquiredAt) }}</td>
                                <td>
                                  {{ lot.daysHeld }} d
                                  <span class="tag">{{
                                    lot.longTerm ? 'Long term' : 'Short term'
                                  }}</span>
                                </td>
                                <td class="num">{{ lot.quantity | number: '1.0-8' }}</td>
                                <td class="num">{{ unit(lot.costPerUnitUsd) }}</td>
                                <td class="num">{{ unit(lot.priceUsd) }}</td>
                                <td class="num">{{ usd(lot.costUsd) }}</td>
                                <td class="num">{{ usd(lot.valueUsd) }}</td>
                                <td
                                  class="num"
                                  [class.pos]="lot.gainUsd > 0"
                                  [class.neg]="lot.gainUsd < 0"
                                >
                                  {{ signed(lot.gainUsd) }} ({{
                                    lot.gainPct * 100 | number: '1.1-1'
                                  }}%)
                                  @if (lot.harvestable) {
                                    <span class="tag harv">Harvest</span>
                                  }
                                </td>
                              </tr>
                            }
                          </tbody>
                        </table>
                      </td>
                    </tr>
                  }
                }
              </tbody>
            </table>
          } @else {
            <div class="tx-quiet">No lots yet.</div>
          }

          @if (t.realised.length) {
            <button
              type="button"
              class="tx-sec"
              [attr.aria-expanded]="realisedOpen()"
              (click)="realisedOpen.set(!realisedOpen())"
            >
              <span class="chev" [class.open]="realisedOpen()">
                <svg
                  width="12"
                  height="12"
                  viewBox="0 0 12 12"
                  fill="none"
                  stroke="currentColor"
                  stroke-width="1.6"
                  stroke-linecap="round"
                  stroke-linejoin="round"
                >
                  <path d="M4.500 2.500L8 6l-3.500 3.500" />
                </svg>
              </span>
              Realised gains and losses
              <span class="ria-muted small">{{ t.realised.length }}</span>
            </button>
            @if (realisedOpen()) {
              <table class="ria-rt dense" data-testid="tax-realised">
                <thead>
                  <tr>
                    <th>Sold</th>
                    <th>Asset</th>
                    <th class="num">Quantity</th>
                    <th class="num">Proceeds</th>
                    <th class="num">Cost</th>
                    <th class="num">Gain / loss</th>
                    <th>Term</th>
                    <th></th>
                  </tr>
                </thead>
                <tbody>
                  @for (r of t.realised; track r.id) {
                    <tr>
                      <td>{{ day(r.disposedAt) }}</td>
                      <td>
                        <span class="ria-tok"><app-coin [symbol]="r.asset" />{{ r.asset }}</span>
                      </td>
                      <td class="num">{{ r.quantity | number: '1.0-8' }}</td>
                      <td class="num">{{ usd(r.proceedsUsd) }}</td>
                      <td class="num">{{ usd(r.costUsd) }}</td>
                      <td class="num" [class.pos]="r.gainUsd > 0" [class.neg]="r.gainUsd < 0">
                        {{ signed(r.gainUsd) }}
                      </td>
                      <td>{{ r.longTerm ? 'Long term' : 'Short term' }}</td>
                      <td class="act">
                        @if (r.proposalId !== null) {
                          <a [routerLink]="['/orbit/proposals', r.proposalId]"
                            >Proposal #{{ r.proposalId }}</a
                          >
                        }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          }

          <div class="tx-print">
            Estimates for planning, not tax advice. Losses save tax only against gains. Buying back
            at once relies on the wash-sale rule not covering directly held digital assets.
          </div>
        }
      </app-ria-card>
    }
  `,
})
export class RiaTaxComponent implements OnInit {
  public readonly accountId = input.required<number>();
  /** Proposals of this account still waiting for approval: a harvest is not offered on top of them. */
  public readonly openProposals = input<number>(0);

  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly usd: typeof usd = usd;
  public readonly signed: typeof signedUsd = signedUsd;
  public readonly compact: typeof usdCompact = usdCompact;
  public readonly rate: typeof rate = rate;
  public readonly day: typeof dayOnly = dayOnly;

  public readonly tax = signal<Tax | null>(null);
  public readonly loadError = signal<string | null>(null);
  public readonly error = signal<string | null>(null);
  public readonly harvesting = signal<boolean>(false);
  public readonly saving = signal<boolean>(false);
  public readonly settingsOpen = signal<boolean>(false);
  public readonly realisedOpen = signal<boolean>(false);
  private readonly _open = signal<ReadonlySet<string>>(new Set<string>());

  public shortPercent: number | null = null;
  public longPercent: number | null = null;
  public threshold: number | null = null;

  /** The API sends the profits and the losses apart: the net is profits less losses. */
  public readonly net = computed<number>(
    () => (this.tax()?.unrealisedGainUsd ?? 0) - (this.tax()?.unrealisedLossUsd ?? 0),
  );
  public readonly harvestableLots = computed<number>(
    () => (this.tax()?.lots ?? []).filter((l) => l.harvestable).length,
  );
  /** Why the harvest button is off, or null when it can be used. */
  public readonly harvestBlocked = computed<string | null>(() => {
    const t: Tax | null = this.tax();
    if (!t || t.harvestableLossUsd <= 0) {
      return 'There are no losses to harvest right now.';
    }
    return this.openProposals() > 0
      ? 'This account already has a proposal waiting for approval.'
      : null;
  });

  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _router: Router = inject(Router);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);

  ngOnInit(): void {
    this._api.tax(this.accountId()).subscribe({
      next: (t: Tax) => this.tax.set(t),
      error: (err: unknown) =>
        this.loadError.set(this.session.messageOf(err, 'could not be loaded.')),
    });
  }

  public isOpen(asset: string): boolean {
    return this._open().has(asset);
  }

  public toggle(asset: string): void {
    this._open.update((open) => {
      const next: Set<string> = new Set(open);
      if (!next.delete(asset)) {
        next.add(asset);
      }
      return next;
    });
  }

  public lotsOf(asset: TaxAsset): TaxLot[] {
    return (this.tax()?.lots ?? []).filter((l) => l.asset === asset.asset);
  }

  public unit(price: number): string {
    return usd(price, price < 10 ? 4 : 2);
  }

  public methodText(): string {
    const method: string = this.tax()?.settings.lotMethod ?? '';
    return /highest/i.test(words(method)) || /hifo/i.test(method)
      ? 'Lots are sold highest cost first.'
      : `Lot method: ${words(method).toLowerCase()}.`;
  }

  public toggleSettings(): void {
    const t: Tax | null = this.tax();
    if (!t) {
      return;
    }
    this.shortPercent = parseFloat((t.settings.shortTermRate * 100).toFixed(2));
    this.longPercent = parseFloat((t.settings.longTermRate * 100).toFixed(2));
    this.threshold = t.settings.harvestThresholdUsd;
    this.settingsOpen.update((open) => !open);
  }

  public settingsValid(): boolean {
    const inRange = (v: number | null): boolean => v !== null && v >= 0 && v <= 70;
    return (
      inRange(this.shortPercent) &&
      inRange(this.longPercent) &&
      this.threshold !== null &&
      this.threshold >= 0
    );
  }

  public saveSettings(): void {
    if (!this.settingsValid() || this.saving()) {
      return;
    }
    this.saving.set(true);
    this._api
      .saveTaxSettings(this.accountId(), {
        shortTermRate: (this.shortPercent ?? 0) / 100,
        longTermRate: (this.longPercent ?? 0) / 100,
        harvestThresholdUsd: this.threshold ?? 0,
      })
      .subscribe({
        next: (t: Tax) => {
          this.saving.set(false);
          this.tax.set(t);
          this.error.set(null);
          this.settingsOpen.set(false);
          this.session.success('Tax settings saved.');
        },
        error: (err: unknown) => {
          this.saving.set(false);
          this.error.set(this.session.messageOf(err, 'Could not save the tax settings.'));
        },
      });
  }

  public async harvest(): Promise<void> {
    const lots: number = this.harvestableLots();
    const confirmed: string | null = await this._prompt.ask({
      title: 'Harvest losses',
      message: `Build a proposal that sells the ${lots} ${lots === 1 ? 'lot' : 'lots'} at a loss and buys the same assets back at once? It waits for approval before anything trades.`,
      okText: 'Build the proposal',
      confirmOnly: true,
    });
    if (confirmed === null) {
      return;
    }
    this.harvesting.set(true);
    this.error.set(null);
    this._api.harvest(this.accountId()).subscribe({
      next: (result: ProposalGenerationResult) => {
        this.harvesting.set(false);
        if (result.success && result.proposalId !== null) {
          void this._router.navigate(['/orbit/proposals', result.proposalId]);
        } else {
          this.error.set(result.error ?? 'No harvest proposal could be built.');
        }
      },
      error: (err: unknown) => {
        this.harvesting.set(false);
        this.error.set(this.session.messageOf(err, 'Could not build the harvest proposal.'));
      },
    });
  }
}
