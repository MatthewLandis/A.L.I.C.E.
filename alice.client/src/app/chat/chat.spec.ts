import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Observable, Subject, of, throwError } from 'rxjs';
import { ABOUT, Chat, FADE_MS, formatElapsed, greetingFor } from './chat';
import { ChatService, parseEvents } from './chat.service';
import { MarkdownPipe } from './markdown.pipe';
import { CopyButtons } from './copy-buttons';
import { Approval, ChatRequest, ConversationInfo, Finding, StoredMessage, StreamEvent, UndoResult, VoiceMark } from '../interfaces/interfaces';
import { undoDescription } from './agent-work';

// One of D.E.W.E.Y.'s cards, as the server sends it.
const FINDING: Finding = {
  id: 'f1', kind: 'similar_facts', action: 'merge_facts', title: 'These two facts look like the same subject',
  detail: 'Both mention: biscuit.', items: [{ id: 3, text: "User's dog is Biscuit" }, { id: 7, text: 'Biscuit is a beagle' }],
  suggestion: "User's dog is Biscuit; Biscuit is a beagle", state: 'open',
};

// A pretend ChatService: the test decides what the "server" sends back.
class FakeChatService {
  requests: ChatRequest[] = [];
  streams: Subject<StreamEvent>[] = [];
  storedMessages: StoredMessage[] = [];
  conversationsLoaded = 0;
  failNext = 0; // how many stream attempts should fail before one works

  stream(request: ChatRequest): Observable<StreamEvent> {
    this.requests.push(request);
    if (this.failNext > 0) {
      this.failNext--;
      return throwError(() => new Error('network down'));
    }
    const s = new Subject<StreamEvent>();
    this.streams.push(s);
    return s;
  }
  answers: { id: string; approve: boolean; allEditsToFile: boolean; feedback?: string }[] = [];
  answerApproval(id: string, approve: boolean, allEditsToFile = false, feedback?: string) {
    this.answers.push({ id, approve, allEditsToFile, feedback });
    return of(undefined);
  }
  findingAnswers: { messageId: number; findingId: string; approve: boolean; text?: string; choice?: string }[] = [];
  findingReply: Observable<Finding> | null = null; // null = answer with the card marked done
  answerFinding(messageId: number, findingId: string, approve: boolean, text?: string, choice?: string) {
    this.findingAnswers.push({ messageId, findingId, approve, text, ...(choice ? { choice } : {}) });
    return this.findingReply ?? of({ ...FINDING, id: findingId, state: approve ? 'done' : 'skipped', result: approve ? 'Merged.' : null } as Finding);
  }
  deweyWaiting = 0;
  waitingLoads = 0;
  getDeweyWaiting() {
    this.waitingLoads++;
    return of({ chatId: this.deweyWaiting ? 50 : null, waiting: this.deweyWaiting });
  }
  undos: string[] = [];
  undoAnswer: Observable<UndoResult> = of({ restored: ['chat.css'], removed: [], skipped: [], note: '*↩ undone: restored chat.css.*' });
  undo(id: string) {
    this.undos.push(id);
    return this.undoAnswer;
  }
  chatList: ConversationInfo[] = [];
  searchedFor: string[] = [];
  getConversations(query = '') {
    this.conversationsLoaded++;
    if (query) this.searchedFor.push(query);
    return of(this.chatList);
  }
  renamed: { id: number; title: string }[] = [];
  renameConversation(id: number, title: string) {
    this.renamed.push({ id, title });
    return of(undefined);
  }
  deleted: number[] = [];
  deleteConversation(id: number) {
    this.deleted.push(id);
    return of(undefined);
  }
  getMessages(_id?: number): Observable<StoredMessage[]> {
    return of(this.storedMessages);
  }
  voiceMarks: { id: number; mark: VoiceMark | null }[] = [];
  voiceAnswer: Observable<void> = of(undefined);
  markVoice(id: number, mark: VoiceMark | null) {
    this.voiceMarks.push({ id, mark });
    return this.voiceAnswer;
  }
}

