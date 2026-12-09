// Copied from Katalepsis Rest/ClientApp/src/app/ria/accounts/account-wizard.component.ts at commit 9847e4f.
import { NgTemplateOutlet } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import {
  AbstractControl,
  FormControl,
  FormGroup,
  NonNullableFormBuilder,
  ReactiveFormsModule,
  Validators,
} from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { firstValueFrom, forkJoin } from 'rxjs';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzInputNumberModule } from 'ng-zorro-antd/input-number';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { NzSwitchModule } from 'ng-zorro-antd/switch';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountDetail,
  AccountRequest,
  AccountType,
  AvailableWallet,
  ExecutionMode,
  FirmDetail,
  FirmSummary,
  ModelSummary,
  WalletRole,
} from '../models/ria.models';
import { ACCOUNT_TYPES, ACCOUNT_TYPE_LABELS, splitTickers, usd } from '../shared/ria-format';
import {
  RailStep,
  RiaBannerComponent,
  RiaCardComponent,
  RiaKvComponent,
  RiaPageHeadComponent,
  RiaPillComponent,
  RiaStatusComponent,
  RiaStepRailComponent,
} from '../shared/ria-kit.components';
import { RiaSessionService } from '../shared/ria-session.service';

interface DetailsForm {
  firmId: FormControl<number | null>;
  name: FormControl<string>;
  accountType: FormControl<AccountType>;
  custodian: FormControl<string>;
  derivativesAllowed: FormControl<boolean>;
  optionsAllowed: FormControl<boolean>;
  cashAsset: FormControl<string>;
  maxOrderUsd: FormControl<number>;
  maxDailyNotionalUsd: FormControl<number>;
  initialPaperCashUsd: FormControl<number | null>;
  excludedAssets: FormControl<string[]>;
  maxWeightsText: FormControl<string>;
}

interface StepProgress {
  label: string;
  state: 'wait' | 'run' | 'done' | 'fail';
}

type WalletPick = Partial<Record<WalletRole, number>>;

/** Paper trading only in this version: the Wallets (1) and Mode (3) steps are skipped; their code stays for later. */
const HIDDEN_STEPS: ReadonlySet<number> = new Set<number>([1, 3]);

const STEPS: RailStep[] = [
  { title: 'Details', desc: 'Firm, caps, permissions' },
  { title: 'Wallets', desc: 'Venue wallets per role' },
  { title: 'Model', desc: 'From the RIA policy' },
  { title: 'Mode', desc: 'Paper, Testnet or Live' },
  { title: 'Review', desc: 'Create the account' },
];

/**
 * SMA wizard: details, link wallets per role, choose a model the RIA policy allows, execution mode,
 * review and create (POST account, link wallets, subscribe, set mode).
 */
