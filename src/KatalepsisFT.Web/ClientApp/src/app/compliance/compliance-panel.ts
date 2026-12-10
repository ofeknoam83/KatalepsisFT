import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { toObservable } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Store } from '@ngxs/store';
import { NzAlertModule } from 'ng-zorro-antd/alert';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzInputModule } from 'ng-zorro-antd/input';
import { NzPopconfirmModule } from 'ng-zorro-antd/popconfirm';
import { NzSegmentedModule } from 'ng-zorro-antd/segmented';
import { NzSelectModule } from 'ng-zorro-antd/select';
import { NzSpinModule } from 'ng-zorro-antd/spin';
import { NzTableModule } from 'ng-zorro-antd/table';
import { NzTagModule } from 'ng-zorro-antd/tag';
import { Observable, catchError, combineLatest, of } from 'rxjs';
import { AlertsApi } from '../alerts/alerts.api';
import { Assignee } from '../alerts/models';
import { LiveService } from '../core/live.service';
import { SessionState } from '../core/session.state';
import { keptData } from '../shared/page-data';
import { REVIEW_COLOR, REVIEW_LABEL, RESULT_COLOR, ScreeningAction, ScreeningCheck, resultLabel } from './models';
import { ScreeningApi } from './screening.api';

type Shown = 'All' | 'Flagged' | 'Waiting' | 'CouldNotScreen';

const ACTION_TEXT: Record<ScreeningAction['kind'], string> = {
  Checked: 'Checked',
  Assigned: 'Owner set to',
  Commented: 'Comment',
  Cleared: 'Cleared',
  Escalated: 'Escalated',
  ResultChanged: 'Result changed',
};

/**
 * Screening of a fund: what addresses and transfers are checked against, the wallets that are checked every day,
 * a box to check anything else, and every check with what was found and what a person decided about it.
 */
