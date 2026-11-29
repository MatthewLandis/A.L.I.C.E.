import { Component, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router, RouterOutlet } from '@angular/router';
import { Subject, debounceTime, filter, switchMap } from 'rxjs';
import { ChatService } from './chat.service';
import { Sidebar, isWideScreen } from './sidebar';
import { readSavedChat, saveChat } from './saved-chat';
import { ConversationInfo } from '../interfaces/interfaces';

// The frame around the Memory and Journal pages: the same sidebar as the chat page on the left, and the page
// itself on the right (Angular puts it at <router-outlet>, see app.routes.ts). It stays when you go from one
// page to the other, so the sidebar doesn't blink.
// Clicking a chat (or New chat) remembers your choice and goes to the chat page, which opens it.
@Component({
  selector: 'app-page-frame',
  imports: [RouterOutlet, Sidebar],
  template: `
    @if (sidebarOpen()) {
    <app-sidebar [chats]="conversations()" (open)="goToChat($event)" (newChat)="goToChat(null)"
                 (searchFor)="onSearch($event)" (rename)="rename($event)" (remove)="remove($event)"
                 (closeList)="sidebarOpen.set(false)" />
    }
    <main>
      @if (!sidebarOpen()) {
      <button type="button" class="menu" (click)="sidebarOpen.set(true)" aria-label="Show the chat list" title="Chats">☰</button>
      }
      <router-outlet />
    </main>
  `,
  styles: `
    :host { display: flex; height: 100dvh; }
    /* The page scrolls; the sidebar stays. */
    main { position: relative; flex: 1; min-width: 0; overflow-y: auto; scrollbar-color: var(--border) transparent; }
    /* In the same corner as on the chat page. */
    .menu {
      position: absolute; top: 24px; left: 16px; width: 36px; height: 36px;
      border: 0; border-radius: 8px; background: none; font-size: 1.1rem; cursor: pointer;
    }
    .menu:hover { background: var(--surface-strong); }
  `,
})
export class PageFrame {
  private readonly chat = inject(ChatService);
  private readonly router = inject(Router);

  readonly conversations = signal<ConversationInfo[]>([]);
  readonly sidebarOpen = signal(isWideScreen()); // on phones it opens over the page with ☰
  private searchText = '';
  private readonly searches = new Subject<string>();

  constructor() {
    this.load();
    // Search: 250 ms after the last key; switchMap drops an older search's answer if you've typed more since.
    this.searches
      .pipe(debounceTime(250), switchMap((query) => this.chat.getConversations(query)), takeUntilDestroyed())
      .subscribe({ next: (list) => this.conversations.set(list), error: (err) => console.log(err) });
    // Phones: after tapping Memory or Journal, the list closes so you can see the page.
    this.router.events
      .pipe(filter((event) => event instanceof NavigationEnd), takeUntilDestroyed())
      .subscribe(() => {
        if (!isWideScreen()) this.sidebarOpen.set(false);
      });
  }

  // id: the chat to open; null = a new one.
  goToChat(id: number | null) {
    saveChat(id);
    void this.router.navigateByUrl('/');
  }

  onSearch(query: string) {
    this.searchText = query;
    this.searches.next(query);
  }

  rename({ id, title }: { id: number; title: string }) {
    this.conversations.update((list) => list.map((c) => (c.id === id ? { ...c, title } : c))); // show it right away
    this.chat.renameConversation(id, title).subscribe({
      error: (err) => {
        console.log(err);
        this.load(); // put the real names back
      },
    });
  }

  remove(id: number) {
    this.chat.deleteConversation(id).subscribe({
      next: () => {
        this.conversations.update((list) => list.filter((c) => c.id !== id));
        if (readSavedChat() === id) saveChat(null); // it was the open chat: the chat page starts a new one
      },
      error: (err) => console.log(err),
    });
  }

  private load() {
    this.chat.getConversations(this.searchText).subscribe({
      next: (list) => this.conversations.set(list),
      error: (err) => console.log(err),
    });
  }
}
