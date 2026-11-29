import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Sidebar, dateGroup } from './sidebar';
import { ConversationInfo } from '../interfaces/interfaces';

describe('Sidebar', () => {
  const today = new Date().toISOString();
  const chats: ConversationInfo[] = [
    { id: 1, title: 'Rocks', createdAt: today, updatedAt: today },
    { id: 2, title: 'Pasta', createdAt: '2020-01-01T00:00:00Z', updatedAt: '2020-01-01T00:00:00Z' },
  ];

  beforeEach(() => TestBed.configureTestingModule({ providers: [provideRouter([])] })); // for its page links

  function create(list = chats) {
    const fixture = TestBed.createComponent(Sidebar);
    fixture.componentRef.setInput('chats', list);
    fixture.componentRef.setInput('currentId', 1);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    return { fixture, sidebar: fixture.componentInstance, el };
  }

  it('groups chats by when they were last used, and marks the open one', () => {
    const { el } = create();
    expect([...el.querySelectorAll('h3')].map((h) => h.textContent)).toEqual(['Today', 'Older']);
    expect(el.querySelector('li.current .title')?.textContent).toBe('Rocks');
  });

  it("marks each chat with its agent's icon", () => {
    const { el } = create([
      { ...chats[0], id: 1 }, // no agent: A.L.I.C.E.'s
      { ...chats[0], id: 2, title: 'Tidy up', agent: 'dewey' },
      { ...chats[0], id: 3, title: 'Fix a bug', agent: 'claude' },
      { ...chats[0], id: 4, title: 'Hello', agent: 'alice' },
    ]);
    const icons = [...el.querySelectorAll('button.chat')].map((b) => b.querySelector('.agent')?.getAttribute('aria-label') ?? null);
    expect(icons).toEqual(['A.L.I.C.E.', 'D.E.W.E.Y.', 'Claude', 'A.L.I.C.E.']);
    const images = [...el.querySelectorAll('.agent img')].map((img) => img.getAttribute('src'));
    expect(images).toEqual(['alice', 'dewey', 'claude', 'alice'].map((name) => `/images/icons/${name}.png`));
    expect(el.querySelectorAll('.title')[1].textContent).toBe('Tidy up'); // just the name
  });

  it('links to Memory and Journal, and « hides the list', () => {
    const { sidebar, el } = create();
    expect([...el.querySelectorAll('.pages a')].map((a) => a.getAttribute('href'))).toEqual(['/memory', '/journal']);
    let hidden = 0;
    sidebar.closeList.subscribe(() => hidden++);
    (el.querySelector('button.close') as HTMLButtonElement).click();
    expect(hidden).toBe(1);
  });

  it('reports clicks on a chat and on New chat', () => {
    const { sidebar, el } = create();
    const opened: number[] = [];
    let newChats = 0;
    sidebar.open.subscribe((id) => opened.push(id));
    sidebar.newChat.subscribe(() => newChats++);

    (el.querySelectorAll('button.chat')[1] as HTMLButtonElement).click();
    (el.querySelector('button.new') as HTMLButtonElement).click();
    expect(opened).toEqual([2]);
    expect(newChats).toBe(1);
  });

  it('rename: Enter saves the new name, Esc and unchanged names save nothing', () => {
    const { sidebar } = create();
    const renamed: { id: number; title: string }[] = [];
    sidebar.rename.subscribe((r) => renamed.push(r));

    sidebar.startRename(chats[0]);
    sidebar.renameDraft.set('  My rocks  ');
    sidebar.onRenameKeydown(new KeyboardEvent('keydown', { key: 'Enter' }), chats[0]);
    sidebar.saveRename(chats[0]);  // the box closing afterwards doesn't save twice
    expect(renamed).toEqual([{ id: 1, title: 'My rocks' }]);

    sidebar.startRename(chats[1]);
    sidebar.renameDraft.set('Changed');
    sidebar.onRenameKeydown(new KeyboardEvent('keydown', { key: 'Escape' }), chats[1]);
    sidebar.startRename(chats[1]);
    sidebar.saveRename(chats[1]);  // same name as before
    expect(renamed.length).toBe(1);
  });

  it('delete asks first, then reports', () => {
    const { fixture, sidebar, el } = create();
    const removed: number[] = [];
    sidebar.remove.subscribe((id) => removed.push(id));

    sidebar.askDelete(chats[1]);
    fixture.detectChanges();
    expect(el.querySelector('.confirm')?.textContent).toContain("Delete “Pasta”? This can't be undone.");
    expect(removed).toEqual([]);

    (el.querySelector('.confirm .danger') as HTMLButtonElement).click();
    expect(removed).toEqual([2]);
  });

  it('while ALICE replies, chats and New chat are disabled', () => {
    const { fixture, el } = create();
    fixture.componentRef.setInput('busy', true);
    fixture.detectChanges();
    expect((el.querySelector('button.new') as HTMLButtonElement).disabled).toBe(true);
    expect((el.querySelector('button.chat') as HTMLButtonElement).disabled).toBe(true);
  });

  it('search shows results with the matching text, or says none were found', () => {
    const { fixture, sidebar, el } = create([{ ...chats[0], snippet: '…my favorite granite…' }]);
    const searched: string[] = [];
    sidebar.searchFor.subscribe((q) => searched.push(q));

    sidebar.onSearch(' granite ');
    fixture.detectChanges();
    expect(searched).toEqual(['granite']);
    expect(el.querySelector('h3')?.textContent).toBe('Results');
    expect(el.querySelector('.snippet')?.textContent).toBe('…my favorite granite…');

    fixture.componentRef.setInput('chats', []);
    fixture.detectChanges();
    expect(el.querySelector('.empty')?.textContent).toBe('No chats found.');
  });
});

describe('dateGroup', () => {
  const now = new Date(2026, 10, 19, 15, 0); // Nov 19, 3 pm
  it('sorts by calendar day', () => {
    expect(dateGroup(new Date(2026, 10, 19, 0, 5), now)).toBe('Today');
    expect(dateGroup(new Date(2026, 10, 18, 23, 59), now)).toBe('Yesterday');
    expect(dateGroup(new Date(2026, 10, 14), now)).toBe('Previous 7 days');
    expect(dateGroup(new Date(2026, 9, 1), now)).toBe('Older');
  });
});
