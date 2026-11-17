import { Routes } from '@angular/router';
import { Chat } from './chat/chat';
import { MemoryPage } from './memory/memory-page';

export const routes: Routes = [
  { path: '', component: Chat },              // http://localhost:.../        → the chat
  { path: 'memory', component: MemoryPage },  // http://localhost:.../memory  → the Memory page
];