@Component({
  selector: 'app-compliance-panel',
  imports: [DatePipe, DecimalPipe, FormsModule, NzAlertModule, NzButtonModule, NzInputModule, NzPopconfirmModule, NzSegmentedModule, NzSelectModule, NzSpinModule, NzTableModule, NzTagModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (error(); as message) {
      <nz-alert nzType="error" [nzMessage]="message" nzShowIcon nzCloseable (nzOnClose)="error.set(null)" style="display:block;margin-bottom:14px" />
    }
    @if (failed()) {
      <nz-alert nzType="error" nzMessage="Could not load the screening checks." nzShowIcon />
    } @else if (data() === null) {
      <nz-spin nzSimple style="display:block;margin:60px auto" />
    }
    @if (data(); as d) {
      <div class="sources" data-testid="screening-sources">
        <div>
          <b>Checked against</b>
          @if (d.provider.isSandbox) {
            <nz-tag nzColor="orange" style="margin-left:8px">Test environment: results say nothing about real addresses</nz-tag>
          }
          @for (source of d.provider.sources; track source.name) {
            <div class="source">
              <span class="dot" [class.off]="source.asOf === null && $index === 0"></span>
              <span><b>{{ source.name }}</b>@if (source.asOf) {<span>, loaded {{ source.asOf | date: 'MM-dd-yyyy HH:mm' : 'UTC' }} UTC</span>}@if (source.note) {<span> · {{ source.note }}</span>}</span>
            </div>
          }
        </div>
        @if (!d.provider.tracesFunds) {
          <p class="limit">These lists say whether an address is itself listed. They do not trace where coins came from, so "not listed" is not the same as low risk.</p>
        }
      </div>

      <div class="tiles">
        <div class="tile"><div class="k">Checks</div><div class="v">{{ d.counts.checks | number }}</div><div class="d">{{ wallets().length }} {{ wallets().length === 1 ? 'wallet' : 'wallets' }} checked every day</div></div>
        <div class="tile"><div class="k">Flagged</div><div class="v" [class.down]="d.counts.flagged > 0">{{ d.counts.flagged | number }}</div><div class="d">Found on a sanctions list</div></div>
        <div class="tile"><div class="k">Waiting for review</div><div class="v" [class.down]="d.counts.waitingForReview > 0" data-testid="screening-waiting">{{ d.counts.waitingForReview | number }}</div><div class="d">Each keeps a critical alert open</div></div>
        <div class="tile"><div class="k">Could not screen</div><div class="v">{{ d.counts.couldNotScreen | number }}</div><div class="d">Never counted as clear</div></div>
      </div>

      <div class="cols">
        @if (isAdmin()) {
          <div class="panel">
            <h3>Check an address or a transfer <span class="hint">Paste either one. The chain is told from how it is written.</span></h3>
            <form class="ask" (ngSubmit)="check()">
              <input nz-input class="mono" name="input" placeholder="Address or transaction hash" autocomplete="off" spellcheck="false" maxlength="128" [ngModel]="asked()" (ngModelChange)="asked.set($event)" data-testid="screening-input" />
              <button nz-button nzType="primary" [nzLoading]="busy()" [disabled]="asked().trim() === ''" data-testid="screening-check">Check</button>
            </form>
            @if (refused(); as why) {
              <nz-alert nzType="warning" [nzMessage]="why" nzShowIcon style="display:block;margin-top:12px" data-testid="screening-refused" />
            }
            @if (latest(); as result) {
              <div class="result" [class.flagged]="result.state === 'Flagged'" [class.clear]="result.state === 'Clear'" data-testid="screening-result">
                <nz-tag [nzColor]="resultColor[result.state]">{{ label(result) }}</nz-tag>
                <nz-tag>{{ result.kind }} · {{ result.chain ?? result.networkName }}</nz-tag>
                <div class="big">{{ result.summary }}</div>
                <div class="mono small">{{ result.reference }}</div>
                @if (result.state === 'Flagged') {
                  <div class="next">A review is open below, and the fund has a critical alert until someone clears or escalates it.</div>
                } @else if (result.state === 'CouldNotScreen') {
                  <div class="next">Nothing is known about this until the check is run again. It is kept in the list below.</div>
                }
              </div>
            }
          </div>
        }
        <div class="panel">
          <h3>Wallets of this fund <span class="hint">Checked when connected, then every day</span></h3>
          <nz-table [nzData]="wallets()" nzTemplateMode [nzShowPagination]="false" nzSize="small" data-testid="screening-wallets">
            <thead>
              <tr><th>Wallet</th><th>Address</th><th>Result</th><th>Last checked (UTC)</th></tr>
            </thead>
            <tbody>
              @for (wallet of wallets(); track wallet.id) {
                <tr>
                  <td>{{ wallet.subject }}</td>
                  <td class="nowrap"><span class="mono" [title]="wallet.reference">{{ short(wallet.reference) }}</span> <span class="kind">{{ wallet.networkName }}</span></td>
                  <td class="nowrap"><nz-tag [nzColor]="resultColor[wallet.state]">{{ label(wallet) }}</nz-tag></td>
                  <td class="nowrap">{{ wallet.checkedAt | date: 'MM-dd-yyyy HH:mm' : 'UTC' }}</td>
                </tr>
              }
              @if (wallets().length === 0) {
                <tr><td colspan="4" class="none">No wallet is connected. A wallet added on the Connections tab is checked the moment it is added.</td></tr>
              }
            </tbody>
          </nz-table>
        </div>
      </div>

      <div class="panel">
        <h3>
          Checks
          <span style="flex:1"></span>
          <nz-segmented [nzOptions]="filters" [ngModel]="shown()" (nzValueChange)="shown.set($any($event))" data-testid="screening-filter" />
        </h3>
        <nz-table [nzData]="rows()" nzTemplateMode [nzShowPagination]="false" nzSize="small" data-testid="screening-table">
          <thead>
            <tr><th nzWidth="36px"></th><th>Asked (UTC)</th><th>What</th><th>For</th><th>Result</th><th>Review</th><th>Owner</th></tr>
          </thead>
          <tbody>
            @for (row of rows(); track row.id) {
              <tr (click)="toggle(row.id)" style="cursor:pointer">
                <td [nzExpand]="expanded() === row.id" (nzExpandChange)="toggle(row.id)" (click)="$event.stopPropagation()"></td>
                <td class="nowrap">{{ row.requestedAt | date: 'MM-dd-yyyy HH:mm' : 'UTC' }}</td>
                <td class="nowrap">{{ row.kind }} <span class="mono" [title]="row.reference">{{ short(row.reference) }}</span> <span class="kind">{{ row.chain ?? row.networkName }}</span></td>
                <td>{{ row.automatic ? 'Wallet ' + (row.subject ?? '') : 'Asked for by ' + (row.requestedBy ?? 'someone') }}</td>
                <td>
                  <nz-tag [nzColor]="resultColor[row.state]">{{ label(row) }}</nz-tag>
                  @if (row.isSandbox) {<nz-tag nzColor="orange">Test</nz-tag>}
                  <div class="why">{{ row.summary }}</div>
                </td>
                <td class="nowrap">
                  @if (row.review === 'NotNeeded') {
                    –
                  } @else {
                    <nz-tag [nzColor]="reviewColor[row.review]">{{ reviewLabel[row.review] }}</nz-tag>
                  }
                </td>
                <td class="nowrap">{{ row.assigneeName ?? '–' }}</td>
              </tr>
              <tr [nzExpand]="expanded() === row.id">
                <div class="detail">
                  <div>
                    <div class="head">What was checked</div>
                    <div class="line"><span class="when">{{ row.kind }}</span><span class="mono wrap">{{ row.reference }}</span></div>
                    <div class="line"><span class="when">Last checked</span><span>{{ row.checkedAt | date: 'MM-dd-yyyy HH:mm' : 'UTC' }} UTC by {{ row.provider }}</span></div>
                    @for (finding of row.findings; track $index) {
                      <div class="line"><span class="when">Found</span><span><b>{{ finding.entity ?? 'Listed address' }}</b> · {{ finding.source }}@if (finding.program) {<span>, programme {{ finding.program }}</span>}@if (row.kind === 'Transfer') {<span class="mono"> · {{ short(finding.address) }}</span>}</span></div>
                    }
                    @if (row.parties.length > 0) {
                      <div class="head" style="margin-top:10px">Addresses in this transfer</div>
                      @for (party of row.parties; track party.address) {
                        <div class="line"><span class="when">{{ party.role }}</span><span><span class="mono wrap">{{ party.address }}</span> @if (party.listed) {<nz-tag nzColor="red">Listed</nz-tag>}</span></div>
                      }
                    }
                    @if (row.sources.length > 0) {
                      <div class="head" style="margin-top:10px">Sources of this answer</div>
                      @for (source of row.sources; track source.name) {
                        <div class="line"><span class="when">{{ source.asOf ? (source.asOf | date: 'MM-dd-yyyy HH:mm' : 'UTC') : 'No answer' }}</span><span>{{ source.name }}@if (source.note) {<span> · {{ source.note }}</span>}</span></div>
                      }
                    }
                    <div class="head" style="margin-top:10px">History</div>
                    @for (action of row.actions; track $index) {
                      <div class="line">
                        <span class="when">{{ action.at | date: 'MM-dd-yyyy HH:mm' : 'UTC' }}</span>
                        <span>
                          <b>{{ actionText[action.kind] }}</b>
                          @if (action.kind === 'Assigned') {
                            {{ action.note }} by {{ action.userName ?? 'the system' }}
                          } @else {
                            by {{ action.userName ?? 'the system' }}@if (action.note) {<span> — {{ action.note }}</span>}
                          }
                        </span>
                      </div>
                    }
                  </div>
                  @if (isAdmin()) {
                    <div data-testid="screening-actions">
                      <div class="head">{{ row.state === 'Flagged' ? 'Review' : 'Actions' }}</div>
                      <textarea nz-input rows="2" [placeholder]="waits(row) ? 'Comment, or the reason this flag is acceptable' : 'Comment'" [ngModel]="note()" (ngModelChange)="note.set($event)" maxlength="1000"></textarea>
                      <div class="buttons">
                        <button nz-button nzSize="small" [disabled]="note().trim() === ''" (click)="act(api.comment(row.id, note()), true)">Add comment</button>
                        @if (waits(row)) {
                          <button nz-button nzSize="small" [disabled]="note().trim() === ''" (click)="act(api.clear(row.id, note()), true)" data-testid="screening-clear">Clear with this reason</button>
                          <button nz-button nzSize="small" nzDanger (click)="act(api.escalate(row.id, note().trim() || null), true)" data-testid="screening-escalate">Escalate</button>
                        }
                        <button nz-button nzSize="small" [nzLoading]="busy()" (click)="act(api.again(row.id))">Check again</button>
                        @if (!(row.automatic && row.connectionId !== null)) {
                          <button
                            nz-button
                            nzSize="small"
                            nzDanger
                            nz-popconfirm
                            [nzPopconfirmTitle]="waits(row) ? 'Delete this check? Its flag has not been reviewed, and it will stop counting towards the alert. The audit trail keeps a line of what it was.' : 'Delete this check and its history? The audit trail keeps a line of what it was.'"
                            nzOkText="Delete"
                            [nzPopconfirmOverlayStyle]="{ maxWidth: '420px' }"
                            nzOkDanger
                            (nzOnConfirm)="remove(row)"
                            data-testid="screening-delete"
                          >
                            Delete
                          </button>
                        }
                      </div>
                      @if (row.state === 'Flagged') {
                        <div class="assign">
                          <span>Owner</span>
                          <nz-select nzSize="small" nzAllowClear nzPlaceHolder="Nobody" style="width:200px" [ngModel]="row.assigneeUserId" (ngModelChange)="act(api.assign(row.id, $event ?? null))">
                            @for (person of assignees(); track person.id) {
                              <nz-option [nzValue]="person.id" [nzLabel]="person.name" />
                            }
                          </nz-select>
                        </div>
                      }
                      @if (waits(row)) {
                        <p class="hint">Clearing needs a reason: it is what an auditor reads later. Clearing or escalating closes this check's part of the alert, and every step is written to the audit trail.</p>
                      } @else if (row.reviewedBy) {
                        <p class="hint">{{ reviewLabel[row.review] }} by {{ row.reviewedBy }} on {{ row.reviewedAt | date: 'MM-dd-yyyy HH:mm' : 'UTC' }} UTC.</p>
                      }
                    </div>
                  }
                </div>
              </tr>
            }
            @if (rows().length === 0) {
              <tr><td colspan="7" class="none">{{ d.checks.length === 0 ? 'Nothing has been checked yet.' : 'No check like that.' }}</td></tr>
            }
          </tbody>
        </nz-table>
        @if (d.truncated) {
          <p class="hint">Only the latest {{ d.checks.length | number }} checks are listed; the counts above cover all of them.</p>
        }
      </div>
    }
  `,
  styles: `
    .sources {
      display: grid;
      grid-template-columns: 1.4fr 1fr;
      gap: 24px;
      background: #fff;
      border: 1px solid var(--kft-border, #e7e9ee);
      border-radius: 12px;
      padding: 12px 16px;
      margin-bottom: 14px;
      font-size: 12.5px;
    }
    .source {
      display: flex;
      gap: 8px;
      align-items: baseline;
      margin-top: 4px;
      color: var(--kft-text-2);
    }
    .source b {
      color: var(--kft-text, #101828);
      font-weight: 600;
    }
    .dot {
      flex: none;
      width: 7px;
      height: 7px;
      border-radius: 50%;
      background: var(--kft-brand);
    }
    .dot.off {
      background: #d92d20;
    }
    .limit {
      margin: 0;
      color: var(--kft-text-3);
      align-self: center;
    }
    h3 {
      display: flex;
      align-items: baseline;
      gap: 10px;
    }
    .ask {
      display: flex;
      gap: 8px;
    }
    .mono {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 12px;
    }
    .wrap {
      overflow-wrap: anywhere;
    }
    .small {
      color: var(--kft-text-3);
      overflow-wrap: anywhere;
    }
    .result {
      border: 1px solid #d0d5dd;
      background: #fafbfc;
      border-radius: 10px;
      padding: 12px 14px;
      margin-top: 12px;
    }
    .result.flagged {
      border-color: #f3b8b2;
      background: #fffafa;
    }
    .result.clear {
      border-color: #abe5c4;
      background: #f8fdfa;
    }
    .big {
      font-size: 14.5px;
      font-weight: 600;
      margin: 6px 0 2px;
    }
    .next {
      margin-top: 8px;
      font-size: 12.5px;
      color: var(--kft-text-2);
    }
    .kind {
      margin-left: 6px;
      color: var(--kft-text-3);
      font-size: 11px;
      text-transform: uppercase;
      letter-spacing: 0.04em;
    }
    .why {
      color: var(--kft-text-3);
      font-size: 12px;
      max-width: 460px;
      margin-top: 2px;
    }
    .none {
      text-align: center;
      color: var(--kft-text-3);
      padding: 24px;
    }
    .detail {
      display: grid;
      grid-template-columns: 1.3fr 1fr;
      gap: 28px;
      padding: 6px 8px 10px 36px;
    }
    .head {
      font-size: 12px;
      color: var(--kft-text-3);
      margin-bottom: 6px;
    }
    .line {
      display: grid;
      grid-template-columns: 130px 1fr;
      gap: 10px;
      font-size: 12.5px;
      padding: 3px 0;
    }
    .when {
      color: var(--kft-text-3);
      font-variant-numeric: tabular-nums;
    }
    .buttons {
      display: flex;
      gap: 8px;
      margin: 8px 0;
      flex-wrap: wrap;
    }
    .assign {
      display: flex;
      align-items: center;
      gap: 10px;
      font-size: 12.5px;
    }
    .hint {
      color: var(--kft-text-3);
      font-size: 12px;
      font-weight: 400;
      margin: 8px 0 0;
    }
    h3 .hint {
      margin: 0;
    }
  `,
})
export class CompliancePanel {
  protected readonly api = inject(ScreeningApi);
  private readonly alertsApi = inject(AlertsApi);

  readonly fundId = input.required<number>();

  protected readonly resultColor = RESULT_COLOR;
  protected readonly reviewColor = REVIEW_COLOR;
  protected readonly reviewLabel = REVIEW_LABEL;
  protected readonly actionText = ACTION_TEXT;
  protected readonly filters: { label: string; value: Shown }[] = [
    { label: 'All', value: 'All' },
    { label: 'Flagged', value: 'Flagged' },
    { label: 'Waiting for review', value: 'Waiting' },
    { label: 'Could not screen', value: 'CouldNotScreen' },
  ];

  protected readonly isAdmin = inject(Store).selectSignal(SessionState.isAdmin);
  protected readonly asked = signal('');
  protected readonly busy = signal(false);
  protected readonly refused = signal<string | null>(null);
  protected readonly latest = signal<ScreeningCheck | null>(null);
  protected readonly shown = signal<Shown>('All');
  protected readonly expanded = signal<number | null>(null);
  protected readonly note = signal('');
  protected readonly error = signal<string | null>(null);
  protected readonly assignees = signal<Assignee[]>([]);
  private readonly version = signal(0);

  private readonly loaded = keptData(
    toObservable(this.fundId),
    combineLatest([toObservable(this.version), toObservable(inject(LiveService).slowTick)]),
    (fundId) => this.api.list(fundId),
    (fundId) => fundId,
  );
  protected readonly failed = this.loaded.failed;
  protected readonly data = this.loaded.data;

  protected readonly wallets = computed(() => (this.data()?.checks ?? []).filter((c) => c.automatic && c.connectionId !== null));
  protected readonly rows = computed(() => {
    const shown = this.shown();
    return (this.data()?.checks ?? []).filter((c) => shown === 'All' || (shown === 'Flagged' && c.state === 'Flagged') || (shown === 'Waiting' && this.waits(c)) || (shown === 'CouldNotScreen' && c.state === 'CouldNotScreen'));
  });

  constructor() {
    effect(() => {
      if (this.isAdmin()) {
        this.alertsApi
          .assignees()
          .pipe(catchError(() => of([])))
          .subscribe((people) => this.assignees.set(people));
      }
    });
  }

  protected label(check: ScreeningCheck): string {
    return resultLabel(check, this.data()?.provider.tracesFunds ?? false);
  }

  protected waits(check: ScreeningCheck): boolean {
    return check.state === 'Flagged' && check.review === 'Open';
  }

  /** Long enough to tell two apart at a glance; the whole of it is in the row's detail. */
  protected short(reference: string): string {
    return reference.length <= 20 ? reference : `${reference.slice(0, 10)}…${reference.slice(-6)}`;
  }

  protected toggle(id: number): void {
    this.expanded.set(this.expanded() === id ? null : id);
    this.note.set('');
  }

  protected check(): void {
    const input = this.asked().trim();
    if (input === '' || this.busy()) {
      return;
    }

    this.busy.set(true);
    this.refused.set(null);
    this.latest.set(null);
    this.api.check(this.fundId(), input).subscribe({
      next: (result) => {
        this.busy.set(false);
        this.latest.set(result);
        this.asked.set('');
        // A flag is what someone has to act on next, so its row is opened for them.
        if (result.state === 'Flagged') {
          this.shown.set('All');
          this.expanded.set(result.id);
          this.note.set('');
        }

        this.version.update((v) => v + 1);
      },
      error: (e: { error?: { message?: string } }) => {
        this.busy.set(false);
        this.refused.set(e.error?.message ?? 'The check could not be run. Try again.');
      },
    });
  }

  /** Deletes a check; its row closes, and the answer shown above the list goes with it if it was this one. */
  protected remove(check: ScreeningCheck): void {
    this.error.set(null);
    this.busy.set(true);
    this.api.remove(check.id).subscribe({
      next: () => {
        this.busy.set(false);
        this.expanded.set(null);
        this.note.set('');
        if (this.latest()?.id === check.id) {
          this.latest.set(null);
        }

        this.version.update((v) => v + 1);
      },
      error: (e: { error?: { message?: string } }) => {
        this.busy.set(false);
        this.error.set(e.error?.message ?? 'The check could not be deleted. Try again.');
      },
    });
  }

  /** Runs one action on a check and reloads the list, so counts and tags follow. */
  protected act(request: Observable<unknown>, clearNote = false): void {
    this.error.set(null);
    this.busy.set(true);
    request.subscribe({
      next: () => {
        this.busy.set(false);
        if (clearNote) {
          this.note.set('');
        }

        this.version.update((v) => v + 1);
      },
      error: (e: { error?: { message?: string } }) => {
        this.busy.set(false);
        this.error.set(e.error?.message ?? 'That did not work. Try again.');
      },
    });
  }
}
