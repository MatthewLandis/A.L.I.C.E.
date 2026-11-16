import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ChatResponse } from '../interfaces/interfaces';

@Injectable({ providedIn: 'root' })
export class ChatService {
  private readonly http = inject(HttpClient);

  // conversationId is null for the first message of a new chat.
  send(conversationId: number | null, message: string): Observable<ChatResponse> {
    return this.http.post<ChatResponse>('/api/chat', { conversationId, message });
  }
}
