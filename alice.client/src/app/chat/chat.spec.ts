import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Observable, Subject, of, throwError } from 'rxjs';
import { Chat, formatElapsed } from './chat';
import { ChatService, parseEvents } from './chat.service';
import { MarkdownPipe } from './markdown.pipe';
import { Approval, ChatRequest, StoredMessage, StreamEvent } from '../interfaces/interfaces';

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
  answers: { id: string; approve: boolean; allEditsToFile: boolean }[] = [];
  answerApproval(id: string, approve: boolean, allEditsToFile = false) {
    this.answers.push({ id, approve, allEditsToFile });
    return of(undefined);
  }
  getConversations() {
    this.conversationsLoaded++;
    return of([]);
  }
  getMessages() {
    return of(this.storedMessages);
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
    expect(chat.messages()[1].text).toContain('could not reach ALICE');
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
});
