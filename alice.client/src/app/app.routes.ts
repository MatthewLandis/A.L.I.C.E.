import { Routes } from '@angular/router';
import { Chat } from './chat/chat';
import { PageFrame } from './chat/page-frame';
import { MemoryPage } from './memory/memory-page';

export const routes: Routes = [
  { path: '', pathMatch: 'full', component: Chat }, // http://localhost:.../ → the chat
  // The other pages, inside a frame with the same sidebar (chat/page-frame.ts).
  {
    path: '',
    component: PageFrame,
    children: [
      { path: 'memory', component: MemoryPage }, // http://localhost:.../memory → the Memory page
      // http://localhost:.../journal → her daily journal. loadComponent = only downloaded when you open it,
      // which keeps the app's first download small.
      { path: 'journal', loadComponent: () => import('./journal/journal-page').then((m) => m.JournalPage) },
    ],
  },
];
