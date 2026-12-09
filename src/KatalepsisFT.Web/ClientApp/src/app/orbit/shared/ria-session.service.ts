// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-session.service.ts at commit 9847e4f.
import { HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { Store } from '@ngxs/store';
import { Session } from '../../core/session';
import { SessionState } from '../../core/session.state';
import { NzNotificationService } from 'ng-zorro-antd/notification';
import { messageFromBody } from './error-text';
import { RiaApiService } from '../api/ria-api.service';
import { PlatformStatus } from '../models/ria.models';
import { peopleNames } from './ria-format';

export type RiaAvailability =
  'checking' | 'ready' | 'disabled' | 'unavailable' | 'databaseNotReady';

/**
 * Who the current user is (roles from the session store; Admin / Trader write, Viewer reads)
 * and whether the platform answers at all (404 = Orbit is switched off, 503 = not available).
 */
@Injectable({ providedIn: 'root' })
export class RiaSessionService {
  public readonly availability = signal<RiaAvailability>('checking');

  private readonly _store: Store = inject(Store);
  private readonly _api: RiaApiService = inject(RiaApiService);
  private readonly _notification: NzNotificationService = inject(NzNotificationService);

  public readonly user = this._store.selectSignal<Session | null>(SessionState.session);
  /** Target roles: Admin and Trader write, Viewer (the source's Analyst) reads. */
  public readonly isAdmin = computed<boolean>(() => (this.user()?.roles ?? []).includes('Admin'));
  /** Admin or Trader: may create, generate and approve proposals. */
  public readonly canWrite = computed<boolean>(() =>
    (this.user()?.roles ?? []).some((r) => r === 'Admin' || r === 'Trader'),
  );
  /** The user id as the Orbit API knows it, taken from the status call (the session carries none). */
  public readonly userId = signal<number | null>(null);

  private _peopleLoaded: boolean = false;

  /** Asks the API whether the module is enabled and its database is ready. */
  public check(): void {
    this.availability.set('checking');
    this._api.status().subscribe({
      next: (status: PlatformStatus) => {
        this.loadPeople();
        this.userId.set(typeof status.userId === 'number' ? status.userId : null);
        this.availability.set(
          !status.enabled ? 'disabled' : status.databaseReady ? 'ready' : 'databaseNotReady',
        );
      },
      error: (err: unknown) => this.availability.set(this.classify(err)),
    });
  }

  /** Reports an API failure: 503 flips the platform banner, everything else is a notification. */
  public fail(err: unknown, fallback: string): void {
    if (err instanceof HttpErrorResponse && err.status === 503) {
      this.availability.set('unavailable');
      return;
    }
    this._notification.error('Orbit', this.messageOf(err, fallback));
  }

  public success(message: string): void {
    this._notification.success('Orbit', message);
  }

  public messageOf(err: unknown, fallback: string): string {
    return err instanceof HttpErrorResponse ? (messageFromBody(err.error) ?? fallback) : fallback;
  }

  public isNotFound(err: unknown): boolean {
    return err instanceof HttpErrorResponse && err.status === 404;
  }

  private classify(err: unknown): RiaAvailability {
    if (err instanceof HttpErrorResponse) {
      if (err.status === 404) {
        return 'disabled';
      }
      if (err.status === 503) {
        return 'unavailable';
      }
    }
    // network or auth problems: let pages load and report their own errors
    return 'ready';
  }

  /** Once per session; if it fails the screens fall back to "user #n". */
  private loadPeople(): void {
    if (this._peopleLoaded) {
      return;
    }
    this._peopleLoaded = true;
    this._api.people().subscribe({
      next: (people: { id: number; name: string }[]) =>
        peopleNames.set(new Map<number, string>(people.map((p) => [p.id, p.name]))),
      error: () => (this._peopleLoaded = false),
    });
  }
}