describe('Chat', () => {
  let fake: FakeChatService;

  beforeEach(async () => {
    localStorage.clear(); // start every test with no remembered chat
    fake = new FakeChatService();
    await TestBed.configureTestingModule({
      imports: [Chat],
      providers: [provideRouter([]), { provide: ChatService, useValue: fake }],
    }).compileComponents();
  });

  function create() {
    return TestBed.createComponent(Chat).componentInstance;
  }

  // The approval cards in ALICE's reply (they live in Claude's work timeline).
  function cards(chat: Chat): Approval[] {
    return (chat.messages()[1].work ?? []).flatMap((w) => (w.kind === 'approval' ? [w.approval] : []));
  }

  it('streams the reply in word by word', () => {
    const chat = create();
    chat.draft.set('Hello');
    chat.send();

    expect(fake.requests[0]).toMatchObject({ conversationId: null, message: 'Hello', temporary: false });
    expect(chat.sending()).toBe(true);

    fake.streams[0].next({ type: 'delta', text: 'Hi ' });
    fake.streams[0].next({ type: 'delta', text: 'there' });
    expect(chat.messages()[1].text).toBe('Hi there'); // already visible before it's finished

    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Hi there!', imageUrl: null });
    fake.streams[0].complete();

    expect(chat.sending()).toBe(false);
    expect(chat.conversationId()).toBe(7);
    expect(chat.messages()[1].text).toBe('Hi there!');
    expect(localStorage.getItem('alice.conversationId')).toBe('7');
    expect(fake.conversationsLoaded).toBe(2); // once on startup, once after the new chat was created
  });

  it('DEWEY: picking him starts a new chat with him, and his reply is his', () => {
    const chat = create();
    expect(chat.agent()).toBe('alice'); // ALICE by default
    chat.setAgent('dewey');
    chat.draft.set('Is her memory tidy?');
    chat.send();

    expect(fake.requests[0]).toMatchObject({ conversationId: null, agent: 'dewey', temporary: false });
    expect(chat.messages()[1].role).toBe('dewey');
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'Barely.', imageUrl: null, aliceMessageId: 4, ownModel: false });
    fake.streams[0].complete();
    expect(chat.canMarkVoice(1)).toBe(false); // no 👍 / ✏️: his replies never train her voice
  });

  it('DEWEY: switching back to ALICE empties the screen', () => {
    const chat = create();
    chat.setAgent('dewey');
    chat.draft.set('Hi');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'HELLO.', imageUrl: null });
    fake.streams[0].complete();

    chat.setAgent('alice');
    expect(chat.messages().length).toBe(0);
    expect(chat.conversationId()).toBeNull();

  });

  it('Clicking another agent fades out first, then switches (the last one clicked wins)', () => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(Chat);
      const chat = fixture.componentInstance;
      fixture.detectChanges();
      const el = fixture.nativeElement as HTMLElement;
      const stage = el.querySelector('.stage')!;
      const [, claude, dewey] = el.querySelectorAll<HTMLButtonElement>('.agent-picker button');

      claude.click();
      fixture.detectChanges();
      expect(stage.classList).toContain('fading');
      expect(claude.getAttribute('aria-pressed')).toBe('true'); // the button lights up right away
      expect(chat.agent()).toBe('alice'); // still her on screen while it fades out

      vi.advanceTimersByTime(FADE_MS / 2);
      dewey.click();
      vi.advanceTimersByTime(FADE_MS / 2);
      fixture.detectChanges();
      expect(chat.agent()).toBe('dewey');
      expect(stage.classList).not.toContain('fading'); // fades back in

      dewey.click(); // already on an empty chat with him: nothing to fade
      expect(chat.switchingTo()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('A message sent during the fade goes to the agent you just picked, and stays on screen', () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      chat.switchAgent('claude');
      chat.draft.set('Hi');
      chat.send();
      expect(fake.requests[0]).toMatchObject({ agent: 'claude', conversationId: null });
      expect(chat.switchingTo()).toBeNull();

      fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'Hello.', imageUrl: null });
      fake.streams[0].complete();
      vi.advanceTimersByTime(FADE_MS); // the fade's timer was stopped, so it can't empty the new chat
      expect(chat.messages().length).toBe(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it('Clicking a saved chat fades to it once its messages are here; on startup there is no fade', () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      const answer = new Subject<StoredMessage[]>();
      vi.spyOn(fake, 'getMessages').mockReturnValue(answer);
      chat.setTemporary(true);
      chat.openFromSidebar(12);
      vi.advanceTimersByTime(FADE_MS * 5);
      expect(chat.fading()).toBe(false); // a slow server: the old chat stays visible
      expect(chat.temporary()).toBe(true); // and stays temporary

      answer.next([{ id: 30, role: 'user', text: 'Hi', createdAt: '2026-11-16T10:00:00Z', imageUrl: null }]);
      expect(chat.fading()).toBe(true);
      expect(chat.conversationId()).toBeNull(); // not yet: still fading out
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.fading()).toBe(false);
      expect(chat.conversationId()).toBe(12);
      expect(chat.temporary()).toBe(false);
      expect(chat.messages().length).toBe(1);

      chat.openFromSidebar(12); // already open: reloads without a fade
      answer.next([]);
      expect(chat.fading()).toBe(false);

      localStorage.setItem('alice.conversationId', '8');
      const reopened = create();
      answer.next([]);
      expect(reopened.fading()).toBe(false);
      expect(reopened.conversationId()).toBe(8);
    } finally {
      vi.useRealTimers();
    }
  });

  it('New chat fades to an empty chat, but not if it is already empty', () => {
    vi.useFakeTimers();
    try {
      fake.storedMessages = [
        { id: 30, role: 'user', text: 'Hi', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
        { id: 31, role: 'dewey', text: 'AT LAST.', createdAt: '2026-11-16T10:00:05Z', imageUrl: null },
      ];
      const chat = create();
      chat.openChat(12);
      chat.newChatFromSidebar();
      expect(chat.fading()).toBe(true);
      expect(chat.messages().length).toBe(2); // still there while it fades out
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.fading()).toBe(false);
      expect(chat.messages()).toEqual([]);
      expect(chat.conversationId()).toBeNull();
      expect(chat.agent()).toBe('dewey'); // still with him

      chat.setTemporary(true);
      chat.newChatFromSidebar(); // already empty: no fade, but Temporary still goes off
      expect(chat.fading()).toBe(false);
      expect(chat.temporary()).toBe(false);

      chat.switchAgent('claude');
      chat.newChatFromSidebar(); // during the fade to Claude: a new chat with Claude
      expect(chat.pickedAgent()).toBe('claude');
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.agent()).toBe('claude');

      chat.openFromSidebar(12);
      chat.newChatFromSidebar(); // during the fade to a saved chat: a new chat, not that one
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBeNull();
      expect(chat.messages()).toEqual([]);
      expect(chat.agent()).toBe('claude');

      const answer = new Subject<StoredMessage[]>();
      vi.spyOn(fake, 'getMessages').mockReturnValue(answer);
      chat.openFromSidebar(12);
      chat.newChatFromSidebar(); // while a saved chat loads: it must not open afterwards
      answer.next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('The Temporary switch moves right away, and fades to a new chat (on an empty chat too)', () => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(Chat);
      const chat = fixture.componentInstance;
      fixture.detectChanges();
      const el = fixture.nativeElement as HTMLElement;
      const box = el.querySelector<HTMLInputElement>('.toggle input')!;

      box.click();
      fixture.detectChanges();
      expect(box.checked).toBe(true);
      expect(chat.fading()).toBe(true);
      expect(el.querySelector('.notice')).toBeNull(); // the note comes with the fade in
      vi.advanceTimersByTime(FADE_MS);
      fixture.detectChanges();
      expect(chat.temporary()).toBe(true);
      expect(chat.fading()).toBe(false);
      expect(el.querySelector('.notice')).not.toBeNull();

      box.click(); // off, then on again during the fade: still on
      box.click();
      vi.advanceTimersByTime(FADE_MS);
      fixture.detectChanges();
      expect(chat.temporary()).toBe(true);
      expect(box.checked).toBe(true);

      box.click();
      vi.advanceTimersByTime(FADE_MS);
      fixture.detectChanges();
      expect(chat.temporary()).toBe(false);

      // On, but then you open a saved chat instead: the switch goes back to off.
      box.click();
      fixture.detectChanges();
      expect(box.checked).toBe(true);
      chat.openFromSidebar(12);
      fixture.detectChanges();
      expect(box.checked).toBe(false);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.temporary()).toBe(false);
      expect(chat.conversationId()).toBe(12);
    } finally {
      vi.useRealTimers();
    }
  });

  it('Temporary and an agent clicked during the same fade both count, in either order', () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      chat.switchTemporary(true);
      chat.switchAgent('claude');
      expect(chat.pickedTemporary()).toBe(true);
      vi.advanceTimersByTime(FADE_MS);
      expect([chat.agent(), chat.temporary()]).toEqual(['claude', true]);

      chat.switchAgent('dewey');
      chat.switchTemporary(false);
      expect(chat.pickedAgent()).toBe('dewey');
      vi.advanceTimersByTime(FADE_MS);
      expect([chat.agent(), chat.temporary()]).toEqual(['dewey', false]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('A message sent right after turning Temporary on is never saved', () => {
    const chat = create();
    chat.openChat(12); // from a saved chat
    chat.switchTemporary(true);
    chat.draft.set('Secret');
    chat.send(); // still fading out
    expect(fake.requests[0]).toMatchObject({ message: 'Secret', temporary: true, conversationId: null, history: [] });
    expect(chat.pickedTemporary()).toBe(true);
  });

  it('Turning Temporary on while a saved chat loads stops that chat from opening', () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      const answer = new Subject<StoredMessage[]>();
      vi.spyOn(fake, 'getMessages').mockReturnValue(answer);
      chat.openFromSidebar(12);
      chat.switchTemporary(true);
      answer.next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.temporary()).toBe(true);
      expect(chat.conversationId()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('While a saved chat loads, the last thing you do wins', () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      const answers: Record<number, Subject<StoredMessage[]>> = { 12: new Subject(), 13: new Subject() };
      vi.spyOn(fake, 'getMessages').mockImplementation((id) => answers[id!]);

      chat.openFromSidebar(12);
      chat.openFromSidebar(13); // two chats: the second, even if the first one's messages come later
      answers[13].next([]);
      answers[12].next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBe(13);

      chat.openFromSidebar(12);
      chat.switchAgent('claude'); // a chat, then an agent: the agent
      answers[12].next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.agent()).toBe('claude');
      expect(chat.conversationId()).toBeNull();

      chat.switchAgent('dewey');
      chat.openFromSidebar(13); // an agent, then a chat that's still loading when the fade ends: the chat
      vi.advanceTimersByTime(FADE_MS);
      answers[13].next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBe(13);

      chat.setTemporary(false); // a new chat
      chat.setAgent('claude');
      chat.openFromSidebar(12);
      chat.draft.set('Hi');
      chat.send(); // a chat still loading, then a message: it goes to the chat on screen, which stays
      answers[12].next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(fake.requests[0]).toMatchObject({ agent: 'claude', conversationId: null });
      expect(chat.messages().length).toBe(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it('A message sent while fading to a saved chat goes to that chat', () => {
    const chat = create();
    chat.openFromSidebar(12);
    expect(chat.fading()).toBe(true);
    chat.draft.set('Hi');
    chat.send();
    expect(chat.fading()).toBe(false);
    expect(fake.requests[0]).toMatchObject({ conversationId: 12, message: 'Hi' });
  });

  it('Opening a saved chat during the fade keeps that chat open', () => {
    vi.useFakeTimers();
    try {
      fake.storedMessages = [
        { id: 30, role: 'user', text: 'Hi', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
        { id: 31, role: 'dewey', text: 'AT LAST.', createdAt: '2026-11-16T10:00:05Z', imageUrl: null },
      ];
      const chat = create();
      chat.switchAgent('claude');
      chat.openFromSidebar(12);
      expect(chat.pickedAgent()).toBe('alice'); // Claude's button isn't lit anymore
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.agent()).toBe('dewey');
      expect(chat.messages().length).toBe(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it('Temporary chats work with all three, and stay on when you switch who you talk to', () => {
    const chat = create();
    chat.setAgent('dewey');
    chat.setTemporary(true);
    expect(chat.agent()).toBe('dewey');
    chat.draft.set('Hi');
    chat.send();
    expect(fake.requests[0]).toMatchObject({ temporary: true, agent: 'dewey', conversationId: null });

    fake.streams[0].next({ type: 'done', conversationId: null, reply: 'Salutations!', imageUrl: null });
    fake.streams[0].complete();
    chat.draft.set('say something');
    chat.send(); // the chat so far goes with it (the server keeps nothing)
    expect(fake.requests[1].history).toEqual([{ role: 'user', text: 'Hi' }, { role: 'dewey', text: 'Salutations!' }]);
    fake.streams[1].complete();

    chat.setAgent('claude');
    expect(chat.temporary()).toBe(true);
    expect(chat.messages().length).toBe(0);
  });

  it('Temporary chats with Claude: the browser keeps Claude\'s session and sends it back', () => {
    const chat = create();
    chat.setAgent('claude');
    chat.setTemporary(true);
    chat.draft.set('Add a Clear button');
    chat.send();
    expect(fake.requests[0].claudeSession).toBeUndefined(); // a fresh session
    fake.streams[0].next({ type: 'done', conversationId: null, reply: 'Added it.', imageUrl: null, claudeSession: 's-1' });
    fake.streams[0].complete();

    chat.draft.set('make it red');
    chat.send();
    expect(fake.requests[1]).toMatchObject({ temporary: true, agent: 'claude', claudeSession: 's-1' });

    fake.streams[1].complete();
    chat.setTemporary(true); // a new temporary chat: a new session
    chat.draft.set('something else');
    chat.send();
    expect(fake.requests[2].claudeSession).toBeUndefined();
  });

  it('DEWEY: a reopened chat of his is with him', () => {
    localStorage.setItem('alice.conversationId', '12');
    fake.storedMessages = [
      { id: 30, role: 'user', text: 'Hi', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
      { id: 31, role: 'dewey', text: 'AT LAST.', createdAt: '2026-11-16T10:00:05Z', imageUrl: null },
    ];
    const chat = create();

    expect(chat.agent()).toBe('dewey');
    chat.regenerate(1);
    expect(fake.requests[0]).toMatchObject({ conversationId: 12, answerAgainFrom: 30 });
    expect(chat.messages()[1]).toMatchObject({ role: 'dewey', text: '' }); // he answers again, not ALICE
  });

  it('D.E.W.E.Y.: you ask him to inspect in the chat, and his cards show in his reply', () => {
    const chat = create();
    chat.setAgent('dewey');
    chat.draft.set('inspect'); chat.send(); // the server sees "inspect" and runs his inspection
    expect(fake.requests[0]).toMatchObject({ message: 'inspect', agent: 'dewey', conversationId: null });
    expect(chat.messages()[0]).toMatchObject({ role: 'user', text: 'inspect' });

    fake.streams[0].next({ type: 'finding', ...FINDING });
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'CLUTTER!', imageUrl: null, aliceMessageId: 21 });
    fake.streams[0].complete();
    expect(chat.messages()[1].findings).toEqual([FINDING]);
  });

  it('D.E.W.E.Y.: approving a merge sends your edited text and shows the result', () => {
    const chat = create();
    chat.setAgent('dewey');
    chat.draft.set('inspect'); chat.send();
    fake.streams[0].next({ type: 'finding', ...FINDING });
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'CLUTTER!', imageUrl: null, aliceMessageId: 21 });
    fake.streams[0].complete();

    chat.answerFinding(1, chat.messages()[1].findings![0], true, 'Biscuit is a beagle');

    expect(fake.findingAnswers).toEqual([{ messageId: 21, findingId: 'f1', approve: true, text: 'Biscuit is a beagle' }]);
    expect(chat.messages()[1].findings![0]).toMatchObject({ state: 'done', result: 'Merged.' });
    chat.answerFinding(1, chat.messages()[1].findings![0], true); // already answered: not sent again
    expect(fake.findingAnswers.length).toBe(1);
  });

  it('D.E.W.E.Y.: a card that fails says why and can be tried again', () => {
    const chat = create();
    chat.setAgent('dewey');
    chat.draft.set('inspect'); chat.send();
    fake.streams[0].next({ type: 'finding', ...FINDING });
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'CLUTTER!', imageUrl: null, aliceMessageId: 21 });
    fake.streams[0].complete();
    fake.findingReply = throwError(() => ({ error: 'These facts changed since the inspection. Inspect again.' }));

    chat.answerFinding(1, chat.messages()[1].findings![0], true);

    expect(chat.messages()[1].findings![0]).toMatchObject({ state: 'open', working: false, error: 'These facts changed since the inspection. Inspect again.' });
  });

  it('D.E.W.E.Y.: a reopened inspection shows its answered cards', () => {
    localStorage.setItem('alice.conversationId', '9');
    fake.storedMessages = [
      { id: 20, role: 'user', text: '🧹 Inspect', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
      { id: 21, role: 'dewey', text: 'CLUTTER!', createdAt: '2026-11-16T10:00:05Z', imageUrl: null,
        agentLog: [{ type: 'finding', ...FINDING, state: 'skipped' }] },
    ];
    const chat = create();
    expect(chat.messages()[1].findings![0].state).toBe('skipped');
  });

  it('D.E.W.E.Y.: conflict and out-of-date cards send which button you chose', () => {
    const chat = create();
    chat.setAgent('dewey');
    chat.draft.set('inspect'); chat.send();
    fake.streams[0].next({ type: 'finding', ...FINDING, id: 'f1', action: 'resolve_conflict', kind: 'conflicting_facts' });
    fake.streams[0].next({ type: 'finding', ...FINDING, id: 'f2', action: 'review_fact', kind: 'stale_facts' });
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'CLUTTER!', imageUrl: null, aliceMessageId: 21 });
    fake.streams[0].complete();
    const [conflict, stale] = chat.messages()[1].findings!;

    chat.answerFinding(1, conflict, true, undefined, 'keep_second');
    chat.answerFinding(1, stale, true, 'User plays piano', 'edit');

    expect(fake.findingAnswers).toEqual([
      { messageId: 21, findingId: 'f1', approve: true, text: undefined, choice: 'keep_second' },
      { messageId: 21, findingId: 'f2', approve: true, text: 'User plays piano', choice: 'edit' },
    ]);
  });

  it('D.E.W.E.Y.: "Open chat" on a reminder card opens that chat', () => {
    fake.storedMessages = [{ id: 1, role: 'user', text: 'Add a Clear button', createdAt: '2026-11-16T10:00:00Z', imageUrl: null }];
    const chat = create();
    vi.useFakeTimers();
    try {
      chat.openFromCard(114);
      vi.advanceTimersByTime(FADE_MS); // it fades to that chat
      expect(chat.conversationId()).toBe(114);
    } finally {
      vi.useRealTimers();
    }
  });

  it('D.E.W.E.Y.: his button shows how many nightly cards are waiting, and updates after an answer', () => {
    fake.deweyWaiting = 3;
    const chat = create();
    expect(chat.deweyWaiting()).toBe(3);

    chat.setAgent('dewey');
    chat.draft.set('inspect'); chat.send();
    fake.streams[0].next({ type: 'finding', ...FINDING });
    fake.streams[0].next({ type: 'done', conversationId: 9, reply: 'CLUTTER!', imageUrl: null, aliceMessageId: 21 });
    fake.streams[0].complete();
    fake.deweyWaiting = 2;
    chat.answerFinding(1, chat.messages()[1].findings![0], false);
    expect(chat.deweyWaiting()).toBe(2);
  });

  it("D.E.W.E.Y.: ↻ on an inspection sends the same words again (so the server inspects again)", () => {
    localStorage.setItem('alice.conversationId', '9');
    fake.storedMessages = [
      { id: 20, role: 'user', text: 'inspect', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
      { id: 21, role: 'dewey', text: 'CLUTTER!', createdAt: '2026-11-16T10:00:05Z', imageUrl: null },
    ];
    const chat = create();
    chat.regenerate(1);
    expect(fake.requests[0]).toMatchObject({ answerAgainFrom: 20, message: 'inspect', agent: 'dewey' });
  });

  it('Claude: a direct chat sends your message to Claude', () => {
    const chat = create();
    chat.setAgent('claude');
    chat.draft.set('Add a Clear button');
    chat.send();

    expect(fake.requests[0]).toMatchObject({ conversationId: null, agent: 'claude' });
    expect(chat.messages()[1].role).toBe('claude');
    // Claude's work shows in the reply, as when ALICE asks it.
    fake.streams[0].next({ type: 'approval', id: 'a1', title: 'Edit chat.html', detail: '+ <button>' });
    expect(chat.messages()[1].work?.length).toBe(1);
    fake.streams[0].next({ type: 'done', conversationId: 15, reply: 'Added it.', imageUrl: null });
    fake.streams[0].complete();
    expect(chat.messages()[1].text).toBe('Added it.');
    expect(chat.canMarkVoice(1)).toBe(false); // Claude's replies never train her voice
  });


  it('Claude: a reopened chat of Claude\'s is with Claude', () => {
    localStorage.setItem('alice.conversationId', '15');
    fake.storedMessages = [
      { id: 40, role: 'user', text: 'Add a Clear button', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
      { id: 41, role: 'claude', text: 'Added it.', createdAt: '2026-11-16T10:00:05Z', imageUrl: null },
    ];
    const chat = create();
    expect(chat.agent()).toBe('claude');
  });

  it('sends a different request id for each message', () => {
    const chat = create();
    chat.draft.set('One');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'ok', imageUrl: null });
    fake.streams[0].complete();
    chat.draft.set('Two');
    chat.send();

    expect(fake.requests[1].conversationId).toBe(7);
    expect(fake.requests[0].requestId).not.toBe(fake.requests[1].requestId);
  });

  it('retries once with the SAME request id if the connection fails', async () => {
    vi.useFakeTimers();
    const chat = create();
    fake.failNext = 1;
    chat.draft.set('Hello');
    chat.send();
    await vi.advanceTimersByTimeAsync(1000);

    expect(fake.requests.length).toBe(2);
    expect(fake.requests[1].requestId).toBe(fake.requests[0].requestId);
    vi.useRealTimers();
  });

  it('shows a message and unlocks sending when it keeps failing', async () => {
    vi.useFakeTimers();
    const log = vi.spyOn(console, 'log').mockImplementation(() => {});
    const chat = create();
    fake.failNext = 2;
    chat.draft.set('Hello');
    chat.send();
    await vi.advanceTimersByTimeAsync(1000);

    expect(chat.sending()).toBe(false);
    expect(chat.messages()[1].text).toContain('could not reach A.L.I.C.E.');
    log.mockRestore();
    vi.useRealTimers();
  });

  it('shows an image when ALICE creates one', () => {
    const chat = create();
    chat.draft.set('Draw a rock');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Here is a rock.', imageUrl: '/api/images/4' });
    expect(chat.messages()[1].imageUrl).toBe('/api/images/4');
  });

  it('temporary chats send the history and are not remembered', () => {
    const chat = create();
    chat.setTemporary(true);
    chat.draft.set('First');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: null, reply: 'Reply one', imageUrl: null });
    fake.streams[0].complete();
    chat.draft.set('Second');
    chat.send();

    expect(fake.requests[1]).toMatchObject({ temporary: true, conversationId: null });
    expect(fake.requests[1].history).toEqual([
      { role: 'user', text: 'First' },
      { role: 'alice', text: 'Reply one' },
    ]);
    expect(localStorage.getItem('alice.conversationId')).toBeNull();
  });

  it('reopens the last chat after a reload', () => {
    localStorage.setItem('alice.conversationId', '12');
    fake.storedMessages = [
      { role: 'user', text: 'Hi', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
      { role: 'alice', text: 'Hello!', createdAt: '2026-11-16T10:00:05Z', imageUrl: '/api/images/1' },
    ];
    const chat = create();

    expect(chat.conversationId()).toBe(12);
    expect(chat.messages().length).toBe(2);
    expect(chat.messages()[1].imageUrl).toBe('/api/images/1');
    expect(chat.messages()[0].time).toBeInstanceOf(Date);
  });

  it('starts a new chat', () => {
    localStorage.setItem('alice.conversationId', '12');
    const chat = create();
    chat.newChat();

    expect(chat.conversationId()).toBeNull();
    expect(chat.messages()).toEqual([]);
    expect(localStorage.getItem('alice.conversationId')).toBeNull();
  });

  it("shows Claude's progress and approval cards, and sends your answer", () => {
    const chat = create();
    chat.draft.set('Have Claude add a Clear button');
    chat.send();

    fake.streams[0].next({ type: 'progress', text: 'Reading chat.html' });
    fake.streams[0].next({ type: 'approval', id: 'a1', title: 'Edit chat.html', detail: '+ <button>Clear</button>' });

    expect(chat.messages()[1].work?.[0]).toEqual({ kind: 'step', text: 'Reading chat.html' });
    expect(cards(chat)[0]).toMatchObject({ id: 'a1', state: 'waiting' });

    chat.answer(cards(chat)[0], true);
    expect(fake.answers).toEqual([{ id: 'a1', approve: true, allEditsToFile: false }]);
    expect(cards(chat)[0].state).toBe('approved');

    fake.streams[0].next({ type: 'approval', id: 'a2', title: 'Run a command', detail: 'git status' });
    fake.streams[0].next({ type: 'approval_done', id: 'a2', approved: false }); // e.g. timed out
    expect(cards(chat)[1].state).toBe('denied');
  });

  it('offers "approve all edits to this file" only on file edit cards', () => {
    const chat = create();
    chat.draft.set('Restyle the chat');
    chat.send();

    fake.streams[0].next({ type: 'approval', id: 'e1', title: 'Edit chat.css', detail: '+ color: red;', file: 'alice.client\\src\\app\\chat\\chat.css' });
    fake.streams[0].next({ type: 'approval', id: 'c1', title: 'Run a command', detail: 'npm test', file: null });
    const [edit, command] = cards(chat);
    expect(edit.file).toBe('alice.client\\src\\app\\chat\\chat.css');
    expect(command.file).toBeNull(); // commands never get the bulk button

    chat.answer(edit, true, true);
    expect(fake.answers).toEqual([{ id: 'e1', approve: true, allEditsToFile: true }]);
    expect(cards(chat)[0].state).toBe('approved_file');
  });

  it("reopened chats show Claude's saved work", () => {
    localStorage.setItem('alice.conversationId', '12');
    fake.storedMessages = [
      { role: 'user', text: 'Make it red', createdAt: '2026-11-17T20:40:00Z', imageUrl: null },
      {
        role: 'alice', text: 'Done.', createdAt: '2026-11-17T20:41:00Z', imageUrl: null,
        agentLog: [
          { type: 'narration', text: 'I will edit the h1 rule.' },
          { type: 'file_change', file: 'chat.css', added: 1, removed: 0, diff: '+ color: red;' },
          { type: 'checklist', items: [{ text: 'Make h1 red', status: 'completed' }] },
        ],
      },
    ];
    const chat = create();
    expect(chat.messages()[1].work?.map((w) => w.kind)).toEqual(['narration', 'file_change']);
    expect(chat.messages()[1].checklist?.[0].status).toBe('completed');
  });

  it('Enter sends, Shift+Enter makes a new line', () => {
    const chat = create();
    chat.draft.set('line one');

    const shiftEnter = new KeyboardEvent('keydown', { key: 'Enter', shiftKey: true, cancelable: true });
    chat.onKeydown(shiftEnter);
    expect(shiftEnter.defaultPrevented).toBe(false); // the box adds the new line itself
    expect(fake.requests.length).toBe(0);            // nothing sent

    const enter = new KeyboardEvent('keydown', { key: 'Enter', cancelable: true });
    chat.onKeydown(enter);
    expect(enter.defaultPrevented).toBe(true);       // no stray new line
    expect(fake.requests[0].message).toBe('line one');
  });

  it('empties the box even when Enter comes before the page has updated', () => {
    const fixture = TestBed.createComponent(Chat);
    fixture.detectChanges();
    const box: HTMLTextAreaElement = fixture.nativeElement.querySelector('form textarea');

    // Type and press Enter with no page update in between (a fast typist, or a paste then Enter).
    box.value = 'hello';
    box.dispatchEvent(new Event('input'));
    fixture.componentInstance.onKeydown(new KeyboardEvent('keydown', { key: 'Enter', cancelable: true }));
    fixture.detectChanges();

    expect(fake.requests[0].message).toBe('hello');
    expect(box.value).toBe(''); // used to keep "hello" and add the next message onto it
  });

  it('shows a spinner until the first words arrive', () => {
    const fixture = TestBed.createComponent(Chat);
    const chat = fixture.componentInstance;
    const thinking = () => fixture.nativeElement.querySelector('.thinking') as HTMLElement | null;

    chat.draft.set('Hello');
    chat.send();
    fixture.detectChanges();
    expect(thinking()?.textContent).toContain('Thinking…');

    fake.streams[0].next({ type: 'progress', text: 'Read chat.css' }); // Claude started working
    fixture.detectChanges();
    expect(thinking()?.textContent).toContain('Working…');

    fake.streams[0].next({ type: 'delta', text: 'Hi' });                // first words: spinner goes away
    fixture.detectChanges();
    expect(thinking()).toBeNull();
  });

  it('counts the seconds while waiting, then stops', async () => {
    vi.useFakeTimers();
    const chat = create();
    chat.draft.set('Hello');
    chat.send();
    expect(chat.elapsed()).toBe('0s');

    await vi.advanceTimersByTimeAsync(12_000);
    expect(chat.elapsed()).toBe('12s');

    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Hi', imageUrl: null });
    fake.streams[0].complete();
    expect(chat.elapsed()).toBe(''); // done: timer cleared
    vi.useRealTimers();
  });

  it('formats elapsed time like "12s" and "1m 05s"', () => {
    expect(formatElapsed(0)).toBe('0s');
    expect(formatElapsed(59_999)).toBe('59s');
    expect(formatElapsed(65_000)).toBe('1m 05s');
    expect(formatElapsed(32 * 60_000 + 1_000)).toBe('32m 01s');
  });

  it('Stop cancels the reply, keeps what was written, and closes waiting cards', () => {
    const chat = create();
    chat.draft.set('Write a long story');
    chat.send();
    fake.streams[0].next({ type: 'delta', text: 'Once upon a time' });
    fake.streams[0].next({ type: 'approval', id: 'a1', title: 'Edit chat.css', detail: '+ x', file: 'chat.css' });

    chat.stop();

    expect(fake.streams[0].observed).toBe(false);   // unsubscribed = connection closed = server stops
    expect(chat.sending()).toBe(false);
    expect(chat.elapsed()).toBe('');
    expect(chat.messages()[1].text).toBe('Once upon a time\n\n*(stopped)*');
    expect(cards(chat)[0].state).toBe('denied');
  });

  it('Esc stops too, and Stop does nothing when idle', () => {
    const chat = create();
    chat.stop(); // nothing running: no change
    expect(chat.messages()).toEqual([]);

    chat.draft.set('Hello');
    chat.send();
    chat.onKeydown(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(chat.sending()).toBe(false);
    expect(chat.messages()[1].text).toBe('*(stopped)*');
  });

  // ---- Attachments ----

  const png = () => new File([new Uint8Array([137, 80, 78, 71])], 'shot.png', { type: 'image/png' });

  it('attaches files, sends them with the message, and shows them in your bubble', async () => {
    const chat = create();
    await chat.addFiles([png(), new File(['hello'], 'notes.txt', { type: 'text/plain' })]);
    expect(chat.pending().map((p) => p.name)).toEqual(['shot.png', 'notes.txt']);

    chat.draft.set('What is this?');
    chat.send();

    expect(fake.requests[0].attachments).toEqual([
      { name: 'shot.png', contentType: 'image/png', base64: 'iVBORw==' },
      { name: 'notes.txt', contentType: 'text/plain', base64: 'aGVsbG8=' }, // "hello"
    ]);
    expect(chat.messages()[0].attachments?.[0].url).toBe('data:image/png;base64,iVBORw==');
    expect(chat.pending()).toEqual([]); // the previews are cleared
  });

  it('can send just a file, with no text', async () => {
    const chat = create();
    await chat.addFiles([png()]);
    chat.send();
    expect(fake.requests[0]).toMatchObject({ message: '' });
    expect(fake.requests[0].attachments?.length).toBe(1);
  });

  it('removes a waiting file with ×', async () => {
    const chat = create();
    await chat.addFiles([png(), new File(['x'], 'a.md', { type: '' })]);
    chat.removeAttachment(0);
    expect(chat.pending().map((p) => p.name)).toEqual(['a.md']);
  });

  it('refuses files that are too big, the wrong kind, or too many', async () => {
    const chat = create();
    const big = new File([new Uint8Array(11 * 1024 * 1024)], 'big.png', { type: 'image/png' });
    await chat.addFiles([big]);
    expect(chat.attachError()).toContain('too big');

    await chat.addFiles([new File(['x'], 'setup.exe', { type: 'application/x-msdownload' })]);
    expect(chat.attachError()).toContain("can't be attached");

    await chat.addFiles([png(), png(), png(), png(), png(), png()]);
    expect(chat.pending().length).toBe(5);
    expect(chat.attachError()).toContain('at most 5');
  });

  it('pasting a screenshot attaches it; pasting text pastes normally', async () => {
    const chat = create();
    // The test browser has no real clipboard, so make a pretend paste event holding these files.
    const paste = (files: File[]) => {
      const event = new Event('paste', { cancelable: true }) as ClipboardEvent;
      Object.defineProperty(event, 'clipboardData', { value: { files } });
      return event;
    };

    const pasteFile = paste([png()]);
    chat.onPaste(pasteFile);
    expect(pasteFile.defaultPrevented).toBe(true);
    await vi.waitFor(() => expect(chat.pending().length).toBe(1));

    const pasteText = paste([]); // text only: no files
    chat.onPaste(pasteText);
    expect(pasteText.defaultPrevented).toBe(false);
  });

  it('reopened chats show your attachments', () => {
    localStorage.setItem('alice.conversationId', '12');
    fake.storedMessages = [{
      role: 'user', text: 'Look', createdAt: '2026-11-18T10:00:00Z', imageUrl: null,
      attachments: [{ name: 'shot.png', contentType: 'image/png', url: '/api/attachments/3' }],
    }];
    const chat = create();
    expect(chat.messages()[0].attachments?.[0].url).toBe('/api/attachments/3');
  });

  // ---- The chat list (sidebar) ----

  const rocksChat = { id: 7, title: 'Rocks', createdAt: '2026-11-19T10:00:00Z', updatedAt: '2026-11-19T10:00:00Z' };
  const pastaChat = { id: 8, title: 'Pasta', createdAt: '2026-11-18T10:00:00Z', updatedAt: '2026-11-18T10:00:00Z' };

  it('searches after you stop typing, with only the last text', async () => {
    vi.useFakeTimers();
    const chat = create();
    chat.onSearch('gra');
    chat.onSearch('granite');
    expect(fake.searchedFor).toEqual([]);   // not every letter
    await vi.advanceTimersByTimeAsync(300);
    expect(fake.searchedFor).toEqual(['granite']);
    vi.useRealTimers();
  });

  it('renames a chat right away and tells the server', () => {
    fake.chatList = [rocksChat];
    const chat = create();
    chat.renameChat({ id: 7, title: 'Rock collection' });
    expect(chat.conversations()[0].title).toBe('Rock collection');
    expect(fake.renamed).toEqual([{ id: 7, title: 'Rock collection' }]);
  });

  it('deleting the open chat empties the screen', () => {
    fake.chatList = [rocksChat, pastaChat];
    localStorage.setItem('alice.conversationId', '7');
    fake.storedMessages = [{ role: 'user', text: 'Hi', createdAt: '2026-11-19T10:00:00Z', imageUrl: null }];
    vi.useFakeTimers();
    try {
      const chat = create();
      expect(chat.conversationId()).toBe(7);

      chat.deleteChat(7);
      expect(fake.deleted).toEqual([7]);
      expect(chat.conversations().map((c) => c.id)).toEqual([8]);
      expect(localStorage.getItem('alice.conversationId')).toBeNull(); // a reload won't look for it
      expect(chat.fading()).toBe(true);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.fading()).toBe(false);
      expect(chat.conversationId()).toBeNull();
      expect(chat.messages()).toEqual([]);

      chat.openChat(8);
      chat.deleteChat(9); // not the open one: nothing happens on screen
      expect(chat.fading()).toBe(false);
      expect(chat.conversationId()).toBe(8);
    } finally {
      vi.useRealTimers();
    }
  });

  it('While a deleted chat fades out: no Regenerate in it, and a new message starts a new chat', () => {
    fake.storedMessages = [
      { id: 30, role: 'user', text: 'Hi', createdAt: '2026-11-16T10:00:00Z', imageUrl: null },
      { id: 31, role: 'dewey', text: 'AT LAST.', createdAt: '2026-11-16T10:00:05Z', imageUrl: null },
    ];
    const chat = create();
    chat.openChat(7);
    chat.deleteChat(7);
    chat.regenerate(1);
    expect(fake.requests).toEqual([]);

    chat.draft.set('Hello');
    chat.send();
    expect(fake.requests[0]).toMatchObject({ conversationId: null, message: 'Hello', agent: 'dewey', temporary: false });
    expect(chat.messages().length).toBe(2); // only the new message and its reply
  });

  it('Deleting the open chat while fading to something else keeps what you picked', () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      chat.openChat(7);
      chat.openFromSidebar(8);
      chat.deleteChat(7);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBe(8);
      expect(localStorage.getItem('alice.conversationId')).toBe('8');

      chat.switchAgent('claude');
      chat.switchTemporary(true);
      chat.deleteChat(8);
      vi.advanceTimersByTime(FADE_MS);
      expect([chat.agent(), chat.temporary(), chat.conversationId()]).toEqual(['claude', true, null]);
    } finally {
      vi.useRealTimers();
    }
  });

  it("A chat deleted while it's loading or fading in doesn't come back", () => {
    vi.useFakeTimers();
    try {
      const chat = create();
      chat.openFromSidebar(12);
      chat.deleteChat(12); // fading to it
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBeNull();

      const answer = new Subject<StoredMessage[]>();
      vi.spyOn(fake, 'getMessages').mockReturnValue(answer);
      chat.openFromSidebar(13);
      chat.deleteChat(13); // still loading
      answer.next([]);
      vi.advanceTimersByTime(FADE_MS);
      expect(chat.conversationId()).toBeNull();
      expect(localStorage.getItem('alice.conversationId')).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it("can't switch chats while ALICE is replying", () => {
    const chat = create();
    chat.draft.set('Hello');
    chat.send();
    chat.openFromSidebar(8);
    chat.newChatFromSidebar();
    expect(chat.messages().length).toBe(2); // still this chat
  });

  // ---- Edit and Regenerate ----

  // A saved chat: you asked, ALICE answered (your message has id 41).
  function answeredChat() {
    const chat = create();
    chat.draft.set('Which rock is best?');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Granite.', imageUrl: null, userMessageId: 41 });
    fake.streams[0].complete();
    return chat;
  }

  it('remembers your message id when the reply is done', () => {
    const chat = answeredChat();
    expect(chat.messages()[0].id).toBe(41);
    expect(chat.canAnswerAgain(0)).toBe(true);
  });

  // ---- Her voice: 👍 / ✏️ ----

  function ownModelReply(extra: Partial<StreamEvent & { type: 'done' }> = {}) {
    const chat = create();
    chat.draft.set('Hi!');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Hey! What can I do?', imageUrl: null,
      userMessageId: 41, aliceMessageId: 42, ownModel: true, ...extra });
    fake.streams[0].complete();
    return chat;
  }

  it('👍 marks her own reply, and a second click removes the mark', () => {
    const chat = ownModelReply();
    chat.toggleApprove(1);
    expect(fake.voiceMarks[0]).toEqual({ id: 42, mark: { kind: 'approved' } });
    expect(chat.messages()[1].voice).toEqual({ kind: 'approved' });
    chat.toggleApprove(1);
    expect(fake.voiceMarks[1]).toEqual({ id: 42, mark: null });
    expect(chat.messages()[1].voice).toBeUndefined();
  });

  it("can't 👍 a reply another AI wrote, but can rewrite it", () => {
    const chat = ownModelReply({ ownModel: false });
    chat.toggleApprove(1);
    expect(fake.voiceMarks).toEqual([]);
    chat.startRewrite(1);
    expect(chat.rewriteDraft()).toBe('Hey! What can I do?'); // starts from her words
    chat.rewriteDraft.set('  Hey you. What are we up to?  ');
    chat.saveRewrite();
    expect(fake.voiceMarks[0]).toEqual({ id: 42, mark: { kind: 'rewritten', text: 'Hey you. What are we up to?' } });
    expect(chat.rewriting()).toBeNull();
    expect(chat.messages()[1].text).toBe('Hey! What can I do?'); // the chat keeps her original
  });

  it('reopening a rewrite starts from your rewrite', () => {
    fake.storedMessages = [
      { id: 1, role: 'user', text: 'Hi!', createdAt: '2026-11-23T10:00:00Z', imageUrl: null },
      { id: 2, role: 'alice', text: 'Hello.', createdAt: '2026-11-23T10:00:05Z', imageUrl: null, ownModel: true,
        voice: { kind: 'rewritten', text: 'Hey!' } },
    ];
    const chat = create();
    chat.openChat(7);
    chat.startRewrite(1);
    expect(chat.rewriteDraft()).toBe('Hey!');
  });

  it("puts the mark back and says why when the server refuses", () => {
    const chat = ownModelReply();
    fake.voiceAnswer = throwError(() => ({ status: 400, error: 'Replies that used a tool can\'t be used.' }));
    chat.toggleApprove(1);
    expect(chat.messages()[1].voice).toBeUndefined();
    expect(chat.voiceError()).toEqual({ index: 1, text: "Replies that used a tool can't be used." });
  });

  it('no 👍 / ✏️ in temporary chats, on replies that used tools, or while she is replying', () => {
    const chat = ownModelReply();
    expect(chat.canMarkVoice(1)).toBe(true);
    chat.messages.update((list) => list.map((m, i) => (i === 1 ? { ...m, tools: [{ tool: 'save_memory', label: 'Saved a memory' }] } : m)));
    expect(chat.canMarkVoice(1)).toBe(false);
    chat.messages.update((list) => list.map((m, i) => (i === 1 ? { ...m, tools: undefined } : m)));
    chat.temporary.set(true);
    expect(chat.canMarkVoice(1)).toBe(false);
    chat.temporary.set(false);
    chat.draft.set('Another');
    chat.send();                        // her next reply is on its way
    expect(chat.canMarkVoice(3)).toBe(false);
    expect(chat.canMarkVoice(1)).toBe(true); // earlier replies still can
  });

  it('Regenerate asks the server to answer your message again', () => {
    const chat = answeredChat();
    chat.regenerate(1);
    expect(fake.requests[1]).toMatchObject({ conversationId: 7, message: 'Which rock is best?', answerAgainFrom: 41 });
    expect(fake.requests[1].requestId).not.toBe(fake.requests[0].requestId);
    expect(chat.messages().map((m) => m.text)).toEqual(['Which rock is best?', '']); // old reply gone, new one coming
  });

  it('Edit sends the new text and removes what came after', () => {
    const chat = answeredChat();
    chat.startEdit(0);
    expect(chat.editDraft()).toBe('Which rock is best?');
    chat.editDraft.set('Which rock is shiniest?');
    chat.saveEdit();

    expect(chat.editing()).toBeNull();
    expect(fake.requests[1]).toMatchObject({ message: 'Which rock is shiniest?', answerAgainFrom: 41 });
    expect(chat.messages()[0].text).toBe('Which rock is shiniest?');
    expect(chat.messages().length).toBe(2);
  });

  it('Esc cancels an edit, and nothing is sent', () => {
    const chat = answeredChat();
    chat.startEdit(0);
    chat.onEditKeydown(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(chat.editing()).toBeNull();
    expect(fake.requests.length).toBe(1);
  });

  it('warns before replacing a reply whose Claude changes were not undone', () => {
    const chat = create();
    chat.draft.set('Make it red');
    chat.send();
    fake.streams[0].next({ type: 'undo_available', id: 'u1', files: [{ file: 'chat.css', change: 'edited', canUndo: true }] });
    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Done.', imageUrl: null, userMessageId: 41 });
    fake.streams[0].complete();

    chat.confirmAction = () => false; // you click Cancel on the warning
    chat.regenerate(1);
    expect(fake.requests.length).toBe(1);
    expect(chat.messages()[1].text).toBe('Done.'); // nothing removed
  });

  it('temporary chats regenerate from the browser (history, no saved ids)', () => {
    const chat = create();
    chat.setTemporary(true);
    chat.draft.set('Hi');
    chat.send();
    fake.streams[0].next({ type: 'done', conversationId: null, reply: 'Hello!', imageUrl: null });
    fake.streams[0].complete();

    chat.regenerate(1);
    expect(fake.requests[1]).toMatchObject({ message: 'Hi', temporary: true, history: [] });
    expect(fake.requests[1].answerAgainFrom).toBeUndefined();
  });

  it('can neither edit nor regenerate while ALICE is replying', () => {
    const chat = create();
    chat.draft.set('Hello');
    chat.send();
    expect(chat.canAnswerAgain(0)).toBe(false);
  });

  // ---- Plan first ----

  it("shows Claude's plan and sends your suggested changes", () => {
    const fixture = TestBed.createComponent(Chat);
    const chat = fixture.componentInstance;
    chat.draft.set('Redesign the Memory page');
    chat.send();
    fake.streams[0].next({ type: 'approval', id: 'p1', title: "Claude's plan", detail: '1. **Stack** the buttons', file: null, kind: 'plan' });
    fixture.detectChanges();

    const card = fixture.nativeElement.querySelector('.approval.plan') as HTMLElement;
    expect(card.querySelector('.plan-text strong')?.textContent).toBe('Stack'); // the plan is shown as Markdown
    expect(card.textContent).toContain('Approve plan');
    expect(card.textContent).not.toContain('Approve all edits'); // that's only for file edits

    chat.answer(cards(chat)[0], false, false, '  Keep the Delete button red  ');
    expect(fake.answers).toEqual([{ id: 'p1', approve: false, allEditsToFile: false, feedback: 'Keep the Delete button red' }]);
    expect(cards(chat)[0]).toMatchObject({ state: 'feedback', feedback: 'Keep the Delete button red' });

    // Claude revises and proposes again; this time you approve.
    fake.streams[0].next({ type: 'approval_done', id: 'p1', approved: false, feedback: 'Keep the Delete button red' });
    fake.streams[0].next({ type: 'approval', id: 'p2', title: "Claude's plan", detail: '1. Stack, keep red', file: null, kind: 'plan' });
    chat.answer(cards(chat)[1], true);
    expect(fake.answers[1]).toMatchObject({ id: 'p2', approve: true });
    expect(cards(chat)[1].state).toBe('approved');
  });

  it('a reopened chat shows what you asked to change on a plan', () => {
    localStorage.setItem('alice.conversationId', '12');
    fake.storedMessages = [{
      role: 'alice', text: 'Done.', createdAt: '2026-11-19T10:00:00Z', imageUrl: null,
      agentLog: [
        { type: 'approval', id: 'p1', title: "Claude's plan", detail: 'Plan', file: null, kind: 'plan' },
        { type: 'approval_done', id: 'p1', approved: false, feedback: 'Smaller, please' },
      ],
    }];
    const plan = (create().messages()[0].work ?? [])[0];
    expect(plan.kind === 'approval' && plan.approval).toMatchObject({ kind: 'plan', state: 'feedback', feedback: 'Smaller, please' });
  });

  // ---- Undo a Claude task ----

  // A finished reply in which Claude edited chat.css and created new.ts.
  function finishedClaudeReply() {
    const chat = create();
    chat.draft.set('Make it red');
    chat.send();
    fake.streams[0].next({ type: 'undo_available', id: 'u1', files: [{ file: 'chat.css', change: 'edited', canUndo: true }] });
    fake.streams[0].next({ type: 'undo_available', id: 'u1', files: [
      { file: 'chat.css', change: 'edited', canUndo: true }, { file: 'new.ts', change: 'created', canUndo: true }] });
    expect(chat.messages()[1].undo?.files.length).toBe(2); // the newest list counts
    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Done.', imageUrl: null });
    fake.streams[0].complete();
    return chat;
  }

  it('Undo asks first, then puts the files back and notes it in the reply', () => {
    const chat = finishedClaudeReply();
    chat.askUndo(1);
    expect(chat.messages()[1].undo?.state).toBe('confirm');
    expect(fake.undos).toEqual([]); // nothing happens until "Yes, undo"

    chat.confirmUndo(1);
    expect(fake.undos).toEqual(['u1']);
    expect(chat.messages()[1].undo?.state).toBe('done');
    expect(chat.messages()[1].text).toBe('Done.\n\n*↩ undone: restored chat.css.*');
  });

  it('Cancel leaves everything as it was', () => {
    const chat = finishedClaudeReply();
    chat.askUndo(1);
    chat.cancelUndo(1);
    expect(chat.messages()[1].undo?.state).toBe('available');
    expect(fake.undos).toEqual([]);
  });

  it('says so when the changes can no longer be undone', () => {
    const chat = finishedClaudeReply();
    fake.undoAnswer = throwError(() => ({ status: 404 }));
    chat.confirmUndo(1);
    expect(chat.messages()[1].undo?.state).toBe('gone');
    expect(chat.messages()[1].undo?.error).toContain("can't be undone");
    expect(chat.messages()[1].text).toBe('Done.');
  });

  it('hides the Undo button while Claude is still working', () => {
    const fixture = TestBed.createComponent(Chat);
    const chat = fixture.componentInstance;
    chat.draft.set('Make it red');
    chat.send();
    fake.streams[0].next({ type: 'undo_available', id: 'u1', files: [{ file: 'chat.css', change: 'edited', canUndo: true }] });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.undo')).toBeNull();

    fake.streams[0].next({ type: 'done', conversationId: 7, reply: 'Done.', imageUrl: null });
    fake.streams[0].complete();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.undo')?.textContent).toContain("Undo Claude's changes (1 file)");
  });

  it('a reopened chat remembers that it was undone', () => {
    localStorage.setItem('alice.conversationId', '12');
    fake.storedMessages = [{
      role: 'alice', text: 'Done.', createdAt: '2026-11-19T10:00:00Z', imageUrl: null,
      agentLog: [
        { type: 'undo_available', id: 'u1', files: [{ file: 'chat.css', change: 'edited', canUndo: true }] },
        { type: 'undone', id: 'u1' },
      ],
    }];
    expect(create().messages()[0].undo?.state).toBe('done');
  });

  it('describes what Undo will do in plain words', () => {
    expect(undoDescription([{ file: 'chat.css', change: 'edited', canUndo: true }]))
      .toBe('This puts back chat.css as it was.');
    expect(undoDescription([
      { file: 'a.css', change: 'edited', canUndo: true }, { file: 'b.html', change: 'edited', canUndo: true },
      { file: 'new.ts', change: 'created', canUndo: true }]))
      .toBe('This puts back a.css and b.html as they were and removes new.ts (Claude created it).');
  });

  it('ignores blank messages', () => {
    const chat = create();
    chat.draft.set('   ');
    chat.send();
    expect(fake.requests.length).toBe(0);
    expect(chat.messages()).toEqual([]);
  });
});


