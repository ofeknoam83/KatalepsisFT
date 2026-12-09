// Copied from Katalepsis Rest/ClientApp/src/app/ria/firms/firm-wizard.component.ts at commit 9847e4f.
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
import { Router, RouterModule } from '@angular/router';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzInputNumberModule } from 'ng-zorro-antd/input-number';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSwitchModule } from 'ng-zorro-antd/switch';
import { RiaApiService } from '../api/ria-api.service';
import { FirmDetail, FirmRequest, FirmStatus, ModelSummary } from '../models/ria.models';
import { num, usd } from '../shared/ria-format';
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
import { RiaModelPickerComponent } from '../shared/ria-model-picker.component';
import { RiaSessionService } from '../shared/ria-session.service';

interface ProfileForm {
  name: FormControl<string>;
  legalName: FormControl<string>;
  crdNumber: FormControl<string>;
  contactName: FormControl<string>;
  contactEmail: FormControl<string>;
  status: FormControl<FirmStatus>;
}

interface PolicyForm {
  approvedModelCodes: FormControl<string[]>;
  restrictedAssets: FormControl<string[]>;
  maxWeightPct: FormControl<number>;
  maxOrderUsd: FormControl<number>;
  derivativesAllowed: FormControl<boolean>;
  optionsAllowed: FormControl<boolean>;
  platformFeeBps: FormControl<number>;
}

const STEPS: RailStep[] = [
  { title: 'Firm profile', desc: 'Legal entity, SEC CRD, contact' },
  { title: 'Investment policy', desc: 'Models, restrictions, fee' },
  { title: 'Review', desc: 'Create the RIA' },
];

