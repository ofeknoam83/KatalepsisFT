// Copied from Katalepsis Rest/ClientApp/src/app/ria/api/ria-api.service.ts at commit 9847e4f.
import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import {
  AccountDetail,
  AccountRequest,
  AccountSummary,
  AuditEvent,
  AccountWallet,
  AvailableWallet,
  BacktestDetail,
  BacktestListItem,
  BacktestRequest,
  DemoSeedResult,
  ExecutionStatus,
  FirmDetail,
  FirmRequest,
  FirmSummary,
  ModeResult,
  ModelDetail,
  ModelKind,
  ModelPreview,
  ModelSummary,
  PlatformStatus,
  ExecutionParametersInput,
  ProposalDetail,
  ProposalGenerationResult,
  ProposalKind,
  ProposalStatus,
  ProposalSummary,
  WalletRole,
  ExecutionMode,
} from '../models/ria.models';

/** Typed client of the Orbit API (`api/orbit`). All endpoints answer 404 while the area is switched off. */
@Injectable({ providedIn: 'root' })
export class RiaApiService {
  private readonly basePath: string = '/api/orbit';
  private readonly _http: HttpClient = inject(HttpClient);

  // platform
  status(): Observable<PlatformStatus> {
    return this._http.get<PlatformStatus>(`${this.basePath}/status`);
  }

  seedDemo(): Observable<DemoSeedResult> {
    return this._http.post<DemoSeedResult>(`${this.basePath}/demo/seed`, {});
  }

  removeDemo(): Observable<DemoSeedResult> {
    return this._http.delete<DemoSeedResult>(`${this.basePath}/demo`);
  }

  /**
   * Re-syncs the shipped model catalogue (Admin): POST models/catalogue/sync. Older servers without it
   * answer 404 / 405; callers treat that as "not supported" and just reload the model list.
   */
  syncCatalogue(): Observable<unknown> {
    return this._http.post<unknown>(`${this.basePath}/models/catalogue/sync`, {});
  }

  // firms
  firms(): Observable<FirmSummary[]> {
    return this._http.get<FirmSummary[]>(`${this.basePath}/firms`);
  }

  firm(id: number): Observable<FirmDetail> {
    return this._http.get<FirmDetail>(`${this.basePath}/firms/${id}`);
  }

  createFirm(body: FirmRequest): Observable<FirmDetail> {
    return this._http.post<FirmDetail>(`${this.basePath}/firms`, body);
  }

  updateFirm(id: number, body: FirmRequest): Observable<FirmDetail> {
    return this._http.put<FirmDetail>(`${this.basePath}/firms/${id}`, body);
  }

  /** Admin only. Deletes the firm and all its accounts; 409 while an account has a proposal in flight. */
  deleteFirm(id: number): Observable<void> {
    return this._http.delete<void>(`${this.basePath}/firms/${id}`);
  }

  // accounts
  accounts(firmId?: number): Observable<AccountSummary[]> {
    return this._http.get<AccountSummary[]>(`${this.basePath}/accounts`, {
      params: firmId ? { firmId } : {},
    });
  }

  account(id: number): Observable<AccountDetail> {
    return this._http.get<AccountDetail>(`${this.basePath}/accounts/${id}`);
  }

  createAccount(body: AccountRequest): Observable<AccountDetail> {
    return this._http.post<AccountDetail>(`${this.basePath}/accounts`, body);
  }

  /** Admin only. Deletes the account with all its rows; 409 while it has a proposal in flight. */
  deleteAccount(id: number): Observable<void> {
    return this._http.delete<void>(`${this.basePath}/accounts/${id}`);
  }

  availableWallets(role?: WalletRole): Observable<AvailableWallet[]> {
    return this._http.get<AvailableWallet[]>(`${this.basePath}/wallets/available`, {
      params: role ? { role } : {},
    });
  }

  linkWallet(accountId: number, walletId: number, role: WalletRole): Observable<AccountWallet> {
    return this._http.post<AccountWallet>(`${this.basePath}/accounts/${accountId}/wallets`, {
      walletId,
      role,
    });
  }

  unlinkWallet(accountId: number, linkId: number): Observable<void> {
    return this._http.delete<void>(`${this.basePath}/accounts/${accountId}/wallets/${linkId}`);
  }

  subscribe(accountId: number, modelId: number): Observable<AccountDetail> {
    return this._http.post<AccountDetail>(`${this.basePath}/accounts/${accountId}/subscription`, {
      modelId,
    });
  }

  setMode(accountId: number, mode: ExecutionMode): Observable<ModeResult> {
    return this._http.post<ModeResult>(`${this.basePath}/accounts/${accountId}/mode`, { mode });
  }

  approveMode(accountId: number, comment: string): Observable<ModeResult> {
    return this._http.post<ModeResult>(`${this.basePath}/accounts/${accountId}/mode/approve`, {
      comment,
    });
  }