describe('parseEvents', () => {
  it('reads complete events and keeps the unfinished rest', () => {
    const { events, rest } = parseEvents('data: {"type":"delta","text":"Hi"}\n\ndata: {"type":"del');
    expect(events).toEqual([{ type: 'delta', text: 'Hi' }]);
    expect(rest).toBe('data: {"type":"del');
  });
});

describe('MarkdownPipe', () => {
  const pipe = new MarkdownPipe();

  it('turns Markdown into HTML', () => {
    expect(pipe.transform('**bold**')).toContain('<strong>bold</strong>');
  });

  it('opens links in a new tab', () => {
    expect(pipe.transform('[site](https://example.com)')).toContain('target="_blank"');
  });

  it('colors code blocks that name their language', () => {
    const html = pipe.transform('```ts\nconst x = "hi";\n```');
    expect(html).toContain('<span class="hljs-keyword">const</span>');
    expect(html).toContain('<span class="hljs-string">&quot;hi&quot;</span>');
  });

  it('shows code as text, never as HTML (with or without a language)', () => {
    expect(pipe.transform('```\n<b>not bold</b>\n```')).toContain('&lt;b&gt;not bold&lt;/b&gt;');
    expect(pipe.transform('```html\n<script>x</script>\n```')).not.toContain('<script>');
    expect(pipe.transform('```madeup\n<i>x</i>\n```')).toContain('&lt;i&gt;'); // unknown language: plain
  });
});

