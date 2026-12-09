// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-kit.components.ts at commit 9847e4f.
import { ChangeDetectionStrategy, Component, Type, computed, input } from '@angular/core';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { DriftStatus } from '../models/ria.models';
import { RiaSparklineComponent } from '../../shared/ria-chart.component';
import {
  PillKind,
  StatusOf,
  avatarColor,
  initials,
  pct,
  pp,
  statusPill,
  tokenColor,
} from './ria-format';

/**
 * Design kit of the RIA module (one look for every page): page head, KPI, pills, avatars, drift, weights,
 * checks, timeline, banner, key-value list, step rail, card. Styles live in ria-shell.component.scss under `.ria`.
 */

/** Page head: eyebrow (context line), title with pills, meta row, actions on the right. */
@Component({
  selector: 'app-ria-page-head',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="ria-phead" [attr.data-testid]="testId()">
      <div class="ria-phead-main">
        <div class="ria-eyebrow"><ng-content select="[eyebrow]" /></div>
        <h2 class="ria-ptitle">
          {{ title() }}
          <ng-content select="[pills]" />
        </h2>
        <div class="ria-pmeta"><ng-content select="[meta]" /></div>
      </div>
      <div class="ria-pacts"><ng-content select="[actions]" /></div>
    </div>
  `,
})
export class RiaPageHeadComponent {
  public readonly title = input.required<string>();
  public readonly testId = input<string>('page-head');
}

/** KPI card: label, big value with optional unit, sub-line, tone, left accent and an optional sparkline. */
@Component({
  selector: 'app-ria-kpi',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RiaSparklineComponent],
  template: `
    <div
      class="ria-kp"
      [class.ok]="tone() === 'good'"
      [class.warn]="tone() === 'warn'"
      [class.bad]="tone() === 'bad'"
      [class.accent]="accent()"
      [class.has-spark]="spark().length > 1"
      [attr.data-testid]="testId()"
    >
      <div class="kl">{{ label() }}</div>
      <div class="kv">
        {{ value() }}
        @if (unit()) {
          <span class="u">{{ unit() }}</span>
        }
      </div>
      @if (hint()) {
        <div class="ks">{{ hint() }}</div>
      }
      <div class="ks"><ng-content /></div>
      @if (spark().length > 1) {
        <div class="spark"><app-ria-sparkline [values]="spark()" /></div>
      }
    </div>
  `,
})
export class RiaKpiComponent {
  public readonly label = input.required<string>();
  public readonly value = input.required<string | number>();
  public readonly unit = input<string>('');
  public readonly hint = input<string>('');
  public readonly tone = input<'' | 'good' | 'warn' | 'bad'>('');
  public readonly accent = input<boolean>(false);
  public readonly spark = input<number[]>([]);
  public readonly testId = input<string>('ria-kpi');
}

/** Generic pill; `kind` picks the colour, `dot` adds the status dot. */
@Component({
  selector: 'app-ria-pill',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span
    class="ria-pill"
    [class]="'ria-pill ' + kind() + (large() ? ' lg' : '')"
    [attr.data-testid]="testId()"
  >
    @if (dot()) {
      <span class="d"></span>
    }
    <ng-content />
  </span>`,
})
export class RiaPillComponent {
  public readonly kind = input<PillKind>('neutral');
  public readonly dot = input<boolean>(false);
  public readonly large = input<boolean>(false);
  public readonly testId = input<string | null>(null);
}

/** Status pill for a known enum: `of` names the enum (mode, stage, proposal, version, kind, drift, order, backtest). */
@Component({
  selector: 'app-ria-status',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RiaPillComponent],
  template: `<app-ria-pill
    [kind]="pill().kind"
    [dot]="pill().dot"
    [large]="large()"
    [testId]="testId()"
    >{{ label() ?? pill().label }}</app-ria-pill
  >`,
})
export class RiaStatusComponent {
  public readonly of = input.required<StatusOf>();
  public readonly value = input.required<string>();
  public readonly label = input<string | null>(null);
  public readonly large = input<boolean>(false);
  public readonly testId = input<string | null>(null);
  protected readonly pill = computed(() => statusPill(this.of(), this.value()));
}

