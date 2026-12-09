// Copied from Katalepsis Rest/ClientApp/src/app/ria/firms/firm-detail.component.ts at commit 9847e4f.
import { DatePipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { forkJoin, of } from 'rxjs';
import { catchError } from 'rxjs/operators';
import { ResearchUtcPipe } from '../shared/utc.pipe';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzEmptyModule } from 'ng-zorro-antd/empty';
import { NzIconModule } from 'ng-zorro-antd/icon';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { RiaApiService } from '../api/ria-api.service';
import {
  AccountSummary,
  AuditEvent,
  FirmDetail,
  FirmRequest,
  FirmStatus,
  ModelKind,
  ModelSummary,
  ProposalSummary,
  FeeSummary,
  TaxSummary,
} from '../models/ria.models';
import { activityTimeline } from '../shared/ria-activity';
import {
  ACCOUNT_TYPE_LABELS,
  MODEL_KINDS,
  MODEL_KIND_HEX,
  MODEL_KIND_LABELS,
  RIA_DATE_FORMAT,
  dateTime,
  pct,
  pp,
  usd,
  usdCompact,
} from '../shared/ria-format';
import {
  RiaCardComponent,
  RiaDriftComponent,
  RiaEmptyComponent,
  RiaEntityComponent,
  RiaKpiComponent,
  RiaKvComponent,
  RiaPageHeadComponent,
  RiaPillComponent,
  RiaStatusComponent,
  RiaTimelineComponent,
  TimelineItem,
} from '../shared/ria-kit.components';
import { RiaModelPickerComponent } from '../shared/ria-model-picker.component';
import { RiaPromptService } from '../shared/ria-prompt.service';
import { RiaSessionService } from '../shared/ria-session.service';

interface PolicyGroup {
  kind: ModelKind;
  label: string;
  color: string;
  names: string[];
  of: number;
}