describe('CopyButtons', () => {
  it('adds a Copy button to each code block, and copies its code', async () => {
    @Component({
      imports: [CopyButtons],
      template: `<div [innerHTML]="html" copyButtons></div>`,
    })
    class Host { html = '<p>Here:</p><pre><code>npm test</code></pre>'; }

    const writes: string[] = [];
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: async (t: string) => { writes.push(t); } }, configurable: true });

    const fixture = TestBed.createComponent(Host);
    fixture.detectChanges();
    await fixture.whenStable();
    const button = fixture.nativeElement.querySelector('.code-block > button.copy-code') as HTMLButtonElement;
    expect(button.textContent).toBe('Copy');

    button.click();
    await vi.waitFor(() => expect(button.textContent).toBe('Copied ✓'));
    expect(writes).toEqual(['npm test']);
  });
});

describe('greetingFor', () => {
  it('A.L.I.C.E. greets you by the time of day', () => {
    const at = (hour: number) => greetingFor('alice', hour)[0];
    expect([4, 5, 11].map(at)).toEqual(['Good evening,', 'Good morning,', 'Good morning,']);
    expect([12, 17, 18, 23].map(at)).toEqual(['Good afternoon,', 'Good afternoon,', 'Good evening,', 'Good evening,']);
    expect(greetingFor('alice', 9)[1]).toBe('Matthew.');
  });

  it('D.E.W.E.Y. and Claude have their own line, whatever the time', () => {
    // (Not the exact words, so you can change them in chat.ts without breaking this test.)
    for (const agent of ['dewey', 'claude'] as const) {
      expect(greetingFor(agent, 9).join(' ')).not.toBe('');
      expect(greetingFor(agent, 21)).toEqual(greetingFor(agent, 9));
      expect(greetingFor(agent, 9)).not.toEqual(greetingFor('alice', 9));
    }
    expect(greetingFor('dewey', 9)).not.toEqual(greetingFor('claude', 9));
  });
});

