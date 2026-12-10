import { DatePipe } from '@angular/common';
import { REVIEW_LABEL, RESULT_COLOR, WalletScreening, resultLabel } from '../compliance/models';
import { EditName } from '../shared/edit-name';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { FormControl, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { NzAlertModule } from 'ng-zorro-antd/alert';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzFormModule } from 'ng-zorro-antd/form';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzModalModule } from 'ng-zorro-antd/modal';
import { NzPopconfirmModule } from 'ng-zorro-antd/popconfirm';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzTableModule } from 'ng-zorro-antd/table';
import { NzTagModule } from 'ng-zorro-antd/tag';
import { LiveService } from '../core/live.service';
import { Observable, combineLatest, of } from 'rxjs';
import { toObservable } from '@angular/core/rxjs-interop';
import { ConnectionsApi, Venue } from '../connections/connections.api';
import { FORMAT_PIPES } from '../shared/format';
import { keptData, pageData } from '../shared/page-data';
import { PageHead } from '../shared/page-head';
import { FundTabs } from './fund-tabs';
import { FundsApi } from './funds.api';

interface KeyForm {
  managerId: FormControl<number | null>;
  venue: FormControl<Venue | null>;
  label: FormControl<string>;
  apiKey: FormControl<string>;
  apiSecret: FormControl<string>;
  passphrase: FormControl<string>;
}

const STATE_COLOR = { Live: 'green', Failed: 'red', Pending: 'blue', Disabled: 'default' } as const;

