import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { DisagreementSummary, JournalEntry, Reflection } from '../interfaces/interfaces';

// Talks to the server for the Journal page.
@Injectable({ providedIn: 'root' })
export class JournalService {
  private readonly http = inject(HttpClient);

  // Every entry, newest first, each with that day's disagreements.
  getEntries(): Observable<JournalEntry[]> {
    return this.http.get<JournalEntry[]>('/api/journal');
  }

  // Counts per outcome over the last `days` days.
  getDisagreements(days: number): Observable<DisagreementSummary> {
    return this.http.get<DisagreementSummary>('/api/journal/disagreements', { params: { days } });
  }

  // Ask ALICE to write (or rewrite) one finished day now. day = "2026-11-20".
  // The server replies with an error text if it refuses (e.g. the day isn't over).
  rewrite(day: string): Observable<JournalEntry> {
    return this.http.post<JournalEntry>(`/api/journal/${day}`, null);
  }

  // Her weekly reflections, newest first.
  getReflections(): Observable<Reflection[]> {
    return this.http.get<Reflection[]>('/api/reflections');
  }

  // Undo a change she made to self.md: put back the version from before it (saved as a new version).
  rollbackSelf(versionId: number): Observable<void> {
    return this.http.post<void>(`/api/self/rollback/${versionId}`, null);
  }
}
