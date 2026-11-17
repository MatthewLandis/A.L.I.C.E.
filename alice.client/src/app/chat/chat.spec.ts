import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Chat } from './chat';

describe('Chat', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [Chat],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('sends a message and shows the reply', () => {
    const fixture = TestBed.createComponent(Chat);
    const chat = fixture.componentInstance;

    chat.draft.set('Hello');
    chat.send();

    const req = http.expectOne('/api/chat');
    expect(req.request.body).toEqual({ conversationId: null, message: 'Hello' });
    expect(chat.sending()).toBe(true);

    req.flush({ conversationId: 7, reply: 'Hi there' });

    expect(chat.sending()).toBe(false);
    expect(chat.conversationId()).toBe(7);
    expect(chat.messages().map(({ role, text }) => ({ role, text }))).toEqual([
      { role: 'user', text: 'Hello' },
      { role: 'alice', text: 'Hi there' },
    ]);
  });

  it('sends the conversation id with the next message', () => {
    const chat = TestBed.createComponent(Chat).componentInstance;

    chat.draft.set('Hello');
    chat.send();
    http.expectOne('/api/chat').flush({ conversationId: 7, reply: 'Hi' });

    chat.draft.set('What did I just say?');
    chat.send();
    const req = http.expectOne('/api/chat');
    expect(req.request.body).toEqual({ conversationId: 7, message: 'What did I just say?' });
    req.flush({ conversationId: 7, reply: 'You said hello.' });
  });

  it('logs the error and unlocks sending when the request fails', () => {
    const log = vi.spyOn(console, 'log').mockImplementation(() => {});
    const fixture = TestBed.createComponent(Chat);
    const chat = fixture.componentInstance;

    chat.draft.set('Hello');
    chat.send();
    http.expectOne('/api/chat').flush('boom', { status: 500, statusText: 'Server Error' });

    expect(log).toHaveBeenCalled();
    expect(chat.sending()).toBe(false);
    log.mockRestore();
  });

  it('shows an image when ALICE creates one', () => {
    const chat = TestBed.createComponent(Chat).componentInstance;

    chat.draft.set('Draw a rock');
    chat.send();
    http.expectOne('/api/chat').flush({ conversationId: 7, reply: 'Here is a rock.', imageUrl: '/api/images/abc.png' });

    expect(chat.messages()[1].imageUrl).toBe('/api/images/abc.png');
  });

  it('ignores blank messages', () => {
    const chat = TestBed.createComponent(Chat).componentInstance;
    chat.draft.set('   ');
    chat.send();
    http.expectNone('/api/chat');
    expect(chat.messages()).toEqual([]);
  });
});
