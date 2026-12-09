// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-model-picker.component.ts at commit 9847e4f.
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { ModelKind, ModelSummary } from '../models/ria.models';
import { MODEL_KINDS, MODEL_KIND_LABELS } from './ria-format';
import { RiaStatusComponent } from './ria-kit.components';

interface ModelGroup {
  kind: ModelKind;
  label: string;
  models: ModelSummary[];
  selected: number;
}

/**
 * Approved-model picker of a firm policy: one checkbox tile per catalogue model, grouped by kind. Models that need
 * derivatives or options stay locked while the policy has those off; `locked` codes cannot be unchecked (an account
 * follows them). Used by the firm wizard and by the firm page.
 */
@Component({
  selector: 'app-ria-model-picker',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NzSkeletonModule, RiaStatusComponent],
  template: `
    @if (loading()) {
      <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 2 }" />
    } @else {
      @for (group of groups(); track group.kind) {
        <div class="ria-mg">
          {{ group.label }}
          <span class="n" [class.sel]="group.selected > 0">{{
            group.selected ? group.selected + ' of ' + group.models.length : group.models.length
          }}</span>
        </div>
        <div class="ria-tiles models">
          @for (model of group.models; track model.code) {
            <label
              class="ria-tile"
              [class.on]="isSelected(model.code)"
              [class.off]="!allowed(model)"
            >
              <input
                type="checkbox"
                [checked]="isSelected(model.code)"
                [disabled]="!allowed(model) || isLocked(model.code)"
                [attr.data-testid]="'approve-' + model.code"
                (change)="toggle(model.code)"
              />
              <div>
                <div class="tn">
                  <span>{{ model.name }}</span>
                  <app-ria-status of="kind" [value]="model.kind" />
                </div>
                @if (!allowed(model)) {
                  <div class="td">
                    needs
                    {{ model.requiresOptions ? 'options' : 'derivatives' }}
                    enabled
                  </div>
                } @else if (isLocked(model.code)) {
                  <div class="td">followed by an account</div>
                }
              </div>
            </label>
          }
        </div>
      }
    }
  `,
})
export class RiaModelPickerComponent {
  public readonly models = input.required<ModelSummary[]>();
  public readonly selected = input.required<string[]>();
  public readonly derivativesAllowed = input<boolean>(false);
  public readonly optionsAllowed = input<boolean>(false);
  /** Codes that stay checked: an account of the firm follows them. */
  public readonly locked = input<string[]>([]);
  public readonly loading = input<boolean>(false);
  public readonly selectedChange = output<string[]>();

  /** The catalogue by kind, in the library's order, with the number selected per kind. */
  public readonly groups = computed<ModelGroup[]>(() => {
    const selected: string[] = this.selected();
    return MODEL_KINDS.map((kind: ModelKind): ModelGroup => {
      const models: ModelSummary[] = this.models().filter((m) => m.kind === kind);
      return {
        kind,
        label: MODEL_KIND_LABELS[kind],
        models,
        selected: models.filter((m) => selected.includes(m.code)).length,
      };
    }).filter((g) => g.models.length > 0);
  });

  public allowed(model: ModelSummary): boolean {
    if (model.requiresOptions && !this.optionsAllowed()) {
      return false;
    }
    return !model.requiresDerivatives || this.derivativesAllowed();
  }

  public isSelected(code: string): boolean {
    return this.selected().includes(code);
  }

  public isLocked(code: string): boolean {
    return this.isSelected(code) && this.locked().includes(code);
  }

  public toggle(code: string): void {
    if (this.isLocked(code)) {
      return;
    }
    this.selectedChange.emit(
      this.isSelected(code)
        ? this.selected().filter((c) => c !== code)
        : [...this.selected(), code],
    );
  }
}
