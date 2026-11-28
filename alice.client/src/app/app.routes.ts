import { Routes } from '@angular/router';
import { Chat } from './chat/chat';
import { MemoryPage } from './memory/memory-page';

export const routes: Routes = [
  { path: '', component: Chat },              // http://localhost:.../        → the chat
  { path: 'memory', component: MemoryPage },  // http://localhost:.../memory  → the Memory page
  // http://localhost:.../journal → her daily journal. loadComponent = only downloaded when you open it,
  // which keeps the app's first download small.
  { path: 'journal', loadComponent: () => import('./journal/journal-page').then((m) => m.JournalPage) },
];
