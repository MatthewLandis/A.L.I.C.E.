import { Component, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common'; // step 1: bring DatePipe into this file
import { FormsModule } from '@angular/forms'; // gives <form> the (ngSubmit) event, which stops the page reload
import { RouterLink } from '@angular/router'; // lets the HTML link to the Memory page
import { defer, finalize, retry } from 'rxjs';
import { ChatService } from './chat.service';
import { MarkdownPipe } from './markdown.pipe';
import { Approval, ChatMessage, ConversationInfo, StreamEvent } from '../interfaces/interfaces';

// The browser remembers which chat you were in under this name, so a reload can reopen it.
const SAVED_CHAT_KEY = 'alice.conversationId';

@Component({
  selector: 'app-chat',
  imports: [DatePipe, FormsModule, MarkdownPipe, RouterLink], // step 2: hands them to the HTML
  templateUrl: './chat.html',
  styleUrl: './chat.css',
})
export class Chat {
  private readonly chat = inject(ChatService); //connects to ChatService

  readonly messages = signal<ChatMessage[]>([]);
  readonly draft = signal('');
  readonly sending = signal(false);
  readonly conversationId = signal<number | null>(null); // set by the server after the first message
  readonly conversations = signal<ConversationInfo[]>([]); // past chats, newest first
  readonly temporary = signal(false); // true = nothing is saved, memory can't change

  // Runs once when the page opens: load the past-chats list, and reopen the last chat if there was one.
  constructor() {
    this.loadConversations();
    const savedId = readSavedChat();
    if (savedId !== null) this.openChat(savedId);
  }

  send() {
    const text = this.draft().trim();
    if (!text || this.sending()) return;

    const temporary = this.temporary();
    const isNewChat = this.conversationId() === null && !temporary;
    // Temporary chats aren't stored on the server, so the browser sends the chat so far.
    const history = temporary ? this.messages().map(({ role, text }) => ({ role, text })) : undefined;
    // One Id per message. If the connection drops and we try again, the server sees the same Id
    // and won't process (or save) the message twice.
    const requestId = crypto.randomUUID();

    this.addMessage('user', text);
    this.draft.set('');
    this.sending.set(true);
    this.addMessage('alice', ''); // an empty reply that fills in as her words arrive
    const index = this.messages().length - 1;

    // defer(...) builds the request fresh each time it's (re)tried; retry once after 1 second.
    defer(() => {
      this.updateMessage(index, { text: '' }); // start the reply over on a retry
      return this.chat.stream({ conversationId: temporary ? null : this.conversationId(), message: text, requestId, temporary, history });
    })
      .pipe(
        retry({ count: 1, delay: 1000 }),
        finalize(() => this.sending.set(false)), // runs once at the end, success or failure
      )
      .subscribe({
        next: (event) => this.handleEvent(event, index, isNewChat),
        error: (err) => {
          console.log(err);
          this.updateMessage(index, { text: 'Sorry, I could not reach ALICE. Please try again.' });
        },
      });
  }

  private handleEvent(event: StreamEvent, index: number, isNewChat: boolean) {
    if (event.type === 'delta') {
      // Add the new piece to the end of her reply.
      this.messages.update((list) => list.map((m, i) => (i === index ? { ...m, text: m.text + event.text } : m)));
    } else if (event.type === 'done') {
      this.updateMessage(index, { text: event.reply, imageUrl: event.imageUrl });
      if (event.conversationId !== null) {
        this.conversationId.set(event.conversationId);
        saveChat(event.conversationId);
        if (isNewChat) this.loadConversations(); // a new chat now exists: refresh the list
      }
    } else if (event.type === 'progress') {
      // Add a line to the list of what Claude is doing.
      this.messages.update((list) => list.map((m, i) => (i === index ? { ...m, activity: [...(m.activity ?? []), event.text] } : m)));
    } else if (event.type === 'approval') {
      // A new Approve/Deny card.
      const card: Approval = { id: event.id, title: event.title, detail: event.detail, state: 'waiting' };
      this.messages.update((list) => list.map((m, i) => (i === index ? { ...m, approvals: [...(m.approvals ?? []), card] } : m)));
    } else if (event.type === 'approval_done') {
      this.setApprovalState(event.id, event.approved ? 'approved' : 'denied');
    } else {
      this.updateMessage(index, { text: 'Error: ' + event.message });
    }
  }

  // You clicked Approve or Deny on a card.
  answer(approval: Approval, approve: boolean) {
    this.setApprovalState(approval.id, approve ? 'approved' : 'denied'); // update the card right away
    this.chat.answerApproval(approval.id, approve).subscribe({
      error: (err) => {
        console.log(err); // e.g. it timed out already
        this.setApprovalState(approval.id, 'denied');
      },
    });
  }

  // Finds the card with this id (in whichever message has it) and changes its state.
  private setApprovalState(id: string, state: Approval['state']) {
    this.messages.update((list) => list.map((m) => ({
      ...m,
      approvals: m.approvals?.map((a) => (a.id === id ? { ...a, state } : a)),
    })));
  }

  // Show a saved chat: ask the server for its messages and put them on screen.
  openChat(id: number) {
    this.temporary.set(false);
    this.chat.getMessages(id).subscribe({
      next: (stored) => {
        this.conversationId.set(id);
        saveChat(id);
        this.messages.set(stored.map((m) => ({
          role: m.role,
          text: m.text,
          imageUrl: m.imageUrl,
          time: new Date(m.createdAt), // the server sends the date as text; turn it back into a Date
        })));
      },
      error: (err) => {
        console.log(err); // e.g. the chat was deleted: just start fresh
        this.newChat();
      },
    });
  }

  // Start over: empty screen, and the next message creates a new conversation.
  newChat() {
    this.conversationId.set(null);
    this.messages.set([]);
    saveChat(null);
  }

  // Switching temporary on or off always starts a fresh chat, so the two never mix.
  setTemporary(on: boolean) {
    this.newChat();
    this.temporary.set(on);
  }

  private loadConversations() {
    this.chat.getConversations().subscribe({
      next: (list) => this.conversations.set(list),
      error: (err) => console.log(err),
    });
  }

  private addMessage(role: ChatMessage['role'], text: string, imageUrl?: string | null) {
    this.messages.update((m) => [...m, { role, text, imageUrl, time: new Date() }]);
  }

  // Change some fields of one message (by its position in the list).
  private updateMessage(index: number, changes: Partial<ChatMessage>) {
    this.messages.update((list) => list.map((m, i) => (i === index ? { ...m, ...changes } : m)));
  }
}

// localStorage = a small key/value store in the browser that survives reloads.
// try/catch because some browsers (private mode, blocked storage) throw when it's used.
function readSavedChat(): number | null {
  try {
    const value = localStorage.getItem(SAVED_CHAT_KEY);
    return value ? Number(value) : null;
  } catch {
    return null;
  }
}

function saveChat(id: number | null) {
  try {
    if (id === null) localStorage.removeItem(SAVED_CHAT_KEY);
    else localStorage.setItem(SAVED_CHAT_KEY, String(id));
  } catch {
    // storage not available: the app still works, it just won't reopen the chat after a reload
  }
}
