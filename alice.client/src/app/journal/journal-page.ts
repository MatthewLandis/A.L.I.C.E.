import { Component, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { RouterLink } from '@angular/router';
import { JournalService } from './journal.service';
import { MarkdownPipe } from '../chat/markdown.pipe';
import { DisagreementOutcome, DisagreementSummary, JournalEntry, Reflection } from '../interfaces/interfaces';

// What each outcome means, in plain words, for the page.
export const OUTCOMES: Record<DisagreementOutcome, { label: string; meaning: string }> = {
  fact_corrected: { label: 'Fact corrected', meaning: 'She was missing information and got corrected.' },
  she_changed_mind: { label: 'She changed her mind', meaning: 'A real argument changed her mind.' },
  she_gave_in: { label: 'She gave in', meaning: 'She dropped her view just because she was pushed.' },
  they_changed_mind: { label: 'They changed their mind', meaning: 'She was right and convinced them.' },
  still_disagree: { label: 'Still disagree', meaning: 'They understood each other and still disagree.' },
  she_ignored: { label: 'She ignored it', meaning: 'She never really answered the objection.' },
};

// The Journal page: her weekly reflections (and any change she made to self.md), what ALICE wrote about
// each day after it ended, the disagreements she found, and how her disagreements ended over the last week.
@Component({
  selector: 'app-journal-page',
  imports: [DatePipe, RouterLink, MarkdownPipe],
  templateUrl: './journal-page.html',
  styleUrl: './journal-page.css',
})
export class JournalPage {
  private readonly api = inject(JournalService);

  readonly outcomes = OUTCOMES;
  readonly outcomeKeys = Object.keys(OUTCOMES) as DisagreementOutcome[];

  readonly entries = signal<JournalEntry[]>([]);
  readonly reflections = signal<Reflection[]>([]);
  readonly undoing = signal<number | null>(null); // the reflection whose change is being undone
  readonly week = signal<DisagreementSummary | null>(null);
  readonly loading = signal(true);
  readonly rewriting = signal<string | null>(null); // the day being rewritten right now
  readonly message = signal('');

  constructor() {
    this.load();
  }

  load() {
    this.api.getEntries().subscribe({
      next: (list) => {
        this.entries.set(list);
        this.loading.set(false);
      },
      error: () => {
        this.message.set('Could not load the journal.');
        this.loading.set(false);
      },
    });
    this.api.getDisagreements(7).subscribe({ next: (s) => this.week.set(s), error: (err) => console.log(err) });
    this.api.getReflections().subscribe({ next: (list) => this.reflections.set(list), error: (err) => console.log(err) });
  }

  // Undo the change she made to self.md in this reflection (only offered while it's still the current self.md).
  undo(r: Reflection) {
    if (r.previousVersionId === null) return;
    if (!confirm('Undo the change A.L.I.C.E. made to her personality this week? self.md goes back to how it was before.')) return;
    this.undoing.set(r.id);
    this.message.set('');
    this.api.rollbackSelf(r.previousVersionId).subscribe({
      next: () => {
        this.undoing.set(null);
        this.message.set('Undone. self.md is back to how it was before that week.');
        this.api.getReflections().subscribe({ next: (list) => this.reflections.set(list) });
      },
      error: (err: HttpErrorResponse) => {
        this.undoing.set(null);
        this.message.set(typeof err.error === 'string' ? err.error : 'Could not undo the change.');
      },
    });
  }

  // "2026-11-20" → a Date at local midnight. (new Date("2026-11-20") would be UTC midnight,
  // which shows as the day before in American time zones.)
  asDate(day: string): Date {
    const [y, m, d] = day.split('-').map(Number);
    return new Date(y, m - 1, d);
  }

  rewrite(entry: JournalEntry) {
    if (!confirm(`Have A.L.I.C.E. write ${entry.day} again from scratch? The current entry will be replaced.`)) return;
    this.rewriting.set(entry.day);
    this.message.set('');
    this.api.rewrite(entry.day).subscribe({
      next: (fresh) => {
        this.entries.update((list) => list.map((e) => (e.day === fresh.day ? fresh : e)));
        this.rewriting.set(null);
        this.message.set(`Rewrote ${entry.day}.`);
        this.api.getDisagreements(7).subscribe({ next: (s) => this.week.set(s) });
      },
      error: (err: HttpErrorResponse) => {
        this.rewriting.set(null);
        this.message.set(typeof err.error === 'string' ? err.error : 'Could not rewrite that day.');
      },
    });
  }
}