  /** Values the account now from its linked wallets (or the paper ledger) and returns it with the new snapshot. */
  revalue(accountId: number): Observable<AccountDetail> {
    return this._http.post<AccountDetail>(`${this.basePath}/accounts/${accountId}/valuation`, {});
  }

  haltAccount(accountId: number, reason: string): Observable<AccountDetail> {
    return this._http.post<AccountDetail>(`${this.basePath}/accounts/${accountId}/halt`, {
      reason,
    });
  }

  resumeAccount(accountId: number, reason: string): Observable<AccountDetail> {
    return this._http.post<AccountDetail>(`${this.basePath}/accounts/${accountId}/resume`, {
      reason,
    });
  }

  // models
  models(kind?: ModelKind): Observable<ModelSummary[]> {
    return this._http.get<ModelSummary[]>(`${this.basePath}/models`, {
      params: kind ? { kind } : {},
    });
  }

  model(id: number): Observable<ModelDetail> {
    return this._http.get<ModelDetail>(`${this.basePath}/models/${id}`);
  }

  versionAction(
    modelId: number,
    versionId: number,
    action: 'submit' | 'approve' | 'reject',
    comment: string,
  ): Observable<ModelDetail> {
    return this._http.post<ModelDetail>(
      `${this.basePath}/models/${modelId}/versions/${versionId}/${action}`,
      { comment },
    );
  }

  preview(modelId: number): Observable<ModelPreview> {
    return this._http.get<ModelPreview>(`${this.basePath}/models/${modelId}/preview`);
  }

  // backtests
  runBacktest(modelId: number, body: BacktestRequest): Observable<{ id: number }> {
    return this._http.post<{ id: number }>(`${this.basePath}/models/${modelId}/backtests`, body);
  }

  backtests(modelId: number): Observable<BacktestListItem[]> {
    return this._http.get<BacktestListItem[]>(`${this.basePath}/models/${modelId}/backtests`);
  }

  backtest(id: number): Observable<BacktestDetail> {
    return this._http.get<BacktestDetail>(`${this.basePath}/backtests/${id}`);
  }

  // proposals
  generateProposal(accountId: number, kind: ProposalKind): Observable<ProposalGenerationResult> {
    return this._http.post<ProposalGenerationResult>(
      `${this.basePath}/accounts/${accountId}/proposals`,
      { kind },
    );
  }

  proposals(
    filter: { status?: ProposalStatus | null; accountId?: number | null } = {},
  ): Observable<ProposalSummary[]> {
    let params: HttpParams = new HttpParams();
    if (filter.status) {
      params = params.set('status', filter.status);
    }
    if (filter.accountId) {
      params = params.set('accountId', filter.accountId);
    }
    return this._http.get<ProposalSummary[]>(`${this.basePath}/proposals`, {
      params,
    });
  }

  proposal(id: number): Observable<ProposalDetail> {
    return this._http.get<ProposalDetail>(`${this.basePath}/proposals/${id}`);
  }

  proposalAction(
    id: number,
    action: 'approve' | 'reject' | 'cancel',
    comment: string,
  ): Observable<ProposalDetail> {
    return this._http.post<ProposalDetail>(`${this.basePath}/proposals/${id}/${action}`, {
      comment,
    });
  }

  /** Replaces one order's execution parameters; only while the proposal waits for approval (approvals given are withdrawn). */
  setOrderExecution(
    proposalId: number,
    orderId: number,
    input: ExecutionParametersInput,
  ): Observable<ProposalDetail> {
    return this._http.put<ProposalDetail>(
      `${this.basePath}/proposals/${proposalId}/orders/${orderId}/execution`,
      input,
    );
  }

  /** Applies the members given to every order of the proposal (approvals given are withdrawn). */
  setProposalExecution(
    proposalId: number,
    input: ExecutionParametersInput,
  ): Observable<ProposalDetail> {
    return this._http.put<ProposalDetail>(
      `${this.basePath}/proposals/${proposalId}/execution`,
      input,
    );
  }

  // audit
  audit(subjectType?: string | null, subjectId?: number | null): Observable<AuditEvent[]> {
    let params: HttpParams = new HttpParams();
    if (subjectType) {
      params = params.set('subjectType', subjectType);
    }
    if (subjectId !== undefined && subjectId !== null) {
      params = params.set('subjectId', subjectId);
    }
    return this._http.get<AuditEvent[]>(`${this.basePath}/audit`, { params });
  }

  // execution
  executionStatus(): Observable<ExecutionStatus> {
    return this._http.get<ExecutionStatus>(`${this.basePath}/execution/status`);
  }

  haltModule(reason: string): Observable<ExecutionStatus> {
    return this._http.post<ExecutionStatus>(`${this.basePath}/execution/halt`, {
      reason,
    });
  }

  releaseHalt(haltId: number): Observable<ExecutionStatus> {
    return this._http.post<ExecutionStatus>(
      `${this.basePath}/execution/halts/${haltId}/release`,
      {},
    );
  }
}