@Component({
  selector: 'app-ria-account-wizard',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    NgTemplateOutlet,
    ReactiveFormsModule,
    RouterModule,
    NzButtonModule,
    NzIconModule,
    NzInputModule,
    NzInputNumberModule,
    NzSelectModule,
    NzSkeletonModule,
    NzSwitchModule,
    RiaBannerComponent,
    RiaCardComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
    RiaStepRailComponent,
  ],
  template: `
    <div data-testid="account-wizard">
      <app-ria-page-head title="New account (SMA)">
        <ng-container eyebrow>
          <a [routerLink]="['/orbit']">Overview</a>
          <span class="sep">/</span>
          Accounts
        </ng-container>
        <span meta
          >Step {{ visibleStep() + 1 }} of {{ steps.length }} ·
          {{ steps[visibleStep()].title }}</span
        >
        <a actions nz-button nzSize="small" [routerLink]="['/orbit']"
          ><span nz-icon nzType="arrow-left"></span>Back to overview</a
        >
      </app-ria-page-head>

      @if (!session.canWrite()) {
        <app-ria-banner kind="warn" title="Only Admins and Traders can create accounts." />
      }

      <div class="ria-wiz">
        <div>
          <app-ria-card [tight]="true">
            <app-ria-step-rail [steps]="steps" [current]="visibleStep()" />
          </app-ria-card>
          @if (step() > 0) {
            <app-ria-card title="Summary so far" testId="wizard-summary">
              <a class="small" extra (click)="step.set(0)">Edit</a>
              <div class="ria-summary">
                <div>
                  <div class="k">RIA</div>
                  <div class="v fw5">{{ firm()?.name ?? '—' }}</div>
                </div>
                <div>
                  <div class="k">Account</div>
                  <div class="v">
                    {{ details.getRawValue().name }} ·
                    {{ typeLabels[details.getRawValue().accountType] }}
                  </div>
                </div>
                <div>
                  <div class="k">Custodian</div>
                  <div class="v">{{ details.getRawValue().custodian }}</div>
                </div>
                <div>
                  <div class="k">Cash asset</div>
                  <div class="v">{{ details.getRawValue().cashAsset }}</div>
                </div>
                <div>
                  <div class="k">Caps (order / day)</div>
                  <div class="v">
                    {{ usd(details.getRawValue().maxOrderUsd, 0) }} /
                    {{ usd(details.getRawValue().maxDailyNotionalUsd, 0) }}
                  </div>
                </div>
                <div>
                  <div class="k">Permissions</div>
                  <div class="v">
                    Derivatives {{ derivatives() ? 'on' : 'off' }} · Options
                    {{ options() ? 'on' : 'off' }}
                  </div>
                </div>
                @if (step() > 2) {
                  <div>
                    <div class="k">Model</div>
                    <div class="v">
                      {{ selectedModel()?.name ?? 'No model yet' }}
                    </div>
                  </div>
                }
                @if (step() > 3) {
                  <div>
                    <div class="k">Mode</div>
                    <div class="v">
                      <app-ria-status of="mode" [value]="mode()" />
                    </div>
                  </div>
                }
              </div>
            </app-ria-card>
          }
        </div>

        <div>
          @switch (step()) {
            @case (0) {
              <app-ria-card title="Details" sub="firm, caps and permissions" testId="step-details">
                <form [formGroup]="details">
                  <div class="form-grid">
                    <div class="field">
                      <label for="a-firm">RIA firm</label>
                      <nz-select
                        id="a-firm"
                        formControlName="firmId"
                        nzPlaceHolder="Select the RIA"
                        data-testid="account-firm"
                      >
                        @for (firm of firms(); track firm.id) {
                          <nz-option [nzValue]="firm.id" [nzLabel]="firm.name" />
                        }
                      </nz-select>
                      @if (bad(details.controls.firmId)) {
                        <div class="error">Select the RIA this account belongs to.</div>
                      }
                    </div>
                    <div class="field">
                      <label for="a-name">Account name</label>
                      <input
                        id="a-name"
                        nz-input
                        formControlName="name"
                        data-testid="account-name"
                      />
                      @if (bad(details.controls.name)) {
                        <div class="error">Name is required.</div>
                      }
                    </div>
                    <div class="field">
                      <label for="a-type">Account type</label>
                      <nz-select
                        id="a-type"
                        formControlName="accountType"
                        data-testid="account-type"
                      >
                        @for (type of accountTypes; track type) {
                          <nz-option [nzValue]="type" [nzLabel]="typeLabels[type]" />
                        }
                      </nz-select>
                    </div>
                    <div class="field">
                      <label for="a-custodian">Custodian</label>
                      <input
                        id="a-custodian"
                        nz-input
                        formControlName="custodian"
                        data-testid="account-custodian"
                      />
                      @if (bad(details.controls.custodian)) {
                        <div class="error">Custodian is required.</div>
                      }
                    </div>
                    <div class="field">
                      <label for="a-cash">Cash asset</label>
                      <input
                        id="a-cash"
                        nz-input
                        formControlName="cashAsset"
                        data-testid="account-cash"
                      />
                      <div class="hint">
                        Models use USDC as cash; this is the stable the account holds.
                      </div>
                      @if (bad(details.controls.cashAsset)) {
                        <div class="error">Cash asset is required.</div>
                      }
                    </div>
                    <div class="field">
                      <label for="a-paper">Initial paper cash (USD)</label>
                      <nz-input-number
                        id="a-paper"
                        formControlName="initialPaperCashUsd"
                        [nzMin]="0"
                        [nzStep]="10000"
                        data-testid="account-paper-cash"
                      />
                      <div class="hint">Starting balance for Paper mode. Leave empty for none.</div>
                    </div>
                    <div class="field">
                      <label for="a-maxorder">Max order (USD)</label>
                      <nz-input-number
                        id="a-maxorder"
                        formControlName="maxOrderUsd"
                        [nzMin]="1"
                        [nzStep]="10000"
                        data-testid="account-max-order"
                      />
                      @if (bad(details.controls.maxOrderUsd)) {
                        <div class="error">Must be positive.</div>
                      }
                    </div>
                    <div class="field">
                      <label for="a-maxdaily">Max daily notional (USD)</label>
                      <nz-input-number
                        id="a-maxdaily"
                        formControlName="maxDailyNotionalUsd"
                        [nzMin]="1"
                        [nzStep]="50000"
                        data-testid="account-max-daily"
                      />
                      @if (bad(details.controls.maxDailyNotionalUsd)) {
                        <div class="error">Must be positive.</div>
                      }
                    </div>
                  </div>

                  <div class="ria-sw">
                    <div class="field">
                      <label>Derivatives (perps)</label>
                      <div class="sr">
                        <nz-switch
                          formControlName="derivativesAllowed"
                          data-testid="account-derivatives"
                        ></nz-switch>
                        <span>{{
                          policyBlocks('derivatives')
                            ? 'The RIA policy does not allow derivatives.'
                            : 'Perpetual futures (spot + perp models)'
                        }}</span>
                      </div>
                    </div>
                    <div class="field">
                      <label>Options</label>
                      <div class="sr">
                        <nz-switch
                          formControlName="optionsAllowed"
                          data-testid="account-options"
                        ></nz-switch>
                        <span>{{
                          policyBlocks('options')
                            ? 'The RIA policy does not allow options.'
                            : 'Covered calls, cash-secured puts, collars, tail hedges'
                        }}</span>
                      </div>
                    </div>
                  </div>

                  <div class="form-grid ria-mt">
                    <div class="field">
                      <label for="a-excluded">Excluded assets</label>
                      <nz-select
                        id="a-excluded"
                        nzMode="tags"
                        nzPlaceHolder="Type a ticker and press Enter"
                        formControlName="excludedAssets"
                        data-testid="account-excluded"
                      ></nz-select>
                      @if (restrictedByFirm(); as restricted) {
                        <div class="hint">Already restricted by the RIA: {{ restricted }}</div>
                      }
                    </div>
                    <div class="field">
                      <label for="a-maxw">Max weight overrides</label>
                      <input
                        id="a-maxw"
                        nz-input
                        formControlName="maxWeightsText"
                        placeholder="SOL 5, ETH 20"
                        data-testid="account-max-weights"
                      />
                      <div class="hint">Ticker and percent, separated by commas.</div>
                      @if (weightsError()) {
                        <div class="error">{{ weightsError() }}</div>
                      }
                    </div>
                  </div>
                </form>
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }

            @case (1) {
              <app-ria-card title="Wallets" [sub]="walletsSub()" testId="step-wallets">
                <p class="ria-intro">
                  Link the venue wallets this account trades through. Wallets that are in use by a
                  bot, another account or a fix-balance operation cannot be linked. Paper accounts
                  need no wallet.
                </p>
                <nz-input-group nzPrefixIcon="search" class="wallet-search">
                  <input
                    nz-input
                    placeholder="Search by wallet name, venue or id"
                    data-testid="wallet-search"
                    [value]="walletQuery()"
                    (input)="onWalletSearch($event)"
                  />
                </nz-input-group>
                @if (walletsLoading()) {
                  <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 4 }" />
                }
                @for (role of roles(); track role) {
                  <div class="ria-wsec" [attr.data-testid]="'wallets-' + role">
                    <div class="wh">
                      {{ roleLabels[role] }} wallet
                      <span class="ria-muted">· {{ freeWallets(role).length }} free</span>
                    </div>
                    @if (!walletsLoading() && freeWallets(role).length === 0) {
                      <div class="ria-empty-line">
                        {{
                          walletQuery()
                            ? 'No free wallet matches the search.'
                            : 'No free wallet supports this role.'
                        }}
                      </div>
                    }
                    <div class="ria-tiles wal">
                      @for (wallet of freeWallets(role); track wallet.id) {
                        <label class="ria-tile" [class.on]="picked()[role] === wallet.id">
                          <input
                            type="radio"
                            [name]="'wallet-' + role"
                            [checked]="picked()[role] === wallet.id"
                            [attr.data-testid]="'wallet-' + role + '-' + wallet.id"
                            (change)="pick(role, wallet.id)"
                          />
                          <div>
                            <div class="tn">
                              <span class="nm">{{ wallet.name }}</span>
                              <app-ria-pill [kind]="wallet.isTestnet ? 'testnet' : 'info'">{{
                                wallet.isTestnet ? 'Testnet' : 'Live venue'
                              }}</app-ria-pill>
                            </div>
                            <div class="td">
                              {{ wallet.marketName }} · {{ wallet.walletType }} · #{{ wallet.id }}
                            </div>
                          </div>
                        </label>
                      }
                    </div>
                    <div class="ria-row ria-mt">
                      @if (picked()[role] !== undefined) {
                        <button type="button" class="link-button small" (click)="pick(role, null)">
                          Clear selection
                        </button>
                      }
                      @if (takenWallets(role).length > 0) {
                        <button
                          type="button"
                          class="link-button small"
                          [attr.aria-expanded]="!!showTaken()[role]"
                          [attr.data-testid]="'wallets-taken-' + role"
                          (click)="toggleTaken(role)"
                        >
                          {{ showTaken()[role] ? 'Hide' : 'Show' }}
                          {{ takenWallets(role).length }} unavailable
                          {{ takenWallets(role).length === 1 ? 'wallet' : 'wallets' }}
                          <span
                            nz-icon
                            [nzType]="showTaken()[role] ? 'caret-up' : 'caret-down'"
                          ></span>
                        </button>
                      }
                    </div>
                    @if (showTaken()[role]) {
                      <div class="ria-tiles wal ria-mt">
                        @for (wallet of takenWallets(role); track wallet.id) {
                          <div class="ria-tile off">
                            <div>
                              <div class="tn">
                                <span class="nm">{{ wallet.name }}</span>
                              </div>
                              <div class="td">{{ wallet.marketName }} · #{{ wallet.id }}</div>
                              <div class="bad">{{ useReason(wallet) }}</div>
                            </div>
                          </div>
                        }
                      </div>
                    }
                  </div>
                }
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }

            @case (2) {
              <app-ria-card
                title="Model"
                [sub]="firm() ? 'from the policy of ' + firm()!.name : ''"
                testId="step-model"
              >
                @if (!firm()) {
                  <app-ria-banner kind="info" title="Select the RIA in step 1 first." />
                } @else if (modelsLoading()) {
                  <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 4 }" />
                } @else {
                  <p class="ria-intro">
                    Only models in the policy of {{ firm()?.name }} can be chosen.
                    @if (!derivatives()) {
                      Perpetual models are hidden because derivatives are off.
                    }
                    @if (!options()) {
                      Option models are hidden because options are off.
                    }
                  </p>
                  <div class="ria-tiles models">
                    <label class="ria-tile" [class.on]="modelId() === null">
                      <input
                        type="radio"
                        name="model"
                        [checked]="modelId() === null"
                        data-testid="model-none"
                        (change)="modelId.set(null)"
                      />
                      <div>
                        <div class="tn"><span>No model yet</span></div>
                        <div class="td">The account can subscribe later.</div>
                      </div>
                    </label>
                    @for (model of eligibleModels(); track model.id) {
                      <label class="ria-tile" [class.on]="modelId() === model.id">
                        <input
                          type="radio"
                          name="model"
                          [checked]="modelId() === model.id"
                          [attr.data-testid]="'model-' + model.code"
                          (change)="modelId.set(model.id)"
                        />
                        <div>
                          <div class="tn">
                            <span>{{ model.name }}</span>
                            <app-ria-status of="kind" [value]="model.kind" />
                          </div>
                          <div class="td">{{ model.description }}</div>
                        </div>
                      </label>
                    }
                  </div>
                  @if (eligibleModels().length === 0) {
                    <div class="ria-mt">
                      <app-ria-banner
                        kind="warn"
                        title="No model is available for this account"
                        desc="The RIA policy approves no model that fits this account. Approve models on the RIA first."
                      />
                    </div>
                  }
                }
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }

            @case (3) {
              <app-ria-card title="Mode" sub="Paper, Testnet or Live" testId="step-mode">
                <div class="ria-tiles">
                  @for (option of modeOptions(); track option.mode) {
                    <label
                      class="ria-tile"
                      [class.on]="mode() === option.mode"
                      [class.off]="!!option.blocked"
                    >
                      <input
                        type="radio"
                        name="mode"
                        [checked]="mode() === option.mode"
                        [disabled]="!!option.blocked"
                        [attr.data-testid]="'mode-' + option.mode"
                        (change)="mode.set(option.mode)"
                      />
                      <div>
                        <div class="tn">
                          <span>{{ option.mode }}</span>
                        </div>
                        <div class="td">{{ option.text }}</div>
                        @if (option.blocked) {
                          <div class="td neg">{{ option.blocked }}</div>
                        }
                      </div>
                    </label>
                  }
                </div>
                @if (mode() === 'Live') {
                  <div class="ria-mt">
                    <app-ria-banner
                      kind="warn"
                      title="Needs 1 Admin approval"
                      desc="The account stays in its current mode until two Admins have approved the Live switch."
                    />
                  </div>
                }
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }

            @default {
              <app-ria-card
                title="Review"
                sub="everything the account is created with"
                testId="step-review"
              >
                <div class="ria-kvl">
                  <app-ria-kv k="RIA">{{ firm()?.name }}</app-ria-kv>
                  <app-ria-kv k="Account"
                    >{{ details.getRawValue().name }} ·
                    {{ typeLabels[details.getRawValue().accountType] }}</app-ria-kv
                  >
                  <app-ria-kv k="Custodian">{{ details.getRawValue().custodian }}</app-ria-kv>
                  <app-ria-kv k="Caps"
                    >Max order {{ usd(details.getRawValue().maxOrderUsd, 0) }} · daily
                    {{ usd(details.getRawValue().maxDailyNotionalUsd, 0) }}</app-ria-kv
                  >
                  <app-ria-kv k="Permissions"
                    >{{ derivatives() ? 'Derivatives' : 'Spot only'
                    }}{{ options() ? ' · options' : '' }}</app-ria-kv
                  >
                  <app-ria-kv k="Initial paper cash">{{
                    details.getRawValue().initialPaperCashUsd === null
                      ? 'none'
                      : usd(details.getRawValue().initialPaperCashUsd!, 0)
                  }}</app-ria-kv>
                  <app-ria-kv k="Model">{{ selectedModel()?.name ?? 'No model yet' }}</app-ria-kv>
                  <app-ria-kv k="Mode">
                    <app-ria-status of="mode" [value]="mode()" />
                    @if (mode() === 'Live') {
                      <span class="ria-muted small"> needs 1 Admin approval</span>
                    }
                  </app-ria-kv>
                </div>

                @if (progress().length) {
                  <ul class="ria-progress" data-testid="create-progress">
                    @for (item of progress(); track item.label) {
                      <li [class.neg]="item.state === 'fail'" [class.pos]="item.state === 'done'">
                        {{ item.label }}
                        @switch (item.state) {
                          @case ('done') {
                            <span nz-icon nzType="check"></span>
                          }
                          @case ('fail') {
                            <span nz-icon nzType="close"></span>
                          }
                          @case ('run') {
                            <span nz-icon nzType="loading"></span>
                          }
                        }
                      </li>
                    }
                  </ul>
                }
                @if (createdId() !== null) {
                  <div class="ria-mt">
                    <app-ria-banner
                      kind="warn"
                      title="The account was created, but a later step failed"
                      testId="created-banner"
                    >
                      Finish the remaining steps on the account page:
                      <a [routerLink]="['/orbit/accounts', createdId()]" data-testid="open-created"
                        >open the account</a
                      >.
                    </app-ria-banner>
                  </div>
                }
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }
          }
        </div>
      </div>

      <ng-template #foot>
        <div class="ria-wizfoot">
          <button
            nz-button
            type="button"
            [disabled]="step() === 0 || saving()"
            data-testid="wizard-back"
            (click)="back()"
          >
            <span nz-icon nzType="arrow-left"></span>Back
          </button>
          @if (step() < 4) {
            <button
              nz-button
              nzType="primary"
              type="button"
              data-testid="wizard-next"
              (click)="next()"
            >
              Next<span nz-icon nzType="arrow-right"></span>
            </button>
          } @else {
            <button
              nz-button
              nzType="primary"
              type="button"
              data-testid="wizard-create"
              [nzLoading]="saving()"
              [disabled]="!session.canWrite() || createdId() !== null"
              (click)="create()"
            >
              <span nz-icon nzType="check"></span>Create account
            </button>
          }
        </div>
      </ng-template>
    </div>
  `,
})
export class AccountWizardComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly steps: RailStep[] = STEPS.filter((_, i) => !HIDDEN_STEPS.has(i));
  /** Position of the current step among the visible ones (the rail and the "Step n of m" text). */
  public readonly visibleStep = computed<number>(
    () => this.step() - [...HIDDEN_STEPS].filter((h) => h < this.step()).length,
  );
  public readonly usd: typeof usd = usd;
  public readonly accountTypes: AccountType[] = ACCOUNT_TYPES;
  public readonly typeLabels: typeof ACCOUNT_TYPE_LABELS = ACCOUNT_TYPE_LABELS;
  public readonly roleLabels: Record<WalletRole, string> = {
    Spot: 'Spot',
    Perp: 'Perpetuals',
    Options: 'Options',
  };

  public readonly step = signal<number>(0);
  public readonly saving = signal<boolean>(false);
  public readonly firms = signal<FirmSummary[]>([]);
  public readonly firm = signal<FirmDetail | null>(null);
  public readonly models = signal<ModelSummary[]>([]);
  public readonly modelsLoading = signal<boolean>(true);
  public readonly walletsLoading = signal<boolean>(false);
  /** Search text of the wallets step (wallet name, venue or id). */
  public readonly walletQuery = signal<string>('');
  /** Roles whose unavailable wallets are expanded. */
  public readonly showTaken = signal<Partial<Record<WalletRole, boolean>>>({});
  public readonly wallets = signal<Partial<Record<WalletRole, AvailableWallet[]>>>({});
  public readonly picked = signal<WalletPick>({});
  public readonly modelId = signal<number | null>(null);
  public readonly mode = signal<ExecutionMode>('Paper');
  public readonly progress = signal<StepProgress[]>([]);
  public readonly createdId = signal<number | null>(null);
  public readonly weightsError = signal<string>('');

  private readonly _fb: NonNullableFormBuilder = inject(NonNullableFormBuilder);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _route: ActivatedRoute = inject(ActivatedRoute);
  private readonly _router: Router = inject(Router);

  public readonly details: FormGroup<DetailsForm> = this._fb.group<DetailsForm>({
    firmId: new FormControl<number | null>(null, {
      validators: Validators.required,
    }),
    name: this._fb.control('', Validators.required),
    accountType: this._fb.control<AccountType>('Individual'),
    custodian: this._fb.control('', Validators.required),
    derivativesAllowed: this._fb.control(false),
    optionsAllowed: this._fb.control(false),
    cashAsset: this._fb.control('USDC', Validators.required),
    maxOrderUsd: this._fb.control(250000, [Validators.required, Validators.min(1)]),
    maxDailyNotionalUsd: this._fb.control(2000000, [Validators.required, Validators.min(1)]),
    initialPaperCashUsd: new FormControl<number | null>(100000),
    excludedAssets: this._fb.control<string[]>([]),
    maxWeightsText: this._fb.control(''),
  });

  public readonly derivatives = toSignal(this.details.controls.derivativesAllowed.valueChanges, {
    initialValue: false,
  });
  public readonly options = toSignal(this.details.controls.optionsAllowed.valueChanges, {
    initialValue: false,
  });

  public readonly roles = computed<WalletRole[]>(() => [
    'Spot',
    ...(this.derivatives() ? (['Perp'] as WalletRole[]) : []),
    ...(this.options() ? (['Options'] as WalletRole[]) : []),
  ]);

  /** Models the RIA policy approved, that are approved themselves and fit the account's permissions. */
  public readonly eligibleModels = computed<ModelSummary[]>(() => {
    const firm: FirmDetail | null = this.firm();
    if (!firm) {
      return [];
    }
    return this.models().filter(
      (m) =>
        m.status === 'Approved' &&
        firm.policy.approvedModelCodes.includes(m.code) &&
        (!m.requiresDerivatives || this.derivatives()) &&
        (!m.requiresOptions || this.options()),
    );
  });

  public readonly selectedModel = computed<ModelSummary | null>(
    () => this.models().find((m) => m.id === this.modelId()) ?? null,
  );

  /** Selected wallets with their data, in role order. */
  public readonly pickedList = computed<
    { role: WalletRole; name: string; wallet: AvailableWallet }[]
  >(() => {
    const result: {
      role: WalletRole;
      name: string;
      wallet: AvailableWallet;
    }[] = [];
    for (const role of this.roles()) {
      const id: number | undefined = this.picked()[role];
      const wallet: AvailableWallet | undefined = this.wallets()[role]?.find((w) => w.id === id);
      if (wallet) {
        result.push({ role, name: wallet.name, wallet });
      }
    }
    return result;
  });

  public readonly modeOptions = computed<
    { mode: ExecutionMode; text: string; blocked: string | null }[]
  >(() => {
    const wallets: AvailableWallet[] = this.pickedList().map((p) => p.wallet);
    const allTestnet: boolean = wallets.length > 0 && wallets.every((w) => w.isTestnet);
    const allLive: boolean = wallets.length > 0 && wallets.every((w) => !w.isTestnet);
    const isDemo: boolean = this.firm()?.isDemo === true;
    return [
      {
        mode: 'Paper',
        text: 'Simulated fills, no venue calls. Safe for demos.',
        blocked: null,
      },
      {
        mode: 'Testnet',
        text: 'Real API calls on testnet or demo venues, no real money.',
        blocked: allTestnet ? null : 'Needs testnet wallets only (link them in step 2).',
      },
      {
        mode: 'Live',
        text: 'Real money. Needs 1 Admin approval before it takes effect.',
        blocked: isDemo
          ? 'Demo accounts can never be switched to Live.'
          : allLive
            ? null
            : 'Needs non-testnet wallets only (link them in step 2).',
      },
    ];
  });

  constructor() {
    // the RIA policy limits what the account may do
    this.details.controls.firmId.valueChanges
      .pipe(takeUntilDestroyed())
      .subscribe((id: number | null) => this.loadFirm(id));
    this.details.controls.derivativesAllowed.valueChanges
      .pipe(takeUntilDestroyed())
      .subscribe(() => this.pruneSelections());
    this.details.controls.optionsAllowed.valueChanges
      .pipe(takeUntilDestroyed())
      .subscribe(() => this.pruneSelections());
  }

  ngOnInit(): void {
    this._api.firms().subscribe({
      next: (firms: FirmSummary[]) => this.firms.set(firms),
      error: (err: unknown) => this.session.fail(err, 'Could not load the RIA firms.'),
    });
    this._api.models().subscribe({
      next: (models: ModelSummary[]) => {
        this.models.set(models);
        this.modelsLoading.set(false);
      },
      error: (err: unknown) => {
        this.modelsLoading.set(false);
        this.session.fail(err, 'Could not load the model library.');
      },
    });
    const firmId: number = Number(this._route.snapshot.queryParamMap.get('firmId'));
    if (firmId) {
      this.details.controls.firmId.setValue(firmId);
    }
  }

  public walletsSub(): string {
    const roles: string[] = this.roles().map((r) => this.roleLabels[r]);
    return `${roles.join(' and ')} role${roles.length === 1 ? '' : 's'} · derivatives are ${this.derivatives() ? 'on' : 'off'}`;
  }

  public policyBlocks(kind: 'derivatives' | 'options'): boolean {
    const firm: FirmDetail | null = this.firm();
    if (!firm) {
      return false;
    }
    return kind === 'derivatives' ? !firm.policy.derivativesAllowed : !firm.policy.optionsAllowed;
  }

  public restrictedByFirm(): string {
    return this.firm()?.policy.restrictedAssets.join(', ') ?? '';
  }

  public bad(control: AbstractControl): boolean {
    return control.invalid && (control.dirty || control.touched);
  }

  public walletsFor(role: WalletRole): AvailableWallet[] {
    return this.wallets()[role] ?? [];
  }

  public inUse(wallet: AvailableWallet): boolean {
    return wallet.inUseBy !== null || wallet.linkedToAccountId !== null;
  }

  public useReason(wallet: AvailableWallet): string {
    return wallet.inUseBy
      ? `In use by ${wallet.inUseBy}`
      : `Already linked to account #${wallet.linkedToAccountId}`;
  }

  /** Wallets of the role that can be linked (not in use, not already picked for another role), filtered by the search. */
  public freeWallets(role: WalletRole): AvailableWallet[] {
    const picked: Partial<Record<WalletRole, number>> = this.picked();
    return this.matchingWallets(role).filter(
      (w) =>
        !this.inUse(w) &&
        !Object.entries(picked).some(([other, id]) => other !== role && id === w.id),
    );
  }

  /** Wallets of the role already used elsewhere (shown on demand, never selectable). */
  public takenWallets(role: WalletRole): AvailableWallet[] {
    return this.matchingWallets(role).filter((w) => this.inUse(w));
  }

  public onWalletSearch(event: Event): void {
    this.walletQuery.set((event.target as HTMLInputElement).value);
  }

  public toggleTaken(role: WalletRole): void {
    this.showTaken.update((current) => ({ ...current, [role]: !current[role] }));
  }

  public pick(role: WalletRole, walletId: number | null): void {
    this.picked.update((current) => {
      const next: WalletPick = { ...current };
      if (walletId === null) {
        delete next[role];
      } else {
        next[role] = walletId;
      }
      return next;
    });
    this.ensureModeAllowed();
  }

  public back(): void {
    let target: number = this.step() - 1;
    while (target > 0 && HIDDEN_STEPS.has(target)) {
      target--;
    }
    this.step.set(Math.max(0, target));
  }

  public next(): void {
    if (this.step() === 0) {
      this.details.markAllAsTouched();
      if (this.details.invalid || !this.parseWeights()) {
        return;
      }
    }
    this.ensureModeAllowed();
    let target: number = this.step() + 1;
    while (HIDDEN_STEPS.has(target)) {
      target++;
    }
    this.step.set(target);
  }

  public async create(): Promise<void> {
    const weights: Record<string, number> | null = this.parseWeights();
    const firmId: number | null = this.details.controls.firmId.value;
    if (this.details.invalid || weights === null || firmId === null) {
      this.step.set(0);
      this.details.markAllAsTouched();
      return;
    }
    const raw: ReturnType<FormGroup<DetailsForm>['getRawValue']> = this.details.getRawValue();
    const body: AccountRequest = {
      firmId,
      name: raw.name.trim(),
      accountType: raw.accountType,
      custodian: raw.custodian.trim(),
      derivativesAllowed: raw.derivativesAllowed,
      optionsAllowed: raw.optionsAllowed,
      restrictions: {
        excludedAssets: raw.excludedAssets.map((a) => a.trim().toUpperCase()),
        maxWeights: weights,
      },
      cashAsset: raw.cashAsset.trim().toUpperCase(),
      maxOrderUsd: raw.maxOrderUsd,
      maxDailyNotionalUsd: raw.maxDailyNotionalUsd,
      initialPaperCashUsd: raw.initialPaperCashUsd,
    };

    const links: { role: WalletRole; name: string; walletId: number }[] = this.pickedList().map(
      (p) => ({
        role: p.role,
        name: p.name,
        walletId: p.wallet.id,
      }),
    );
    const model: ModelSummary | null = this.selectedModel();
    const mode: ExecutionMode = this.mode();

    const items: StepProgress[] = [
      { label: 'Create the account', state: 'wait' },
      ...links.map((l): StepProgress => ({
        label: `Link ${this.roleLabels[l.role]} wallet ${l.name}`,
        state: 'wait',
      })),
      ...(model
        ? [
            {
              label: `Subscribe to ${model.name}`,
              state: 'wait',
            } as StepProgress,
          ]
        : []),
      ...(mode !== 'Paper' ? [{ label: `Set mode ${mode}`, state: 'wait' } as StepProgress] : []),
    ];
    this.progress.set(items);
    this.saving.set(true);
    let index: number = 0;
    const mark: (state: StepProgress['state']) => void = (state: StepProgress['state']): void =>
      this.progress.update((list) =>
        list.map((item, i) => (i === index ? { ...item, state } : item)),
      );

    try {
      mark('run');
      const account: AccountDetail = await firstValueFrom(this._api.createAccount(body));
      this.createdId.set(account.id);
      mark('done');
      for (const link of links) {
        index++;
        mark('run');
        await firstValueFrom(this._api.linkWallet(account.id, link.walletId, link.role));
        mark('done');
      }
      if (model) {
        index++;
        mark('run');
        await firstValueFrom(this._api.subscribe(account.id, model.id));
        mark('done');
      }
      if (mode !== 'Paper') {
        index++;
        mark('run');
        await firstValueFrom(this._api.setMode(account.id, mode));
        mark('done');
      }
      this.session.success(`Account ${body.name} created.`);
      void this._router.navigate(['/orbit/accounts', account.id]);
    } catch (err: unknown) {
      mark('fail');
      this.session.fail(err, 'Could not finish creating the account.');
    } finally {
      this.saving.set(false);
    }
  }

  private loadFirm(id: number | null): void {
    this.firm.set(null);
    if (!id) {
      return;
    }
    this._api.firm(id).subscribe({
      next: (firm: FirmDetail) => {
        this.firm.set(firm);
        this.applyPolicy(firm);
      },
      error: (err: unknown) => this.session.fail(err, 'Could not load the RIA policy.'),
    });
  }

  /** Switches the account permissions off (and locks them) where the RIA policy does not allow them. */
  private applyPolicy(firm: FirmDetail): void {
    const derivatives: FormControl<boolean> = this.details.controls.derivativesAllowed;
    const options: FormControl<boolean> = this.details.controls.optionsAllowed;
    if (firm.policy.derivativesAllowed) {
      derivatives.enable();
    } else {
      derivatives.setValue(false);
      derivatives.disable();
    }
    if (firm.policy.optionsAllowed) {
      options.enable();
    } else {
      options.setValue(false);
      options.disable();
    }
    const code: string | undefined = this.selectedModel()?.code;
    if (code && !firm.policy.approvedModelCodes.includes(code)) {
      this.modelId.set(null);
    }
  }

  /** Forgets wallet roles and models that no longer fit after a permission was switched off. */
  private pruneSelections(): void {
    const roles: WalletRole[] = this.roles();
    this.picked.update((current) => {
      const next: WalletPick = {};
      for (const role of roles) {
        if (current[role] !== undefined) {
          next[role] = current[role];
        }
      }
      return next;
    });
    if (this.modelId() !== null && !this.eligibleModels().some((m) => m.id === this.modelId())) {
      this.modelId.set(null);
    }
    this.ensureModeAllowed();
  }

  private ensureModeAllowed(): void {
    const current: ExecutionMode = this.mode();
    const option: { blocked: string | null } | undefined = this.modeOptions().find(
      (o) => o.mode === current,
    );
    if (option?.blocked) {
      this.mode.set('Paper');
    }
  }

  private matchingWallets(role: WalletRole): AvailableWallet[] {
    const query: string = this.walletQuery().trim().toLowerCase();
    return this.walletsFor(role)
      .filter((w) => !query || `${w.name} ${w.marketName} ${w.id}`.toLowerCase().includes(query))
      .sort((a, b) => a.name.localeCompare(b.name) || a.id - b.id);
  }

  private loadWallets(): void {
    this.walletsLoading.set(true);
    const roles: WalletRole[] = this.roles();
    forkJoin(roles.map((role) => this._api.availableWallets(role))).subscribe({
      next: (lists: AvailableWallet[][]) => {
        const result: Partial<Record<WalletRole, AvailableWallet[]>> = {};
        roles.forEach((role, i) => {
          result[role] = lists[i].filter((w) =>
            role === 'Spot' ? w.supportsSpot : role === 'Perp' ? w.supportsPerp : w.supportsOptions,
          );
        });
        this.wallets.set(result);
        this.walletsLoading.set(false);
      },
      error: (err: unknown) => {
        this.walletsLoading.set(false);
        this.session.fail(err, 'Could not load the available wallets.');
      },
    });
  }

  /** "SOL 5, ETH 20" -> { SOL: 0.05, ETH: 0.2 }; null (with a message) when the text is malformed. */
  private parseWeights(): Record<string, number> | null {
    const text: string = this.details.controls.maxWeightsText.value.trim();
    const result: Record<string, number> = {};
    this.weightsError.set('');
    if (!text) {
      return result;
    }
    for (const part of text.split(',')) {
      const tokens: string[] = splitTickers(part.replace(/[:=%]/g, ' '));
      const percent: number = Number(tokens[1]);
      if (tokens.length !== 2 || !(percent > 0 && percent <= 100)) {
        this.weightsError.set(
          `Could not read "${part.trim()}". Use a ticker and a percent between 0 and 100, e.g. SOL 5.`,
        );
        return null;
      }
      result[tokens[0]] = percent / 100;
    }
    return result;
  }
}