/** One RIA: KPIs, its accounts with drift, profile and activity, and the investment policy by model kind. */
@Component({
  selector: 'app-ria-firm-detail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    DatePipe,
    RouterModule,
    NzButtonModule,
    NzEmptyModule,
    NzIconModule,
    NzSkeletonModule,
    ResearchUtcPipe,
    RiaCardComponent,
    RiaDriftComponent,
    RiaEmptyComponent,
    RiaEntityComponent,
    RiaKpiComponent,
    RiaKvComponent,
    RiaPageHeadComponent,
    RiaPillComponent,
    RiaStatusComponent,
    RiaTimelineComponent,
    RiaModelPickerComponent,
  ],
  template: `
    <div data-testid="firm-detail">
      @if (loading()) {
        <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 8 }" />
      } @else if (notFound()) {
        <nz-empty nzNotFoundContent="This RIA does not exist." />
      } @else if (firm(); as firm) {
        <app-ria-page-head [title]="firm.name" testId="firm-name">
          <a eyebrow [routerLink]="['/orbit']">RIAs</a>
          <ng-container pills>
            <app-ria-status of="firm" [value]="firm.status" />
            @if (firm.isDemo) {
              <app-ria-pill kind="demo" testId="demo-tag">Demo</app-ria-pill>
            }
          </ng-container>
          <ng-container meta>
            <span>{{ firm.legalName || firm.name }}</span>
            @if (firm.crdNumber) {
              <span
                >SEC CRD <span class="mono">{{ firm.crdNumber }}</span></span
              >
            }
            @if (firm.contactName || firm.contactEmail) {
              <span
                >{{ firm.contactName }}
                @if (firm.contactName && firm.contactEmail) {
                  ·
                }
                {{ firm.contactEmail }}</span
              >
            }
          </ng-container>
          <ng-container actions>
            @if (session.isAdmin()) {
              <button
                nz-button
                data-testid="toggle-status"
                [nzDanger]="firm.status === 'Active'"
                [nzLoading]="saving()"
                (click)="setStatus(firm.status === 'Active' ? 'Suspended' : 'Active')"
              >
                <span nz-icon [nzType]="firm.status === 'Active' ? 'stop' : 'play-circle'"></span
                >{{ firm.status === 'Active' ? 'Suspend' : 'Activate' }}
              </button>
              <button
                nz-button
                nzDanger
                data-testid="delete-firm"
                [nzLoading]="deleting()"
                [disabled]="saving() || deleting()"
                (click)="remove()"
              >
                <span nz-icon nzType="delete"></span>Delete
              </button>
            }
            @if (session.canWrite()) {
              <a
                nz-button
                nzType="primary"
                data-testid="add-account"
                [routerLink]="['/orbit/accounts/new']"
                [queryParams]="{ firmId: firm.id }"
              >
                <span nz-icon nzType="plus"></span>Add account
              </a>
            }
          </ng-container>
        </app-ria-page-head>

        <div class="ria-kpis">
          <app-ria-kpi
            testId="kpi-accounts"
            label="Accounts"
            [value]="firm.accountCount"
            [accent]="true"
            [hint]="invested() + ' invested'"
          />
          <app-ria-kpi
            testId="kpi-aum"
            label="Assets under management"
            [value]="usdCompact(firm.aumUsd)"
            [hint]="usd(firm.aumUsd)"
          />
          @if (tax(); as t) {
            <app-ria-kpi
              testId="kpi-harvest"
              label="Losses available to harvest"
              [value]="usdCompact(t.harvestableLossUsd)"
              [hint]="'about ' + usdCompact(t.estimatedTaxSavingUsd) + ' of tax saved'"
            />
          }
          <app-ria-kpi
            testId="kpi-out-of-band"
            label="Out of band"
            [value]="outOfBand().length"
            [tone]="outOfBand().length ? 'bad' : 'good'"
            [accent]="true"
            [hint]="outOfBandHint()"
          />
          <app-ria-kpi
            testId="kpi-pending"
            label="Pending proposals"
            [value]="pending().length"
            [tone]="pending().length ? 'warn' : ''"
            [accent]="true"
            [hint]="pendingHint()"
          />
          <app-ria-kpi
            testId="kpi-models"
            label="Approved models"
            [value]="approvedCount()"
            [hint]="'of ' + models().length + ' in the catalogue'"
          />
        </div>

        <div class="ria-main">
          <div>
            <app-ria-card
              title="Accounts (SMAs)"
              [sub]="accountsSub()"
              [flush]="true"
              testId="accounts-card"
            >
              @if (firm.accounts.length) {
                <table class="ria-rt dense">
                  <thead>
                    <tr>
                      <th>Account</th>
                      <th>Mode</th>
                      <th>Model</th>
                      <th class="num">NAV</th>
                      <th>Max drift</th>
                      <th>Status</th>
                      <th>Last rebalance</th>
                      <th></th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (account of firm.accounts; track account.id) {
                      <tr
                        [class.flag]="account.driftStatus === 'OutOfBand'"
                        [attr.data-testid]="'account-row-' + account.id"
                      >
                        <td>
                          <app-ria-entity [name]="account.name">
                            {{ accountTypes[account.accountType] }}
                            @if (account.isHalted) {
                              · <span class="neg">halted</span>
                            }
                            @if (account.isDemo) {
                              · demo
                            }
                          </app-ria-entity>
                        </td>
                        <td>
                          <app-ria-status of="mode" [value]="account.mode" />
                        </td>
                        <td>
                          @if (account.modelId) {
                            <a class="ria-dark" [routerLink]="['/orbit/models', account.modelId]">{{
                              account.modelName
                            }}</a>
                          } @else {
                            <span class="ria-muted">—</span>
                          }
                        </td>
                        <td class="num">{{ usd(account.navUsd) }}</td>
                        <td>
                          <app-ria-drift
                            [pp]="account.modelId ? account.maxDriftPp : null"
                            [status]="account.driftStatus"
                          />
                        </td>
                        <td>
                          <app-ria-status of="drift" [value]="account.driftStatus" />
                        </td>
                        <td [class.ria-muted]="!account.lastRebalanceAt">
                          {{
                            account.lastRebalanceAt
                              ? (account.lastRebalanceAt | researchUtc | date: 'MM-dd-yyyy')
                              : 'Not yet'
                          }}
                        </td>
                        <td class="act">
                          <a [routerLink]="['/orbit/accounts', account.id]"
                            >Open <span nz-icon nzType="right"></span
                          ></a>
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              } @else {
                <app-ria-empty>No accounts yet.</app-ria-empty>
              }
            </app-ria-card>

            <div class="ria-grid2">
              <app-ria-card title="Firm profile" testId="firm-profile">
                <div class="ria-kvl">
                  <app-ria-kv k="Legal name">{{ firm.legalName || '—' }}</app-ria-kv>
                  <app-ria-kv k="SEC CRD"
                    ><span class="mono">{{ firm.crdNumber || '—' }}</span></app-ria-kv
                  >
                  <app-ria-kv k="Contact">{{ firm.contactName || '—' }}</app-ria-kv>
                  <app-ria-kv k="Email">{{ firm.contactEmail || '—' }}</app-ria-kv>
                  <app-ria-kv k="Platform fee">{{ feeText(firm.platformFeeBps) }}</app-ria-kv>
                  <app-ria-kv k="Status"
                    ><app-ria-status of="firm" [value]="firm.status"
                  /></app-ria-kv>
                </div>
              </app-ria-card>
              <app-ria-card title="Activity" testId="firm-activity">
                <app-ria-timeline [items]="activity()" />
              </app-ria-card>
            </div>
          </div>

          <div>
            <app-ria-card title="Investment policy" testId="firm-policy">
              @if (session.isAdmin() && !editingModels()) {
                <button
                  nz-button
                  nzType="link"
                  nzSize="small"
                  extra
                  data-testid="edit-models"
                  [disabled]="saving() || deleting()"
                  (click)="editModels()"
                >
                  Edit models
                </button>
              }
              <div class="ria-plabel">
                Approved models
                <span class="n"
                  >{{ editingModels() ? draftCodes().length : approvedCount() }} of
                  {{ models().length }}</span
                >
              </div>
              @if (editingModels()) {
                <div data-testid="firm-models-editor">
                  <app-ria-model-picker
                    [models]="models()"
                    [selected]="draftCodes()"
                    [derivativesAllowed]="firm.policy.derivativesAllowed"
                    [optionsAllowed]="firm.policy.optionsAllowed"
                    [locked]="followedCodes()"
                    (selectedChange)="draftCodes.set($event)"
                  />
                  <div class="ria-hint" style="margin: 12px 0 6px">
                    Accounts of this RIA can only follow the approved models. A model an account
                    follows stays approved.
                  </div>
                  <div class="ria-row">
                    <button
                      nz-button
                      nzType="primary"
                      nzSize="small"
                      data-testid="save-models"
                      [nzLoading]="saving()"
                      [disabled]="saving()"
                      (click)="saveModels()"
                    >
                      Save
                    </button>
                    <button
                      nz-button
                      nzSize="small"
                      data-testid="cancel-models"
                      [disabled]="saving()"
                      (click)="editingModels.set(false)"
                    >
                      Cancel
                    </button>
                  </div>
                </div>
              } @else {
                <div data-testid="firm-approved-models">
                  @for (group of policyGroups(); track group.kind) {
                    <div
                      class="ria-pg"
                      [class.none]="!group.names.length"
                      [style.--k]="group.color"
                    >
                      <div class="pgh">
                        <span class="kd"></span>{{ group.label }}
                        <span class="n">{{ group.names.length }} of {{ group.of }}</span>
                      </div>
                      <div class="ria-chips">
                        @for (name of group.names; track name) {
                          <span class="ria-chip">{{ name }}</span>
                        } @empty {
                          <span class="ria-chip">None approved</span>
                        }
                      </div>
                    </div>
                  }
                  @for (code of unknownCodes(); track code) {
                    <span class="ria-chip code">{{ code }}</span>
                  }
                </div>
              }
              <div class="ria-pdiv"></div>
              <div class="ria-kvl">
                <app-ria-kv k="Restricted assets">
                  <span class="ria-chips">
                    @for (asset of firm.policy.restrictedAssets; track asset) {
                      <span class="ria-chip bad">{{ asset }}</span>
                    } @empty {
                      <span class="ria-muted">None</span>
                    }
                  </span>
                </app-ria-kv>
                <app-ria-kv k="Max weight per asset">{{
                  pct(firm.policy.maxWeightPerAsset, 0)
                }}</app-ria-kv>
                <app-ria-kv k="Max order without RIA OK">{{
                  usd(firm.policy.maxOrderUsdWithoutRiaApproval)
                }}</app-ria-kv>
                <app-ria-kv k="Derivatives"
                  ><app-ria-pill [kind]="firm.policy.derivativesAllowed ? 'ok' : 'neutral'">{{
                    firm.policy.derivativesAllowed ? 'Allowed' : 'Not allowed'
                  }}</app-ria-pill></app-ria-kv
                >
                <app-ria-kv k="Options"
                  ><app-ria-pill [kind]="firm.policy.optionsAllowed ? 'ok' : 'neutral'">{{
                    firm.policy.optionsAllowed ? 'Allowed' : 'Not allowed'
                  }}</app-ria-pill></app-ria-kv
                >
              </div>
            </app-ria-card>
          </div>
        </div>
      }
    </div>
  `,
})
export class FirmDetailComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);
  public readonly usd: typeof usd = usd;
  public readonly usdCompact: typeof usdCompact = usdCompact;
  public readonly pct: typeof pct = pct;
  public readonly dateFormat: string = RIA_DATE_FORMAT;
  public readonly tax = signal<TaxSummary | null>(null);
  public readonly fee = signal<FeeSummary['firms'][number] | null>(null);

  public feeText(bps: number): string {
    const f: FeeSummary['firms'][number] | null = this.fee();
    return f
      ? `${bps} bps · about ${usdCompact(f.yearlyUsd)} a year · ${usdCompact(f.accruedThisQuarterUsd)} accrued this quarter`
      : `${bps} bps`;
  }
  public readonly accountTypes: typeof ACCOUNT_TYPE_LABELS = ACCOUNT_TYPE_LABELS;

  public readonly firm = signal<FirmDetail | null>(null);
  public readonly models = signal<ModelSummary[]>([]);
  public readonly proposals = signal<ProposalSummary[]>([]);
  public readonly audit = signal<AuditEvent[]>([]);
  public readonly loading = signal<boolean>(true);
  public readonly notFound = signal<boolean>(false);
  public readonly saving = signal<boolean>(false);
  public readonly deleting = signal<boolean>(false);
  public readonly editingModels = signal<boolean>(false);
  /** Approved model codes while editing; applied on Save. */
  public readonly draftCodes = signal<string[]>([]);

  private readonly accounts = computed<AccountSummary[]>(() => this.firm()?.accounts ?? []);
  public readonly invested = computed<number>(
    () => this.accounts().filter((a) => a.stage === 'Invested').length,
  );
  public readonly outOfBand = computed<AccountSummary[]>(() =>
    [...this.accounts()]
      .filter((a) => a.driftStatus === 'OutOfBand')
      .sort((a, b) => Math.abs(b.maxDriftPp) - Math.abs(a.maxDriftPp)),
  );
  public readonly pending = computed<ProposalSummary[]>(() => {
    const ids: Set<number> = new Set(this.accounts().map((a) => a.id));
    return this.proposals().filter((p) => p.status === 'PendingApproval' && ids.has(p.accountId));
  });
  /** Codes of the models the firm's accounts follow right now: they cannot be removed from the policy here. */
  public readonly followedCodes = computed<string[]>(() =>
    [
      ...new Set(
        this.accounts()
          .map((a) => a.modelCode)
          .filter((c): c is string => !!c),
      ),
    ].sort(),
  );
  public readonly approvedCount = computed<number>(() => {
    const codes: Set<string> = new Set(this.models().map((m) => m.code));
    return (this.firm()?.policy.approvedModelCodes ?? []).filter((c) => codes.has(c)).length;
  });
  public readonly policyGroups = computed<PolicyGroup[]>(() => {
    const approved: Set<string> = new Set(this.firm()?.policy.approvedModelCodes ?? []);
    return MODEL_KINDS.map((kind: ModelKind): PolicyGroup => {
      const ofKind: ModelSummary[] = this.models().filter((m) => m.kind === kind);
      return {
        kind,
        label: MODEL_KIND_LABELS[kind],
        color: MODEL_KIND_HEX[kind],
        names: ofKind.filter((m) => approved.has(m.code)).map((m) => m.name),
        of: ofKind.length,
      };
    });
  });
  /** Approved codes the catalogue does not know (e.g. before the first sync): shown as raw codes. */
  public readonly unknownCodes = computed<string[]>(() => {
    const codes: Set<string> = new Set(this.models().map((m) => m.code));
    return (this.firm()?.policy.approvedModelCodes ?? []).filter((c) => !codes.has(c));
  });
  public readonly activity = computed<TimelineItem[]>(() =>
    activityTimeline(this.audit(), dateTime),
  );

  private readonly _route: ActivatedRoute = inject(ActivatedRoute);
  private readonly _router: Router = inject(Router);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _prompt: RiaPromptService = inject(RiaPromptService);

  ngOnInit(): void {
    this.load();
  }

  public outOfBandHint(): string {
    const worst: AccountSummary | undefined = this.outOfBand()[0];
    return worst ? `${worst.name} · ${pp(worst.maxDriftPp)}` : 'all accounts within their band';
  }

  public pendingHint(): string {
    const first: ProposalSummary | undefined = this.pending()[0];
    if (!first) {
      return 'none waiting';
    }
    return `needs approval · #${first.id}`;
  }

  public accountsSub(): string {
    const n: number = this.accounts().length;
    return `${n} account${n === 1 ? '' : 's'} · ${this.outOfBand().length} out of band`;
  }

  public load(): void {
    const id: number = Number(this._route.snapshot.paramMap.get('id'));
    this._api.feeSummary(id).subscribe({
      next: (f: FeeSummary) => this.fee.set(f.firms.find((x) => x.firmId === id) ?? null),
      // Quiet: the row then shows only the rate.
      error: () => this.fee.set(null),
    });
    this._api.taxSummary(id).subscribe({
      next: (t: TaxSummary) => this.tax.set(t),
      // Quiet: without the summary the tile is simply not shown.
      error: () => this.tax.set(null),
    });
    this.loading.set(true);
    forkJoin({
      firm: this._api.firm(id),
      models: this._api.models().pipe(catchError(() => of<ModelSummary[]>([]))),
      proposals: this._api.proposals().pipe(catchError(() => of<ProposalSummary[]>([]))),
      audit: this._api.audit('Firm', id).pipe(catchError(() => of<AuditEvent[]>([]))),
    }).subscribe({
      next: (result) => {
        this.firm.set(result.firm);
        this.models.set(result.models);
        this.proposals.set(result.proposals);
        this.audit.set(result.audit);
        this.loading.set(false);
      },
      error: (err: unknown) => {
        this.loading.set(false);
        if (this.session.isNotFound(err)) {
          this.notFound.set(true);
          return;
        }
        this.session.fail(err, 'Could not load the RIA.');
      },
    });
  }

  public setStatus(status: FirmStatus): void {
    const firm: FirmDetail | null = this.firm();
    if (!firm) {
      return;
    }
    this.save({ ...this.body(firm), status }, 'Could not change the RIA status.');
  }

  public editModels(): void {
    this.draftCodes.set([...(this.firm()?.policy.approvedModelCodes ?? [])]);
    this.editingModels.set(true);
  }

  /** PUT firms/{id} with the current firm and the drafted approved models (every other policy field unchanged). */
  public saveModels(): void {
    const firm: FirmDetail | null = this.firm();
    if (!firm) {
      return;
    }
    const codes: string[] = [...new Set([...this.draftCodes(), ...this.followedCodes()])];
    this.save(
      {
        ...this.body(firm),
        policy: { ...firm.policy, approvedModelCodes: codes },
      },
      'Could not save the approved models.',
      () => {
        this.editingModels.set(false);
        this.session.success('Approved models saved.');
      },
    );
  }

  /** The firm as a PUT body: the API takes the whole firm on every update. */
  private body(firm: FirmDetail): FirmRequest {
    return {
      name: firm.name,
      legalName: firm.legalName,
      crdNumber: firm.crdNumber,
      contactName: firm.contactName,
      contactEmail: firm.contactEmail,
      platformFeeBps: firm.platformFeeBps,
      status: firm.status,
      policy: firm.policy,
    };
  }

  private save(body: FirmRequest, failure: string, done?: () => void): void {
    const firm: FirmDetail | null = this.firm();
    if (!firm) {
      return;
    }
    this.saving.set(true);
    this._api.updateFirm(firm.id, body).subscribe({
      next: (updated: FirmDetail) => {
        this.saving.set(false);
        this.firm.set(updated);
        done?.();
      },
      error: (err: unknown) => {
        this.saving.set(false);
        this.session.fail(err, failure);
      },
    });
  }

  /** Hard delete of the RIA and all its accounts (Admin). The API refuses while an account has a proposal in flight. */
  public async remove(): Promise<void> {
    const firm: FirmDetail | null = this.firm();
    if (!firm) {
      return;
    }
    const n: number = firm.accountCount;
    const ok: string | null = await this._prompt.ask({
      title: `Delete ${firm.name}`,
      message: `Deletes the RIA${
        n ? ` and its ${n} account${n === 1 ? '' : 's'}` : ''
      } with their proposals, orders and history. This cannot be undone.`,
      okText: 'Delete RIA',
      confirmWord: 'DELETE',
      confirmOnly: true,
      danger: true,
    });
    if (ok === null) {
      return;
    }
    this.deleting.set(true);
    this._api.deleteFirm(firm.id).subscribe({
      next: () => {
        this.deleting.set(false);
        this.session.success(`${firm.name} was deleted.`);
        void this._router.navigate(['/orbit']);
      },
      error: (err: unknown) => {
        this.deleting.set(false);
        this.session.fail(err, 'Could not delete the RIA.');
      },
    });
  }
}
