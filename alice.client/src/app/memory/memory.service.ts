import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { MemoryInfo, UsageTotals } from '../interfaces/interfaces';

// Talks to the server for the Memory page.
@Injectable({ providedIn: 'root' })
export class MemoryService {
  private readonly http = inject(HttpClient);

  getMemories(): Observable<MemoryInfo[]> {
    return this.http.get<MemoryInfo[]>('/api/memories');
  }

  // The server replies with an error text (e.g. "too long", "already remembered") if it refuses.
  editMemory(id: number, fact: string): Observable<void> {
    return this.http.put<void>(`/api/memories/${id}`, { fact });
  }

  deleteMemory(id: number): Observable<void> {
    return this.http.delete<void>(`/api/memories/${id}`);
  }

  getUsage(): Observable<UsageTotals> {
    return this.http.get<UsageTotals>('/api/usage');
  }
}