/** RIA onboarding: firm profile, investment policy (models by kind, restrictions, limits, fee), review. */
@Component({
  selector: 'app-ria-firm-wizard',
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
    NzSwitchModule,
    RiaBannerComponent,
    RiaCardComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
    RiaStepRailComponent,
    RiaModelPickerComponent,
  ],
  template: `
    <div data-testid="firm-wizard">
      <app-ria-page-head title="Onboard a new RIA">
        <ng-container eyebrow>
          <a [routerLink]="['/orbit']">Overview</a>
          <span class="sep">/</span>
          RIA firms
        </ng-container>
        <span meta>Step {{ step() + 1 }} of {{ steps.length }} · {{ steps[step()].title }}</span>
        <a actions nz-button nzSize="small" [routerLink]="['/orbit']"
          ><span nz-icon nzType="arrow-left"></span>Back to overview</a
        >
      </app-ria-page-head>

      @if (!session.isAdmin()) {
        <app-ria-banner kind="warn" title="Only Admins can onboard RIAs." />
      }

      <div class="ria-wiz">
        <div>
          <app-ria-card [tight]="true">
            <app-ria-step-rail [steps]="steps" [current]="step()" />
          </app-ria-card>
          @if (step() > 0) {
            <app-ria-card title="Summary so far" testId="wizard-summary">
              <a class="small" extra (click)="step.set(0)">Edit</a>
              <div class="ria-summary">
                <div>
                  <div class="k">Firm name</div>
                  <div class="v fw5">{{ profile.getRawValue().name }}</div>
                </div>
                <div>
                  <div class="k">Legal name</div>
                  <div class="v">{{ profile.getRawValue().legalName }}</div>
                </div>
                <div>
                  <div class="k">SEC CRD number</div>
                  <div class="v mono">
                    {{ profile.getRawValue().crdNumber }}
                  </div>
                </div>
                <div>
                  <div class="k">Contact</div>
                  <div class="v">
                    {{ profile.getRawValue().contactName }}
                    <div class="ria-muted small">
                      {{ profile.getRawValue().contactEmail }}
                    </div>
                  </div>
                </div>
                <div>
                  <div class="k">Status</div>
                  <div class="v">
                    <app-ria-status of="firm" [value]="profile.getRawValue().status" />
                  </div>
                </div>
                @if (step() > 1) {
                  <div>
                    <div class="k">Approved models</div>
                    <div class="v">{{ approvedNames().length }} of {{ models().length }}</div>
                  </div>
                  <div>
                    <div class="k">Platform fee</div>
                    <div class="v">{{ policy.getRawValue().platformFeeBps }} bps</div>
                  </div>
                }
              </div>
            </app-ria-card>
          }
        </div>

        <div>
          @switch (step()) {
            @case (0) {
              <app-ria-card
                title="Firm profile"
                sub="the legal entity and who to talk to"
                testId="step-profile"
              >
                <form [formGroup]="profile" class="form-grid">
                  <div class="field">
                    <label for="f-name">Display name</label>
                    <input id="f-name" nz-input formControlName="name" data-testid="firm-name" />
                    @if (bad(profile.controls.name)) {
                      <div class="error">Name is required.</div>
                    }
                  </div>
                  <div class="field">
                    <label for="f-legal">Legal name</label>
                    <input
                      id="f-legal"
                      nz-input
                      formControlName="legalName"
                      data-testid="firm-legal"
                    />
                    @if (bad(profile.controls.legalName)) {
                      <div class="error">Legal name is required.</div>
                    }
                  </div>
                  <div class="field">
                    <label for="f-crd">SEC CRD number</label>
                    <input id="f-crd" nz-input formControlName="crdNumber" data-testid="firm-crd" />
                    @if (bad(profile.controls.crdNumber)) {
                      <div class="error">CRD number is required.</div>
                    }
                  </div>
                  <div class="field">
                    <label for="f-contact">Contact name</label>
                    <input
                      id="f-contact"
                      nz-input
                      formControlName="contactName"
                      data-testid="firm-contact"
                    />
                    @if (bad(profile.controls.contactName)) {
                      <div class="error">Contact name is required.</div>
                    }
                  </div>
                  <div class="field">
                    <label for="f-email">Contact email</label>
                    <input
                      id="f-email"
                      nz-input
                      type="email"
                      formControlName="contactEmail"
                      data-testid="firm-email"
                    />
                    @if (bad(profile.controls.contactEmail)) {
                      <div class="error">Enter a valid email address.</div>
                    }
                  </div>
                  <div class="field">
                    <label for="f-status">Status</label>
                    <nz-select id="f-status" formControlName="status" data-testid="firm-status">
                      <nz-option nzValue="Onboarding" nzLabel="Onboarding" />
                      <nz-option nzValue="Active" nzLabel="Active" />
                      <nz-option nzValue="Suspended" nzLabel="Suspended" />
                    </nz-select>
                  </div>
                </form>
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }
            @case (1) {
              <app-ria-card
                title="Investment policy"
                sub="what accounts of this RIA may follow and trade"
                testId="step-policy"
              >
                <form [formGroup]="policy">
                  <div class="ria-row">
                    <span class="fw5">Approved models</span>
                    <span class="ria-muted small"
                      >{{ approvedNames().length }} of {{ models().length }} selected</span
                    >
                  </div>
                  <app-ria-model-picker
                    [models]="models()"
                    [selected]="approved()"
                    [derivativesAllowed]="derivatives()"
                    [optionsAllowed]="options()"
                    [loading]="modelsLoading()"
                    (selectedChange)="setApproved($event)"
                  />
                  <div class="ria-hint" style="margin: 12px 0 6px">
                    Accounts of this RIA can only follow the approved models. Models that need
                    derivatives or options stay locked while those are off.
                  </div>

                  <div class="ria-pf">
                    <div class="field">
                      <label for="p-restricted">Restricted assets</label>
                      <nz-select
                        id="p-restricted"
                        nzMode="tags"
                        nzPlaceHolder="Type a ticker and press Enter"
                        formControlName="restrictedAssets"
                        data-testid="policy-restricted"
                      ></nz-select>
                      <div class="hint">Never bought for any account of this RIA.</div>
                    </div>
                    <div class="field">
                      <label for="p-maxw">Max weight per asset (%)</label>
                      <nz-input-number
                        id="p-maxw"
                        formControlName="maxWeightPct"
                        [nzMin]="1"
                        [nzMax]="100"
                        [nzStep]="5"
                        data-testid="policy-max-weight"
                      />
                      @if (bad(policy.controls.maxWeightPct)) {
                        <div class="error">Between 1 and 100.</div>
                      }
                    </div>
                    <div class="field">
                      <label for="p-maxorder">Max order without RIA OK (USD)</label>
                      <nz-input-number
                        id="p-maxorder"
                        formControlName="maxOrderUsd"
                        [nzMin]="0"
                        [nzStep]="10000"
                        data-testid="policy-max-order"
                      />
                    </div>
                    <div class="field">
                      <label for="p-fee">Platform fee (bps / year)</label>
                      <nz-input-number
                        id="p-fee"
                        formControlName="platformFeeBps"
                        [nzMin]="0"
                        [nzMax]="500"
                        data-testid="policy-fee"
                      />
                      @if (bad(policy.controls.platformFeeBps)) {
                        <div class="error">Between 0 and 500.</div>
                      }
                    </div>
                  </div>

                  <div class="ria-sw">
                    <div class="field">
                      <label>Derivatives</label>
                      <div class="sr">
                        <nz-switch
                          formControlName="derivativesAllowed"
                          data-testid="policy-derivatives"
                        ></nz-switch>
                        <span>Perpetual futures (spot + perp models)</span>
                      </div>
                    </div>
                    <div class="field">
                      <label>Options</label>
                      <div class="sr">
                        <nz-switch
                          formControlName="optionsAllowed"
                          data-testid="policy-options"
                        ></nz-switch>
                        <span>Covered calls, cash-secured puts, collars, tail hedges</span>
                      </div>
                    </div>
                  </div>
                </form>
                <ng-container *ngTemplateOutlet="foot" />
              </app-ria-card>
            }
            @default {
              <app-ria-card
                title="Review"
                sub="everything the RIA is created with"
                testId="step-review"
              >
                <div class="ria-kvl">
                  <app-ria-kv k="Name">{{ profile.getRawValue().name }}</app-ria-kv>
                  <app-ria-kv k="Legal name">{{ profile.getRawValue().legalName }}</app-ria-kv>
                  <app-ria-kv k="SEC CRD"
                    ><span class="mono">{{ profile.getRawValue().crdNumber }}</span></app-ria-kv
                  >
                  <app-ria-kv k="Contact"
                    >{{ profile.getRawValue().contactName }} ·
                    {{ profile.getRawValue().contactEmail }}</app-ria-kv
                  >
                  <app-ria-kv k="Status"
                    ><app-ria-status of="firm" [value]="profile.getRawValue().status"
                  /></app-ria-kv>
                  <app-ria-kv k="Approved models">
                    <span class="ria-chips">
                      @for (name of approvedNames(); track name) {
                        <span class="ria-chip">{{ name }}</span>
                      } @empty {
                        <span class="ria-muted">None yet</span>
                      }
                    </span>
                  </app-ria-kv>
                  <app-ria-kv k="Restricted assets">
                    <span class="ria-chips">
                      @for (asset of policy.getRawValue().restrictedAssets; track asset) {
                        <span class="ria-chip bad">{{ asset }}</span>
                      } @empty {
                        <span class="ria-muted">None</span>
                      }
                    </span>
                  </app-ria-kv>
                  <app-ria-kv k="Max weight per asset"
                    >{{ policy.getRawValue().maxWeightPct }}%</app-ria-kv
                  >
                  <app-ria-kv k="Max order without RIA OK">{{
                    usd(policy.getRawValue().maxOrderUsd, 0)
                  }}</app-ria-kv>
                  <app-ria-kv k="Derivatives"
                    ><app-ria-pill
                      [kind]="policy.getRawValue().derivativesAllowed ? 'ok' : 'neutral'"
                      >{{
                        policy.getRawValue().derivativesAllowed ? 'Allowed' : 'Not allowed'
                      }}</app-ria-pill
                    ></app-ria-kv
                  >
                  <app-ria-kv k="Options"
                    ><app-ria-pill
                      [kind]="policy.getRawValue().optionsAllowed ? 'ok' : 'neutral'"
                      >{{
                        policy.getRawValue().optionsAllowed ? 'Allowed' : 'Not allowed'
                      }}</app-ria-pill
                    ></app-ria-kv
                  >
                  <app-ria-kv k="Platform fee"
                    >{{ num(policy.getRawValue().platformFeeBps, 0) }} bps / year</app-ria-kv
                  >
                </div>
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
          @if (step() < 2) {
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
              [disabled]="!session.isAdmin()"
              (click)="create()"
            >
              <span nz-icon nzType="check"></span>Create RIA
            </button>
          }
        </div>
      </ng-template>
    </div>
  `,
})
export class FirmWizardComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly steps: RailStep[] = STEPS;
  public readonly usd: typeof usd = usd;
  public readonly num: typeof num = num;

  public readonly step = signal<number>(0);
  public readonly saving = signal<boolean>(false);
  public readonly modelsLoading = signal<boolean>(true);
  public readonly models = signal<ModelSummary[]>([]);

  private readonly _fb: NonNullableFormBuilder = inject(NonNullableFormBuilder);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _router: Router = inject(Router);

  public readonly profile: FormGroup<ProfileForm> = this._fb.group<ProfileForm>({
    name: this._fb.control('', Validators.required),
    legalName: this._fb.control('', Validators.required),
    crdNumber: this._fb.control('', Validators.required),
    contactName: this._fb.control('', Validators.required),
    contactEmail: this._fb.control('', [Validators.required, Validators.email]),
    status: this._fb.control<FirmStatus>('Onboarding'),
  });

  public readonly policy: FormGroup<PolicyForm> = this._fb.group<PolicyForm>({
    approvedModelCodes: this._fb.control<string[]>([]),
    restrictedAssets: this._fb.control<string[]>([]),
    maxWeightPct: this._fb.control(60, [
      Validators.required,
      Validators.min(1),
      Validators.max(100),
    ]),
    maxOrderUsd: this._fb.control(250000, [Validators.required, Validators.min(0)]),
    derivativesAllowed: this._fb.control(false),
    optionsAllowed: this._fb.control(false),
    platformFeeBps: this._fb.control(25, [
      Validators.required,
      Validators.min(0),
      Validators.max(500),
    ]),
  });

  public readonly approved = signal<string[]>([]);
  public readonly derivatives = toSignal(this.policy.controls.derivativesAllowed.valueChanges, {
    initialValue: false,
  });
  public readonly options = toSignal(this.policy.controls.optionsAllowed.valueChanges, {
    initialValue: false,
  });

  public readonly approvedNames = computed<string[]>(() => {
    const codes: string[] = this.approved();
    return this.models()
      .filter((m) => codes.includes(m.code))
      .map((m) => m.name);
  });

  constructor() {
    // models that need derivatives or options drop out of the approved list when those get switched off
    this.policy.controls.derivativesAllowed.valueChanges
      .pipe(takeUntilDestroyed())
      .subscribe(() => this.pruneModels());
    this.policy.controls.optionsAllowed.valueChanges
      .pipe(takeUntilDestroyed())
      .subscribe(() => this.pruneModels());
  }

  ngOnInit(): void {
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
  }

  public bad(control: AbstractControl): boolean {
    return control.invalid && (control.dirty || control.touched);
  }

  public allowed(model: ModelSummary): boolean {
    if (model.requiresOptions && !this.options()) {
      return false;
    }
    return !model.requiresDerivatives || this.derivatives();
  }

  public setApproved(codes: string[]): void {
    this.approved.set(codes);
    this.policy.controls.approvedModelCodes.setValue(codes);
  }

  /** Drops approved models that need derivatives or options once those are switched off. */
  public pruneModels(): void {
    this.setApproved(
      this.approved().filter((code) => {
        const model: ModelSummary | undefined = this.models().find((m) => m.code === code);
        return !model || this.allowed(model);
      }),
    );
  }

  public back(): void {
    this.step.update((s) => Math.max(0, s - 1));
  }

  public next(): void {
    const form: FormGroup = this.step() === 0 ? this.profile : this.policy;
    this.pruneModels();
    if (form.invalid) {
      form.markAllAsTouched();
      return;
    }
    this.step.update((s) => s + 1);
  }

  public create(): void {
    if (this.profile.invalid || this.policy.invalid) {
      this.profile.markAllAsTouched();
      this.policy.markAllAsTouched();
      return;
    }
    const profile: ReturnType<FormGroup<ProfileForm>['getRawValue']> = this.profile.getRawValue();
    const policy: ReturnType<FormGroup<PolicyForm>['getRawValue']> = this.policy.getRawValue();
    const body: FirmRequest = {
      name: profile.name.trim(),
      legalName: profile.legalName.trim(),
      crdNumber: profile.crdNumber.trim(),
      contactName: profile.contactName.trim(),
      contactEmail: profile.contactEmail.trim(),
      platformFeeBps: policy.platformFeeBps,
      status: profile.status,
      policy: {
        approvedModelCodes: policy.approvedModelCodes,
        restrictedAssets: policy.restrictedAssets.map((a) => a.trim().toUpperCase()),
        maxWeightPerAsset: policy.maxWeightPct / 100,
        maxOrderUsdWithoutRiaApproval: policy.maxOrderUsd,
        derivativesAllowed: policy.derivativesAllowed,
        optionsAllowed: policy.optionsAllowed,
      },
    };
    this.saving.set(true);
    this._api.createFirm(body).subscribe({
      next: (firm: FirmDetail) => {
        this.saving.set(false);
        this.session.success(`RIA ${firm.name} created.`);
        void this._router.navigate(['/orbit/firms', firm.id]);
      },
      error: (err: unknown) => {
        this.saving.set(false);
        this.session.fail(err, 'Could not create the RIA.');
      },
    });
  }
}
