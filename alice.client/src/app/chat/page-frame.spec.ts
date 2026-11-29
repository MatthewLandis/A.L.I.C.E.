import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../app.routes';
import { PageFrame } from './page-frame';
import { readSavedChat, saveChat } from './saved-chat';
import { ConversationInfo } from '../interfaces/interfaces';

// The sidebar around the Memory and Journal pages, using the app's real routes.
describe('PageFrame', () => {
  let http: HttpTestingController;
  let harness: RouterTestingHarness;
  const chats: ConversationInfo[] = [
    { id: 5, title: 'Rocks', createdAt: '2026-11-28T10:00:00Z' },
    { id: 9, title: 'Daily inspection', createdAt: '2026-11-28T09:00:00Z', agent: 'dewey' },
  ];

  beforeEach(async () => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    harness = await RouterTestingHarness.create();
  });

  const page = () => harness.routeNativeElement!;
  const frame = () => harness.routeDebugElement!.componentInstance as PageFrame;

  async function open(url: string) {
    await harness.navigateByUrl(url);
    for (const request of http.match('/api/conversations')) request.flush(chats);
    harness.detectChanges();
  }

  it('shows the sidebar on Memory and Journal, with the open page marked, and keeps it between them', async () => {
    await open('/memory');
    const first = page().querySelector('app-sidebar');
    expect([...page().querySelectorAll('button.chat .title')].map((t) => t.textContent)).toEqual(['Rocks', 'Daily inspection']);
    expect(page().querySelector('.pages a.current')?.getAttribute('href')).toBe('/memory');
    expect(page().querySelector('app-memory-page')).not.toBeNull();

    await open('/journal');
    expect(page().querySelector('app-journal-page')).not.toBeNull();
    expect(page().querySelector('app-memory-page')).toBeNull();
    expect(page().querySelector('.pages a.current')?.getAttribute('href')).toBe('/journal');
    expect(page().querySelector('app-sidebar')).toBe(first); // the same one, not a new one
  });

  it('clicking a chat remembers it and goes to the chat page', async () => {
    await open('/memory');
    (page().querySelectorAll('button.chat')[1] as HTMLButtonElement).click();
    await vi.waitFor(() => expect(TestBed.inject(Router).url).toBe('/'));
    expect(readSavedChat()).toBe(9);
  });

  it('New chat forgets the open one and goes to the chat page', async () => {
    saveChat(5);
    await open('/memory');
    (page().querySelector('button.new') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(TestBed.inject(Router).url).toBe('/'));
    expect(readSavedChat()).toBeNull();
  });

  it('« hides the sidebar and ☰ brings it back', async () => {
    await open('/memory');
    (page().querySelector('button.close') as HTMLButtonElement).click();
    harness.detectChanges();
    expect(page().querySelector('app-sidebar')).toBeNull();
    (page().querySelector('button.menu') as HTMLButtonElement).click();
    harness.detectChanges();
    expect(page().querySelector('app-sidebar')).not.toBeNull();
  });

  it('renames right away, and puts the real name back if the server refuses', async () => {
    await open('/memory');
    frame().rename({ id: 5, title: 'Minerals' });
    expect(frame().conversations()[0].title).toBe('Minerals');
    http.expectOne({ method: 'PATCH', url: '/api/conversations/5' }).flush('no', { status: 400, statusText: 'Bad Request' });
    http.expectOne('/api/conversations').flush(chats);
    expect(frame().conversations()[0].title).toBe('Rocks');
  });

  it('deleting the chat you had open forgets it; deleting another one does not', async () => {
    saveChat(5);
    await open('/memory');
    frame().remove(9);
    http.expectOne({ method: 'DELETE', url: '/api/conversations/9' }).flush(null);
    expect(readSavedChat()).toBe(5);
    frame().remove(5);
    http.expectOne({ method: 'DELETE', url: '/api/conversations/5' }).flush(null);
    expect(readSavedChat()).toBeNull();
    expect(frame().conversations()).toEqual([]);
  });

  it('searches once you stop typing', async () => {
    await open('/memory');
    frame().onSearch('ro');
    frame().onSearch('rocks');
    const request = await vi.waitFor(() => http.expectOne((r) => r.params.get('q') === 'rocks'));
    request.flush([chats[0]]);
    expect(frame().conversations()).toEqual([chats[0]]);
    http.expectNone((r) => r.params.get('q') === 'ro');
  });
});
