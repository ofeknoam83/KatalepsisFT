import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ScreeningCheck, ScreeningPage } from './models';

@Injectable({ providedIn: 'root' })
export class ScreeningApi {
  private readonly http = inject(HttpClient);

  list(fundId: number): Observable<ScreeningPage> {
    return this.http.get<ScreeningPage>(`/api/funds/${fundId}/screenings`);
  }

  /** Checks an address or a transfer; which it is, and on what chain, is told from how it is written. */
  check(fundId: number, input: string): Observable<ScreeningCheck> {
    return this.http.post<ScreeningCheck>(`/api/funds/${fundId}/screenings`, { input });
  }

  /** Removes the checks people asked for on the fund and the alerts they raised. Connected wallets keep theirs. */
  removeAskedFor(fundId: number): Observable<{ checks: number }> {
    return this.http.delete<{ checks: number }>(`/api/funds/${fundId}/screenings`);
  }

  again(id: number): Observable<ScreeningCheck> {
    return this.http.post<ScreeningCheck>(`/api/screenings/${id}/again`, {});
  }

  assign(id: number, userId: number | null): Observable<ScreeningCheck> {
    return this.http.post<ScreeningCheck>(`/api/screenings/${id}/assign`, { userId });
  }

  comment(id: number, note: string): Observable<ScreeningCheck> {
    return this.http.post<ScreeningCheck>(`/api/screenings/${id}/comment`, { note });
  }

  clear(id: number, reason: string): Observable<ScreeningCheck> {
    return this.http.post<ScreeningCheck>(`/api/screenings/${id}/clear`, { note: reason });
  }

  escalate(id: number, note: string | null): Observable<ScreeningCheck> {
    return this.http.post<ScreeningCheck>(`/api/screenings/${id}/escalate`, { note });
  }
}
