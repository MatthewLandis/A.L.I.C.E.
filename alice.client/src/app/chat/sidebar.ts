import { Component, ElementRef, computed, inject, input, output, signal } from '@angular/core';
import { RouterLink, RouterLinkActive } from '@angular/router'; // the Memory and Journal links, and which one is open
import { AgentIcon } from './agent-icon';
import { Icon } from './icon';
import { ConversationInfo } from '../interfaces/interfaces';

// The list of past chats on the left: her name, New chat, search, each chat with Rename and Delete,
// and the Memory and Journal links at the bottom.
// It only shows things and reports what you did (the outputs below); the page it's on talks to the server:
// the chat page (chat.ts), or the frame around Memory and Journal (page-frame.ts).
//   <app-sidebar [chats]="conversations()" [currentId]="conversationId()" (open)="openChat($event)" … />
@Component({
  selector: 'app-sidebar',
  imports: [RouterLink, RouterLinkActive, AgentIcon, Icon],
  templateUrl: './sidebar.html',
  styleUrl: './sidebar.css',
})
export class Sidebar {
  readonly chats = input<ConversationInfo[]>([]);
  readonly currentId = input<number | null>(null);
  readonly busy = input(false); // ALICE is replying: switching chats waits until she's done

  readonly open = output<number>();                               // you clicked a chat
  readonly newChat = output<void>();
  // (Not called "search" or "close": those are also names of built-in browser events, which would arrive here too.)
  readonly searchFor = output<string>();                          // you typed in the search box
  readonly rename = output<{ id: number; title: string }>();
  readonly remove = output<number>();                             // you confirmed Delete
  readonly closeList = output<void>();                            // « (hide the list)

  private readonly host = inject(ElementRef<HTMLElement>).nativeElement as HTMLElement;

  // What screen readers say for each chat's icon. (A chat with no agent is A.L.I.C.E.'s.)
  readonly names = { alice: 'A.L.I.C.E.', dewey: 'D.E.W.E.Y.', claude: 'Claude' };

  readonly query = signal('');
  readonly renaming = signal<number | null>(null);   // which chat shows the rename box
  readonly renameDraft = signal('');
  readonly confirmingDelete = signal<number | null>(null);

  // Chats grouped by when they were last used: Today, Yesterday, Previous 7 days, Older.
  // (While searching: one list of results.)
  readonly groups = computed(() => {
    if (this.query().trim())
      return this.chats().length ? [{ label: 'Results', chats: this.chats() }] : []; // none: "No chats found."
    const groups = new Map<string, ConversationInfo[]>();
    for (const chat of this.chats()) {
      const label = dateGroup(new Date(chat.updatedAt ?? chat.createdAt));
      groups.set(label, [...(groups.get(label) ?? []), chat]);
    }
    return [...groups].map(([label, chats]) => ({ label, chats }));
  });

  onSearch(text: string) {
    this.query.set(text);
    this.searchFor.emit(text.trim());
  }

  clearSearch() {
    this.onSearch('');
  }

  // ---- Rename: ✎ → a box with the name → Enter saves, Esc cancels ----
  startRename(chat: ConversationInfo) {
    this.confirmingDelete.set(null);
    this.renaming.set(chat.id);
    this.renameDraft.set(chat.title);
    // Put the cursor in the box (after Angular has drawn it), with the old name selected.
    setTimeout(() => {
      const box = this.host.querySelector<HTMLInputElement>('input.rename');
      box?.focus();
      box?.select();
    });
  }

  saveRename(chat: ConversationInfo) {
    if (this.renaming() !== chat.id) return; // already saved or cancelled (Enter, then the box closing)
    const title = this.renameDraft().trim();
    if (title && title !== chat.title) this.rename.emit({ id: chat.id, title });
    this.renaming.set(null);
  }

  onRenameKeydown(event: KeyboardEvent, chat: ConversationInfo) {
    if (event.key === 'Enter') { event.preventDefault(); this.saveRename(chat); }
    else if (event.key === 'Escape') this.renaming.set(null);
  }

  // ---- Delete: 🗑 → "Delete this chat?" → Delete ----
  askDelete(chat: ConversationInfo) {
    this.renaming.set(null);
    this.confirmingDelete.set(chat.id);
  }

  confirmDelete(chat: ConversationInfo) {
    this.confirmingDelete.set(null);
    this.remove.emit(chat.id);
  }
}

// Wide enough to show the chat list next to the page (tablets and computers). Must match the 767px in sidebar.css.
export function isWideScreen(): boolean {
  return (globalThis.innerWidth ?? 1024) >= 768;
}

// "Today", "Yesterday", "Previous 7 days" or "Older", by calendar day on this computer.
export function dateGroup(when: Date, now = new Date()): string {
  const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
  const days = Math.round((startOfDay(now) - startOfDay(when)) / 86_400_000);
  if (days <= 0) return 'Today';
  if (days === 1) return 'Yesterday';
  if (days < 7) return 'Previous 7 days';
  return 'Older';
}
