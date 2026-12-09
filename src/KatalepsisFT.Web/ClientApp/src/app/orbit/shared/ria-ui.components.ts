// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-ui.components.ts at commit 9847e4f.
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { NzTagModule } from 'ng-zorro-antd/tag';
import { DriftStatus } from '../models/ria.models';
import { driftPill } from './ria-format';

/** "Demo" tag carried by every demo firm, account and proposal. */
@Component({
  selector: 'app-ria-demo-tag',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NzTagModule],
  template: `<nz-tag nzColor="purple" data-testid="demo-tag">Demo</nz-tag>`,
})
export class RiaDemoTagComponent {}

/** Drift status pill: green in band, amber at the band edge, red out of band. */
@Component({
  selector: 'app-ria-drift-pill',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span [class]="'pill ' + style().cssClass" data-testid="drift-pill">{{
    label() ?? style().label
  }}</span>`,
  styles: [
    `
      .pill {
        display: inline-block;
        padding: 0 10px;
        border-radius: 999px;
        border: 1px solid;
        font-size: 12px;
        line-height: 20px;
        white-space: nowrap;
      }
      .ok {
        color: #237804;
        background: #f6ffed;
        border-color: #b7eb8f;
      }
      .edge {
        color: #ad6800;
        background: #fffbe6;
        border-color: #ffe58f;
      }
      .out {
        color: #a8071a;
        background: #fff1f0;
        border-color: #ffa39e;
      }
      .none {
        color: #595959;
        background: #fafafa;
        border-color: #d9d9d9;
      }
    `,
  ],
})
export class RiaDriftPillComponent {
  public readonly status = input.required<DriftStatus>();
  public readonly label = input<string | null>(null);
  protected readonly style = computed(() => driftPill(this.status()));
}

/** Weight drift of one holding line in percentage points, coloured like the pill. */
@Component({
  selector: 'app-ria-drift-value',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span [class]="cssClass()" data-testid="drift-value">{{ text() }}</span>`,
  styles: [
    `
      span {
        display: inline-block;
        min-width: 64px;
        padding: 1px 8px;
        border-radius: 4px;
        text-align: center;
        font-variant-numeric: tabular-nums;
      }
      .ok {
        color: #237804;
        background: #f6ffed;
      }
      .edge {
        color: #ad6800;
        background: #fffbe6;
      }
      .out {
        color: #a8071a;
        background: #fff1f0;
      }
      .none {
        color: #595959;
      }
    `,
  ],
})
export class RiaDriftValueComponent {
  public readonly driftPp = input.required<number | null>();
  public readonly status = input.required<DriftStatus>();

  protected readonly cssClass = computed<string>(() =>
    this.driftPp() === null ? 'none' : driftPill(this.status()).cssClass,
  );
  protected readonly text = computed<string>(() => {
    const value: number | null = this.driftPp();
    if (value === null) {
      return '—';
    }
    return `${value > 0 ? '+' : ''}${value.toFixed(1)} pp`;
  });
}