/** The read-only venue keys a fund's managers are read through. Admin only. */
@Component({
  selector: 'app-fund-connections-page',
  imports: [DatePipe, EditName, ReactiveFormsModule, NzAlertModule, NzButtonModule, NzFormModule, NzInputModule, NzModalModule, NzPopconfirmModule, NzSelectModule, NzTableModule, NzTagModule, PageHead, FundTabs, ...FORMAT_PIPES],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (page.failed()) {
      <nz-alert nzType="error" nzMessage="Could not load the fund." nzShowIcon />
    }
    @if (page.data(); as d) {
      <app-page-head [crumbs]="[{ label: d.fund.name, link: ['/funds', d.fund.id] }, { label: 'Connections' }]" [title]="d.fund.name" [renameUrl]="'/api/funds/' + d.fund.id + '/name'" renameWhat="the fund" [demo]="d.fund.isDemo" sub="Read-only venue keys" [showFilter]="false" />
      <app-fund-tabs [fundId]="d.fund.id" />
      @if (error(); as message) {
        <nz-alert nzType="error" [nzMessage]="message" nzShowIcon nzCloseable (nzOnClose)="error.set(null)" style="display:block;margin-bottom:14px" />
      }
      @if (connections.failed()) {
        <nz-alert nzType="error" nzMessage="Could not load the connections." nzShowIcon [nzAction]="retry" style="display:block;margin-bottom:14px" data-testid="connections-failed" />
        <ng-template #retry><button nz-button nzSize="small" (click)="reload()">Try again</button></ng-template>
      }
      @if (data(); as c) {
        @if (c.managers.length === 0) {
          <nz-alert nzType="info" nzShowIcon nzMessage="This fund's positions do not come from venues, so it has no connections." style="display:block;margin-bottom:14px" />
        } @else if (!c.canAddKeys) {
          <nz-alert nzType="warning" nzShowIcon nzMessage="The master key is not configured on the server, so keys cannot be stored yet." style="display:block;margin-bottom:14px" />
        }
        <div class="panel">
          <h3>
            Connections
            <span class="hint">Positions are read every few seconds, deposits and withdrawals every ten minutes. One manager can have any number of keys and wallets. A key that can trade or withdraw is refused.</span>
            <button nz-button nzType="primary" nzSize="small" style="margin-left:12px" [disabled]="!c.canAddKeys || c.managers.length === 0" (click)="open()" data-testid="add-key">Add a key or wallet</button>
          </h3>
          <nz-table [nzData]="c.connections" nzTemplateMode [nzShowPagination]="false" nzSize="small" data-testid="connections-table">
            <thead>
              <tr><th>Manager</th><th>Venue</th><th>Label</th><th>Key or address</th><th>State</th><th>Last read</th><th class="num">Positions</th><th class="num" style="white-space:normal;min-width:84px">Value from positions</th><th class="num" style="white-space:normal;min-width:84px">Value the venue states</th><th></th></tr>
            </thead>
            <tbody>
              @for (row of c.connections; track row.id) {
                <tr>
                  <td><b>{{ row.manager }}</b> <span style="color:var(--kft-text-3)">· {{ row.sleeve }}</span></td>
                  <td>{{ row.venueName }}</td>
                  <td><app-edit-name [value]="row.label" [url]="'/api/connections/' + row.id + '/label'" what="this key or wallet" [maxlength]="100" /></td>
                  <td class="nowrap">…{{ row.keyHint }} @if (!row.permissionsVerified) {<nz-tag nzColor="orange">Permissions unverified</nz-tag>}@if (row.screening; as screened) {<div style="margin-top:3px"><nz-tag [nzColor]="screenColor[screened.state]" [title]="'Sanctions screening: ' + screened.summary" data-testid="wallet-screening">{{ screenLabel(screened) }}</nz-tag></div>}</td>
                  <td>
                    <nz-tag [nzColor]="stateColor[row.state]">{{ row.state }}</nz-tag>
                    @if (row.lastError) {
                      <div style="color:#cf1322;font-size:12px;min-width:170px;max-width:260px">{{ row.lastError }}</div>
                    }
                    @for (note of row.notes; track note) {
                      <div style="color:#ad6800;font-size:12px;min-width:170px;max-width:260px">{{ note }}</div>
                    }
                    @if (row.transfersError) {
                      <div style="color:#ad6800;font-size:12px;min-width:170px;max-width:260px">Deposits and withdrawals are not being read: {{ row.transfersError }}</div>
                    }
                  </td>
                  <td class="nowrap">{{ row.lastSuccessAt ? (row.lastSuccessAt | date: 'MM-dd-yyyy HH:mm' : 'UTC') : 'Never' }}</td>
                  <td class="num">{{ row.positions }}</td>
                  <td class="num">{{ row.computedNavUsd | usd: 2 }}</td>
                  <td class="num" [class.down]="gap(row.computedNavUsd, row.reportedEquityUsd)">{{ row.reportedEquityUsd | usd: 2 }}</td>
                  <td class="nowrap">
                    @if (row.state !== 'Disabled') {
                      <a (click)="act(api.sync(row.id))">Read now</a>
                      <a style="margin-left:12px" (click)="act(api.setEnabled(row.id, false))">Switch off</a>
                    } @else {
                      <a (click)="act(api.setEnabled(row.id, true))">Switch on</a>
                    }
                    <a style="margin-left:12px;color:#cf1322" nz-popconfirm nzPopconfirmTitle="Remove this key? Its positions leave the manager's book; history stays." nzOkText="Remove" (nzOnConfirm)="act(api.remove(row.id))">Remove</a>
                  </td>
                </tr>
              }
              @if (c.connections.length === 0) {
                <tr><td colspan="10" style="text-align:center;color:var(--kft-text-3);padding:28px">No keys or wallets yet.</td></tr>
              }
            </tbody>
          </nz-table>
          <p style="color:var(--kft-text-3);font-size:12px;margin:10px 0 0">The two values should be close. A red figure means they differ by more than 1%, so part of the account is not being read.</p>
        </div>

        <nz-modal [nzVisible]="adding()" [nzWidth]="640" nzTitle="Add a read-only key or a wallet address" nzOkText="Check and save" [nzOkLoading]="saving()" [nzOkDisabled]="form.invalid || incomplete()" (nzOnOk)="submit()" (nzOnCancel)="adding.set(false)">
          <ng-container *nzModalContent>
            <form nz-form nzLayout="vertical" [formGroup]="form" autocomplete="off">
              @if (formError(); as message) {
                <nz-alert nzType="error" [nzMessage]="message" nzShowIcon style="display:block;margin-bottom:14px" />
              }
              <nz-form-item>
                <nz-form-label>Manager</nz-form-label>
                <nz-select formControlName="managerId" style="width:100%" data-testid="key-manager">
                  @for (m of c.managers; track m.id) {
                    <nz-option [nzValue]="m.id" [nzLabel]="m.name + ' · ' + m.sleeve" />
                  }
                </nz-select>
              </nz-form-item>
              <nz-form-item>
                <nz-form-label>Venue</nz-form-label>
                <!-- The list is as wide as its longest name: a wallet's entry names every chain it reads. -->
                <nz-select formControlName="venue" style="width:100%" [nzDropdownMatchSelectWidth]="false" nzPlaceHolder="Choose an exchange or a wallet" data-testid="key-venue">
                  @for (v of c.venues; track v.venue) {
                    <nz-option [nzValue]="v.venue" [nzLabel]="v.name" />
                  }
                </nz-select>
              </nz-form-item>
              <nz-form-item><nz-form-label>Label</nz-form-label><input nz-input formControlName="label" placeholder="Main account" maxlength="100" /></nz-form-item>
              @if (usesAddress()) {
                <nz-form-item><nz-form-label>Wallet address</nz-form-label><input nz-input formControlName="apiKey" autocomplete="off" placeholder="Paste the address" data-testid="key-api-key" /></nz-form-item>
                <p style="color:var(--kft-text-3);font-size:12px;margin:0">These accounts are public on their chain. Only the address is needed, and nothing can be traded or withdrawn through it.</p>
              } @else {
                <nz-form-item><nz-form-label>API key</nz-form-label><input nz-input formControlName="apiKey" autocomplete="off" data-testid="key-api-key" /></nz-form-item>
                <nz-form-item><nz-form-label>API secret</nz-form-label><input nz-input type="password" formControlName="apiSecret" autocomplete="new-password" data-testid="key-api-secret" /></nz-form-item>
                @if (needsPassphrase()) {
                  <nz-form-item><nz-form-label>Passphrase</nz-form-label><input nz-input type="password" formControlName="passphrase" autocomplete="new-password" /></nz-form-item>
                }
                <p style="color:var(--kft-text-3);font-size:12px;margin:0">The key is checked with the venue before it is saved, stored encrypted, and never shown again.</p>
              }
            </form>
          </ng-container>
        </nz-modal>
      }
    }
  `,
})
export class FundConnectionsPage {
  protected readonly api = inject(ConnectionsApi);
  private readonly funds = inject(FundsApi);

  protected readonly stateColor = STATE_COLOR;
  protected readonly screenColor = RESULT_COLOR;

  /** The wallet's screening result in a word or two; a flag someone has already decided about says so. */
  protected screenLabel(screened: WalletScreening): string {
    return screened.state === 'Flagged' && screened.review !== 'Open' ? `Sanctioned · ${REVIEW_LABEL[screened.review].toLowerCase()}` : resultLabel(screened);
  }
  protected readonly page = pageData((params) => this.funds.overview(Number(params.get('fundId')), 'All'));
  protected readonly error = signal<string | null>(null);
  protected readonly formError = signal<string | null>(null);
  protected readonly adding = signal(false);
  protected readonly saving = signal(false);
  private readonly version = signal(0);
  private readonly fundId = computed(() => this.page.data()?.fund.id ?? null);

  protected readonly connections = keptData(
    toObservable(this.fundId),
    combineLatest([toObservable(this.version), toObservable(inject(LiveService).tick)]),
    (fundId) => (fundId === null ? of(null) : this.api.list(fundId)),
    (fundId) => fundId,
  );
  protected readonly data = this.connections.data;

  protected readonly form = new FormGroup<KeyForm>({
    managerId: new FormControl<number | null>(null, { validators: [Validators.required] }),
    venue: new FormControl<Venue | null>(null, { validators: [Validators.required] }),
    label: new FormControl('Main account', { nonNullable: true, validators: [Validators.required] }),
    apiKey: new FormControl('', { nonNullable: true, validators: [Validators.required] }),
    apiSecret: new FormControl('', { nonNullable: true }),
    passphrase: new FormControl('', { nonNullable: true }),
  });
  private readonly venue = toSignal(this.form.controls.venue.valueChanges, { initialValue: null });
  protected readonly usesAddress = computed(() => this.data()?.venues.find((v) => v.venue === this.venue())?.usesAddress ?? false);
  private readonly secret = toSignal(this.form.controls.apiSecret.valueChanges, { initialValue: '' });
  /** A key needs its secret; a wallet address has none. */
  protected readonly incomplete = computed(() => !this.usesAddress() && this.secret().trim() === '');
  protected readonly needsPassphrase = computed(() => this.data()?.venues.find((v) => v.venue === this.venue())?.needsPassphrase ?? false);

  protected open(): void {
    const c = this.data();
    this.form.reset({ managerId: c?.managers[0]?.id ?? null, venue: c?.venues[0]?.venue ?? null, label: 'Main account', apiKey: '', apiSecret: '', passphrase: '' });
    this.formError.set(null);
    this.adding.set(true);
  }

  protected submit(): void {
    const value = this.form.getRawValue();
    this.saving.set(true);
    this.formError.set(null);
    this.api
      .add({ managerId: value.managerId!, venue: value.venue!, label: value.label, apiKey: value.apiKey, apiSecret: this.usesAddress() ? null : value.apiSecret, passphrase: this.usesAddress() ? null : value.passphrase || null })
      .subscribe({
        next: () => {
          this.saving.set(false);
          this.adding.set(false);
          this.form.reset();
          this.version.update((v) => v + 1);
        },
        error: (e: { error?: { message?: string } }) => {
          this.saving.set(false);
          this.formError.set(e.error?.message ?? 'The key could not be saved.');
        },
      });
  }

  protected reload(): void {
    this.version.update((v) => v + 1);
  }

  protected act(request: Observable<unknown>): void {
    this.error.set(null);
    request.subscribe({
      next: () => this.version.update((v) => v + 1),
      error: (e: { error?: { message?: string } }) => this.error.set(e.error?.message ?? 'That did not work. Try again.'),
    });
  }

  /** True when the venue's own figure and ours differ by more than 1%. */
  protected gap(computed: number | null, reported: number | null): boolean {
    return computed !== null && reported !== null && Math.abs(computed - reported) > 0.01 * Math.max(Math.abs(reported), 1);
  }
}