/** Initials avatar, colour derived from the name. */
@Component({
  selector: 'app-ria-avatar',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span
    class="ria-av"
    [class.sm]="size() === 'sm'"
    [class.lg]="size() === 'lg'"
    [class.round]="round()"
    [style.background]="color()"
    >{{ text() }}</span
  >`,
})
export class RiaAvatarComponent {
  public readonly name = input.required<string>();
  public readonly size = input<'sm' | 'md' | 'lg'>('md');
  public readonly round = input<boolean>(false);
  protected readonly text = computed<string>(() => initials(this.name()));
  protected readonly color = computed<string>(() => avatarColor(this.name()));
}

/** Avatar + name + sub-line, for table cells and cards. */
@Component({
  selector: 'app-ria-entity',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RiaAvatarComponent],
  template: `
    <div class="ria-ent">
      <app-ria-avatar [name]="name()" [size]="size()" [round]="round()" />
      <div class="ria-ent-text">
        <div class="en"><ng-content select="[name]" />{{ name() }}</div>
        <div class="es"><ng-content /></div>
      </div>
    </div>
  `,
})
export class RiaEntityComponent {
  public readonly name = input.required<string>();
  public readonly size = input<'sm' | 'md' | 'lg'>('md');
  public readonly round = input<boolean>(false);
}

const DRIFT_CLASS: Record<DriftStatus, string> = {
  InBand: 'in',
  AtEdge: 'edge',
  OutOfBand: 'out',
  NoModel: 'na',
};

/** Drift in percentage points: signed value plus a centred bar scaled to the band. */
@Component({
  selector: 'app-ria-drift',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <span class="ria-dr" [class]="'ria-dr ' + cssClass()" data-testid="drift">
      <span class="dv">{{ text() }}</span>
      @if (pp() !== null) {
        <span class="dbar"><i [style]="barStyle()"></i></span>
      }
    </span>
  `,
})
export class RiaDriftComponent {
  public readonly pp = input.required<number | null>();
  /** Band in percentage points (e.g. 2 for ±2 pp). */
  public readonly band = input<number>(2);
  /** When the API already classified the drift, its status wins over the band arithmetic. */
  public readonly status = input<DriftStatus | null>(null);

  protected readonly cssClass = computed<string>(() => {
    const value: number | null = this.pp();
    const status: DriftStatus | null = this.status();
    if (status !== null) {
      return DRIFT_CLASS[status];
    }
    if (value === null) {
      return 'na';
    }
    const abs: number = Math.abs(value);
    return abs > this.band() ? 'out' : abs >= this.band() - 0.05 ? 'edge' : 'in';
  });
  protected readonly text = computed<string>(() =>
    this.pp() === null ? '—' : pp(this.pp() as number),
  );
  protected readonly barStyle = computed<string>(() => {
    const value: number = this.pp() ?? 0;
    const width: number = Math.min(50, (Math.abs(value) / (this.band() * 1.6)) * 50);
    return value >= 0 ? `left:50%;width:${width}%` : `right:50%;width:${width}%`;
  });
}

export interface WeightSlice {
  asset: string;
  weight: number;
}

/** Stacked weight bar with an optional legend. Negative weights (perp shorts) are drawn by absolute value. */
@Component({
  selector: 'app-ria-weight-bar',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="ria-wb" [class.thin]="thin()">
      @for (w of weights(); track w.asset) {
        <i
          [style.width.%]="abs(w.weight) * 100"
          [style.background]="color(w.asset)"
          [title]="w.asset"
        ></i>
      }
    </div>
    @if (legend()) {
      <div class="ria-wlegend">
        @for (w of weights(); track w.asset) {
          <span
            ><span class="sw" [style.background]="color(w.asset)"></span>{{ w.asset }}
            {{ pct(w.weight) }}</span
          >
        }
      </div>
    }
  `,
})
export class RiaWeightBarComponent {
  public readonly weights = input.required<WeightSlice[]>();
  public readonly legend = input<boolean>(false);
  public readonly thin = input<boolean>(false);
  protected readonly color: typeof tokenColor = tokenColor;
  protected readonly pct = (w: number): string => pct(w, 1);
  protected abs(value: number): number {
    return Math.abs(value);
  }
}

/** One asset track: actual weight as a filled bar, target as a marker. */
@Component({
  selector: 'app-ria-weight-track',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="ria-track">
      <div
        class="a"
        [style.width.%]="Math.min(100, Math.abs(actual()) * 100)"
        [style.background]="tokenColor(asset())"
      ></div>
      @if (target() !== null) {
        <div class="t" [style.left.%]="Math.min(100, (target() ?? 0) * 100)"></div>
      }
    </div>
  `,
})
export class RiaWeightTrackComponent {
  public readonly asset = input.required<string>();
  public readonly actual = input.required<number>();
  public readonly target = input<number | null>(null);
  protected readonly Math: Math = Math;
  protected readonly tokenColor: typeof tokenColor = tokenColor;
}

/** Pre-trade check tile: pass / fail / info, with its code. */
@Component({
  selector: 'app-ria-check',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NzIconModule],
  template: `
    <div class="ria-check" [class]="'ria-check ' + state()" [attr.data-testid]="'check-' + code()">
      <span class="ci"><span nz-icon [nzType]="icon()"></span></span>
      <div class="ct-wrap">
        <div class="ct">{{ title() }}</div>
        <div class="cd">{{ detail() }}</div>
      </div>
      @if (code()) {
        <span class="cc">{{ code() }}</span>
      }
    </div>
  `,
})
export class RiaCheckComponent {
  public readonly state = input.required<'ok' | 'bad' | 'info'>();
  public readonly title = input.required<string>();
  public readonly detail = input<string>('');
  public readonly code = input<string>('');
  protected readonly icon = computed<string>(
    () => ({ ok: 'check', bad: 'close', info: 'info' })[this.state()] ?? 'info',
  );
}

