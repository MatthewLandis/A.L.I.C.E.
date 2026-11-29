import { Component, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { RouterLink } from '@angular/router';
import { MemoryService } from './memory.service';
import { MemoryInfo, UsageTotals } from '../interfaces/interfaces';

// The Memory page: everything ALICE remembers about you, where each fact came from,
// with buttons to correct or delete it, plus token/cost totals.
@Component({
  selector: 'app-memory-page',
  imports: [DatePipe, DecimalPipe, RouterLink],
  templateUrl: './memory-page.html',
  styleUrl: './memory-page.css',
})
export class MemoryPage {
  private readonly api = inject(MemoryService);

  readonly memories = signal<MemoryInfo[]>([]);
  readonly loaded = signal(false); // true once the server has sent her memories (even if there are none)
  readonly usage = signal<UsageTotals | null>(null);
  readonly message = signal(''); // feedback like "Saved." or why the server refused

  constructor() {
    this.load();
  }

  load() {
    this.api.getMemories().subscribe({
      next: (list) => {
        this.memories.set(list);
        this.loaded.set(true);
      },
      error: () => this.message.set("Could not load A.L.I.C.E.'s memories."),
    });
    this.api.getUsage().subscribe({ next: (u) => this.usage.set(u), error: (err) => console.log(err) });
  }

  save(memory: MemoryInfo, fact: string) {
    this.api.editMemory(memory.id, fact.trim()).subscribe({
      next: () => {
        this.message.set(`Saved memory [${memory.id}].`);
        this.load();
      },
      error: (err: HttpErrorResponse) => this.message.set(typeof err.error === 'string' ? err.error : 'Could not save.'),
    });
  }

  remove(memory: MemoryInfo) {
    // confirm() shows the browser's OK/Cancel box, because deleting can't be undone.
    if (!confirm(`Delete this memory?\n\n${memory.fact}`)) return;
    this.api.deleteMemory(memory.id).subscribe({
      next: () => {
        this.message.set(`Deleted memory [${memory.id}].`);
        this.load();
      },
      error: () => this.message.set('Could not delete.'),
    });
  }
}
