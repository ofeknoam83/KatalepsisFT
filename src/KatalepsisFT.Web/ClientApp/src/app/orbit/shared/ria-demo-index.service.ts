// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-demo-index.service.ts at commit 9847e4f.
import { Injectable, computed, inject, signal } from '@angular/core';
import { RiaApiService } from '../api/ria-api.service';
import { AccountSummary } from '../models/ria.models';

/**
 * Proposals do not carry an IsDemo flag, but their account does: this remembers which account ids are
 * demo accounts so proposal lists and details can show the Demo tag.
 */
@Injectable({ providedIn: 'root' })
export class RiaDemoIndexService {
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _ids = signal<ReadonlySet<number>>(new Set<number>());
  private _loaded: boolean = false;

  public readonly demoAccountIds = computed<ReadonlySet<number>>(() => this._ids());

  /** Loads the account list once (and again on `force`); failures leave the tags off. */
  public load(force: boolean = false): void {
    if (this._loaded && !force) {
      return;
    }
    this._loaded = true;
    this._api.accounts().subscribe({
      next: (accounts: AccountSummary[]) =>
        this._ids.set(new Set<number>(accounts.filter((a) => a.isDemo).map((a) => a.id))),
      error: () => (this._loaded = false),
    });
  }

  public isDemo(accountId: number): boolean {
    return this._ids().has(accountId);
  }
}
