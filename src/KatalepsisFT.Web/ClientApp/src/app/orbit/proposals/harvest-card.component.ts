// Written here, not copied from Katalepsis.
import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Coin } from '../../shared/coin';
import { RiaApiService } from '../api/ria-api.service';
import { HarvestOutcome } from '../models/ria.models';
import { dayOnly, signedUsd, usd } from '../shared/ria-format';
import { RiaCardComponent } from '../shared/ria-kit.components';

/** What a tax-loss harvest proposal sells to book losses, what it buys back, and the loss once it has run. */
@Component({
  selector: 'app-ria-harvest',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DecimalPipe, Coin, RiaCardComponent],
  styles: `
    .hv-figs {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      border-bottom: 1px solid var(--line);
    }
    .hv-fig {
      min-width: 0;
      padding: 14px 18px;
      border-right: 1px solid var(--line);
    }
    .hv-fig:last-child {
      border-right: 0;
    }
    .hv-fig .k {
      font-size: 12px;
      color: var(--muted);
    }
    .hv-fig .v {
      margin-top: 2px;
      font-size: 20px;
      font-weight: 650;
      white-space: nowrap;
      color: var(--ink);
    }
    .hv-fig .h {
      margin-top: 2px;
      font-size: 12px;
      color: var(--muted);
    }
    @media (max-width: 1300px) {
      .hv-figs {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
    }
    .hv-scroll {
      max-height: 340px;
      overflow: auto;
    }
    .hv-scroll td,
    .hv-scroll th {
      white-space: nowrap;
    }
    .hv-tag {
      margin-left: 6px;
      padding: 0 7px;
      border-radius: 999px;
      font-size: 11px;
      line-height: 18px;
      background: var(--kft-fill);
      color: var(--ink-2);
    }
  `,
  template: `
    @if (outcome(); as o) {
      <app-ria-card
        title="Harvest"
        sub="sells the lots at a loss, buys the same assets back"
        [flush]="true"
        testId="harvest-card"
      >
        <div class="hv-figs">
          <div class="hv-fig">
            <div class="k">{{ o.realised ? 'Realised loss' : 'Expected loss' }}</div>
            <div class="v neg">
              {{ o.realised ? usd(-o.realisedGainUsd) : usd(o.plan.expectedLossUsd) }}
            </div>
            @if (o.realised) {
              <div class="h">
                short {{ signed(o.shortTermUsd) }} · long {{ signed(o.longTermUsd) }}
              </div>
            } @else {
              <div class="h">booked when the sales fill</div>
            }
          </div>
          <div class="hv-fig">
            <div class="k">Estimated tax saved</div>
            <div class="v pos">{{ usd(o.plan.estimatedTaxSavingUsd) }}</div>
            <div class="h">against gains elsewhere</div>
          </div>
          <div class="hv-fig">
            <div class="k">Lots sold</div>
            <div class="v">{{ o.plan.lots.length }}</div>
            <div class="h">tax lots at a loss</div>
          </div>
          <div class="hv-fig">
            <div class="k">Bought back</div>
            @if (o.plan.notBoughtBack.length) {
              <div class="v" style="font-size: 14px; white-space: normal">
                Not bought back: {{ o.plan.notBoughtBack.join(', ') }}
              </div>
              <div class="h">excluded for this client</div>
            } @else {
              <div class="v">At once</div>
              @if (o.plan.buyBack && o.plan.buyBack.toLowerCase() !== 'at once') {
                <div class="h">{{ o.plan.buyBack }}</div>
              } @else {
                <div class="h">same assets, same time</div>
              }
            }
          </div>
        </div>
        @if (o.plan.lots.length) {
          <div class="hv-scroll">
            <table class="ria-rt dense" data-testid="harvest-lots">
              <thead>
                <tr>
                  <th>Asset</th>
                  <th>Acquired</th>
                  <th class="num">Quantity</th>
                  <th class="num">Cost / unit</th>
                  <th class="num">Price</th>
                  <th class="num">Loss</th>
                  <th>Term</th>
                </tr>
              </thead>
              <tbody>
                @for (lot of o.plan.lots; track lot.lotId) {
                  <tr>
                    <td>
                      <span class="ria-tok"><app-coin [symbol]="lot.asset" />{{ lot.asset }}</span>
                    </td>
                    <td>{{ day(lot.acquiredAt) }}</td>
                    <td class="num">{{ lot.quantity | number: '1.0-8' }}</td>
                    <td class="num">{{ unit(lot.costPerUnitUsd) }}</td>
                    <td class="num">{{ unit(lot.priceUsd) }}</td>
                    <td class="num neg">{{ usd(-lot.lossUsd) }}</td>
                    <td>{{ lot.longTerm ? 'Long term' : 'Short term' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      </app-ria-card>
    }
  `,
})
export class RiaHarvestComponent {
  public readonly proposalId = input.required<number>();
  /** The proposal's status: when it changes (approved, executed) the outcome is read again. */
  public readonly status = input<string>('');

  public readonly outcome = signal<HarvestOutcome | null>(null);
  public readonly usd: typeof usd = usd;
  public readonly signed: typeof signedUsd = signedUsd;
  public readonly day: typeof dayOnly = dayOnly;

  private readonly _api: RiaApiService = inject(RiaApiService);

  constructor() {
    effect(() => {
      this.status();
      this._api.harvestOutcome(this.proposalId()).subscribe({
        next: (o: HarvestOutcome) => this.outcome.set(o),
        // 404 means the proposal is not a harvest; anything else leaves the card out too.
        error: (err: unknown) => {
          if (!(err instanceof HttpErrorResponse) || err.status !== 404) {
            this.outcome.set(null);
          }
        },
      });
    });
  }

  public unit(price: number): string {
    return usd(price, price < 10 ? 4 : 2);
  }
}
