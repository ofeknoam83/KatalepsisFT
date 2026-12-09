// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-prompt.service.ts at commit 9847e4f.
import {
  ChangeDetectionStrategy,
  Component,
  Injectable,
  computed,
  inject,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { NZ_MODAL_DATA, NzModalRef, NzModalService } from 'ng-zorro-antd/modal';
import { firstValueFrom } from 'rxjs';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzInputModule } from 'ng-zorro-antd/input';

export interface RiaPromptOptions {
  title: string;
  /** Explanation shown above the input. */
  message?: string;
  /** Label of the free-text field; the field is hidden when empty and no text is required. */
  label?: string;
  placeholder?: string;
  okText: string;
  /** Red confirm button (halt, reject, cancel). */
  danger?: boolean;
  /** The text must not be empty. */
  required?: boolean;
  /** The user must type this word to enable the confirm button (kill switch). */
  confirmWord?: string;
  /** Hide the text field and only confirm. */
  confirmOnly?: boolean;
}

@Component({
  selector: 'app-ria-prompt',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, NzButtonModule, NzInputModule],
  template: `
    @if (options.message) {
      <p data-testid="ria-prompt-message">{{ options.message }}</p>
    }
    @if (!options.confirmOnly) {
      <label class="ria-prompt-label" for="ria-prompt-text">{{ options.label ?? 'Comment' }}</label>
      <textarea
        id="ria-prompt-text"
        nz-input
        rows="3"
        data-testid="ria-prompt-text"
        [placeholder]="options.placeholder ?? ''"
        [ngModel]="text()"
        (ngModelChange)="text.set($event)"
      ></textarea>
    }
    @if (options.confirmWord) {
      <label class="ria-prompt-label" for="ria-prompt-word"
        >Type <code>{{ options.confirmWord }}</code> to confirm</label
      >
      <input
        id="ria-prompt-word"
        nz-input
        data-testid="ria-prompt-word"
        [ngModel]="word()"
        (ngModelChange)="word.set($event)"
      />
    }
    <div class="ria-prompt-footer">
      <button nz-button type="button" (click)="close(false)">Cancel</button>
      <button
        nz-button
        type="button"
        data-testid="ria-prompt-ok"
        [nzType]="'primary'"
        [nzDanger]="options.danger === true"
        [disabled]="!valid()"
        (click)="close(true)"
      >
        {{ options.okText }}
      </button>
    </div>
  `,
  styles: [
    `
      .ria-prompt-label {
        display: block;
        margin: 12px 0 4px;
        font-weight: 500;
      }
      .ria-prompt-footer {
        display: flex;
        justify-content: flex-end;
        gap: 8px;
        margin-top: 20px;
      }
    `,
  ],
})
export class RiaPromptComponent {
  public readonly options: RiaPromptOptions = inject<RiaPromptOptions>(NZ_MODAL_DATA);
  public readonly text = signal<string>('');
  public readonly word = signal<string>('');

  public readonly valid = computed<boolean>(() => {
    if (this.options.required && !this.text().trim()) {
      return false;
    }
    return !this.options.confirmWord || this.word().trim() === this.options.confirmWord;
  });

  private readonly _ref: NzModalRef<RiaPromptComponent, string | null> = inject(
    NzModalRef<RiaPromptComponent, string | null>,
  );

  public close(confirmed: boolean): void {
    this._ref.close(confirmed ? this.text().trim() : null);
  }
}

/** Small confirm-with-comment dialog used by every approve / reject / halt action of the module. */
@Injectable({ providedIn: 'root' })
export class RiaPromptService {
  private readonly _modal: NzModalService = inject(NzModalService);

  /** Resolves with the entered text (possibly empty), or null when the user cancelled. */
  public ask(options: RiaPromptOptions): Promise<string | null> {
    const ref: NzModalRef<RiaPromptComponent, string | null> = this._modal.create<
      RiaPromptComponent,
      RiaPromptOptions,
      string | null
    >({
      nzTitle: options.title,
      nzContent: RiaPromptComponent,
      nzData: options,
      nzFooter: null,
      nzMaskClosable: false,
      nzWidth: 520,
    });
    return firstValueFrom(ref.afterClose).then((value: string | null | undefined) => value ?? null);
  }
}