describe('Who each agent is (start screen)', () => {
  it('shows their title and bullets on an empty chat, and not once you are chatting', async () => {
    localStorage.clear();
    await TestBed.configureTestingModule({
      imports: [Chat],
      providers: [provideRouter([]), { provide: ChatService, useValue: new FakeChatService() }],
    }).compileComponents();
    const fixture = TestBed.createComponent(Chat);
    const el = fixture.nativeElement as HTMLElement;

    for (const [agent, title] of [
      ['alice', 'A.L.I.C.E. - The Executive'], ['claude', 'Claude - The Architect'], ['dewey', 'D.E.W.E.Y. - The Custodian'],
    ] as const) {
      fixture.componentInstance.setAgent(agent);
      fixture.detectChanges();
      expect(el.querySelector('.tagline')?.textContent).toBe(ABOUT[agent].tagline);
      expect(el.querySelector('.about h2')?.textContent).toBe(title);
      expect(el.querySelector('.about p')?.textContent).toBe(ABOUT[agent].acronym); // Claude has none
      expect([...el.querySelectorAll('.about li')].map((li) => li.textContent)).toEqual(ABOUT[agent].lines);
    }

    fixture.componentInstance.draft.set('Hi');
    fixture.componentInstance.send();
    fixture.detectChanges();
    expect(el.querySelector('.about')).toBeNull();
    expect(el.querySelector('.tagline')).toBeNull();
  });
});