export interface TimelineItem {
  state: '' | 'ok' | 'bad' | 'now';
  title: string;
  sub: string;
}

/** Vertical timeline with coloured dots. */
@Component({
  selector: 'app-ria-timeline',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="ria-tl" data-testid="timeline">
      @for (item of items(); track $index) {
        <div class="ti" [class]="'ti ' + item.state">
          <div class="tt">{{ item.title }}</div>
          <div class="ts">{{ item.sub }}</div>
        </div>
      } @empty {
        <div class="ria-empty-line">Nothing yet.</div>
      }
    </div>
  `,
})
export class RiaTimelineComponent {
  public readonly items = input.required<TimelineItem[]>();
}

/** Banner: title + description, with an optional right-hand slot. */
@Component({
  selector: 'app-ria-banner',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NzIconModule],
  template: `
    <div class="ria-banner" [class]="'ria-banner ' + kind()" [attr.data-testid]="testId()">
      <span class="bi" nz-icon [nzType]="icon()"></span>
      <div class="bt-wrap">
        <div class="bt">{{ title() }}</div>
        @if (desc()) {
          <div class="bd">{{ desc() }}</div>
        }
        <div class="bd"><ng-content /></div>
      </div>
      <div class="bx"><ng-content select="[extra]" /></div>
    </div>
  `,
})
export class RiaBannerComponent {
  public readonly kind = input.required<'ok' | 'warn' | 'bad' | 'info'>();
  public readonly title = input.required<string>();
  public readonly desc = input<string>('');
  public readonly testId = input<string>('banner');
  protected readonly icon = computed<string>(
    () =>
      ({
        ok: 'check-circle',
        warn: 'exclamation-circle',
        bad: 'close-circle',
        info: 'info-circle',
      })[this.kind()],
  );
}

/** Key-value list row (use inside `.ria-kvl`). */
@Component({
  selector: 'app-ria-kv',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<div class="r">
    <span class="k">{{ k() }}</span>
    <span class="v"><ng-content /></span>
  </div>`,
  host: { class: 'ria-kv-host' },
})
export class RiaKvComponent {
  public readonly k = input.required<string>();
}

export interface RailStep {
  title: string;
  desc: string;
}

/** Vertical step rail of the wizards. */
@Component({
  selector: 'app-ria-step-rail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NzIconModule],
  template: `
    <div class="ria-rail" data-testid="step-rail">
      @for (step of steps(); track $index) {
        <div class="rs" [class.done]="$index < current()" [class.cur]="$index === current()">
          <span class="n">
            @if ($index < current()) {
              <span nz-icon nzType="check"></span>
            } @else {
              {{ $index + 1 }}
            }
          </span>
          <div>
            <div class="t">{{ step.title }}</div>
            <div class="d">{{ step.desc }}</div>
          </div>
        </div>
      }
    </div>
  `,
})
export class RiaStepRailComponent {
  public readonly steps = input.required<RailStep[]>();
  public readonly current = input.required<number>();
}

/** Card with a title row (title, sub, extra on the right) and a body. */
@Component({
  selector: 'app-ria-card',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div class="ria-rc" [class.soft]="soft()" [attr.data-testid]="testId()">
      @if (title()) {
        <div class="rh">
          <h4>{{ title() }}</h4>
          @if (sub()) {
            <span class="sub">{{ sub() }}</span>
          }
          <div class="x"><ng-content select="[extra]" /></div>
        </div>
      }
      <div class="rb" [class.flush]="flush()" [class.tight]="tight()">
        <ng-content />
      </div>
    </div>
  `,
})
export class RiaCardComponent {
  public readonly title = input<string>('');
  public readonly sub = input<string>('');
  public readonly flush = input<boolean>(false);
  public readonly tight = input<boolean>(false);
  public readonly soft = input<boolean>(false);
  public readonly testId = input<string | null>(null);
}

/** Empty state. */
@Component({
  selector: 'app-ria-empty',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NzIconModule],
  template: `<div class="ria-empty" data-testid="empty">
    <span class="ei" nz-icon [nzType]="icon()"></span>
    <ng-content />
  </div>`,
})
export class RiaEmptyComponent {
  public readonly icon = input<string>('inbox');
}

export const RIA_KIT: readonly Type<unknown>[] = [
  RiaPageHeadComponent,
  RiaKpiComponent,
  RiaPillComponent,
  RiaStatusComponent,
  RiaAvatarComponent,
  RiaEntityComponent,
  RiaDriftComponent,
  RiaWeightBarComponent,
  RiaWeightTrackComponent,
  RiaCheckComponent,
  RiaTimelineComponent,
  RiaBannerComponent,
  RiaKvComponent,
  RiaStepRailComponent,
  RiaCardComponent,
  RiaEmptyComponent,
] as const;
