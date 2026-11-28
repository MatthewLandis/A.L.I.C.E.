import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, retry, throwError, timer } from 'rxjs';
import { ChatRequest, ChatResponse, ConversationInfo, Finding, StoredMessage, StreamEvent, UndoResult, VoiceCounts, VoiceMark } from '../interfaces/interfaces';

// When the app starts, the page can load before the .NET server is listening. The dev proxy then
// answers with an error (or nothing). Keep trying every 2 seconds for up to 30 seconds, so the
// chat list appears once the server is up instead of showing "No chats yet".
function waitForServer<T>(request: Observable<T>): Observable<T> {
  return request.pipe(
    retry({
      count: 15,
      delay: (err) =>
        err instanceof HttpErrorResponse && [0, 500, 502, 503, 504].includes(err.status)
          ? timer(2000)
          : throwError(() => err), // a real answer (like 404): don't retry
    }),
  );
}

@Injectable({ providedIn: 'root' })
export class ChatService {
  private readonly http = inject(HttpClient);

  // conversationId is null for the first message of a new chat. (Waits for the whole reply.)
  send(conversationId: number | null, message: string): Observable<ChatResponse> {
    return this.http.post<ChatResponse>('/api/chat', { conversationId, message });
  }

  // Sends a message and receives ALICE's reply piece by piece ("streaming").
  // HttpClient can't read a reply while it's still arriving, so this uses the browser's fetch().
  // Each event arrives as a line "data: {...json...}" followed by a blank line.
  stream(request: ChatRequest): Observable<StreamEvent> {
    return new Observable<StreamEvent>((subscriber) => {
      const abort = new AbortController(); // lets us cancel if the page stops listening

      fetch('/api/chat/stream', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(request),
        signal: abort.signal,
      })
        .then(async (response) => {
          if (!response.ok || !response.body) throw new Error(`HTTP ${response.status}`);
          const reader = response.body.getReader();
          const decoder = new TextDecoder();
          let buffer = '';
          while (true) {
            const { done, value } = await reader.read(); // the next chunk of bytes
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            const { events, rest } = parseEvents(buffer);
            buffer = rest; // a half-received event waits for the next chunk
            events.forEach((event) => subscriber.next(event));
          }
          subscriber.complete();
        })
        .catch((err) => subscriber.error(err));

      return () => abort.abort();
    });
  }

  // Your answer to an approval card (Approve = true, Deny = false).
  // allEditsToFile = "Approve all edits to this file" for the rest of this task.
  // feedback: on a plan card, the changes you'd like (sent with approve = false).
  answerApproval(id: string, approve: boolean, allEditsToFile = false, feedback?: string): Observable<void> {
    return this.http.post<void>(`/api/agent/approvals/${id}`, { approve, allEditsToFile, feedback });
  }

  // Approve (or Skip) one of D.E.W.E.Y.'s cards. text: the merged fact as you edited it. Returns the card as it is now.
  // choice: which button, on cards with several (keep_first / keep_second / combine, confirm / edit / delete).
  answerFinding(messageId: number, findingId: string, approve: boolean, text?: string, choice?: string): Observable<Finding> {
    return this.http.post<Finding>(`/api/dewey/findings/${messageId}/${findingId}`, { approve, text, choice });
  }

  // How many cards in D.E.W.E.Y.'s latest daily report wait for an answer (the marker on his button).
  getDeweyWaiting(): Observable<{ chatId: number | null; waiting: number }> {
    return waitForServer(this.http.get<{ chatId: number | null; waiting: number }>('/api/dewey/waiting'));
  }

  // Undo one Claude task's file changes.
  undo(id: string): Observable<UndoResult> {
    return this.http.post<UndoResult>(`/api/agent/undo/${id}`, null);
  }

  // Past chats for the sidebar, most recently used first. query: only chats whose title or messages contain it.
  getConversations(query = ''): Observable<ConversationInfo[]> {
    const options = query ? { params: { q: query } } : {};
    return waitForServer(this.http.get<ConversationInfo[]>('/api/conversations', options));
  }

  renameConversation(id: number, title: string): Observable<void> {
    return this.http.patch<void>(`/api/conversations/${id}`, { title });
  }

  // Deletes the chat for good (its messages too); facts ALICE saved are kept.
  deleteConversation(id: number): Observable<void> {
    return this.http.delete<void>(`/api/conversations/${id}`);
  }

  // All messages of one chat, to show it again (e.g. after a page reload).
  // The voice tally: how many replies you've 👍'd and ✏️'d.
  getVoiceCounts(): Observable<VoiceCounts> {
    return waitForServer(this.http.get<VoiceCounts>('/api/voice'));
  }

  // 👍 / ✏️ on one of her replies (for training her voice), or remove it (mark = null).
  markVoice(messageId: number, mark: VoiceMark | null): Observable<void> {
    return mark === null
      ? this.http.delete<void>(`/api/voice/${messageId}`)
      : this.http.put<void>(`/api/voice/${messageId}`, mark);
  }

  getMessages(conversationId: number): Observable<StoredMessage[]> {
    return waitForServer(this.http.get<StoredMessage[]>(`/api/conversations/${conversationId}/messages`));
  }
}

// Splits received text into complete events. Whatever comes after the last blank line
// isn't complete yet, so it's returned as "rest" to be continued with the next chunk.
export function parseEvents(buffer: string): { events: StreamEvent[]; rest: string } {
  const parts = buffer.split('\n\n');
  const rest = parts.pop() ?? '';
  const events = parts
    .filter((part) => part.startsWith('data: '))
    .map((part) => JSON.parse(part.slice('data: '.length)) as StreamEvent);
  return { events, rest };
}
