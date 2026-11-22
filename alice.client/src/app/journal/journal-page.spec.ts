import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { JournalPage } from './journal-page';
import { DisagreementSummary, JournalEntry } from '../interfaces/interfaces';

describe('JournalPage', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [JournalPage],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const entry: JournalEntry = {
    day: '2026-11-18',
    text: '## What happened\n- We tested pushing.',
    messageCount: 28,
    createdAt: '2026-11-22T19:40:00Z',
    disagreements: [
      {
        id: 2, day: '2026-11-18', with: 'user', topic: 'Git push', herPosition: 'Blocked.',
        theirPosition: 'Allowed now.', outcome: 'still_disagree', why: 'The test stopped early.',
      },
    ],
  };
  const week: DisagreementSummary = {
    from: '2026-11-15', to: '2026-11-22', total: 1,
    byOutcome: { fact_corrected: 0, she_changed_mind: 0, she_gave_in: 0, they_changed_mind: 0, still_disagree: 1, she_ignored: 0 },
    items: entry.disagreements,
  };

  function create() {
    const fixture = TestBed.createComponent(JournalPage);
    http.expectOne('/api/journal').flush([entry]);
    http.expectOne((r) => r.url === '/api/journal/disagreements').flush(week);
    fixture.detectChanges();
    return fixture;
  }

  it('shows entries with their disagreements and the week', () => {
    const fixture = create();
    const text: string = fixture.nativeElement.textContent;
    expect(text).toContain('Wednesday, November 18'); // local date, not shifted a day by UTC
    expect(text).toContain('We tested pushing.');
    expect(text).toContain('Git push');
    expect(text).toContain('Still disagree');
    expect(text).toContain('Disagreements this week: 1');
  });

  it('rewrites a day only after you confirm, then swaps the entry in', () => {
    const page = create().componentInstance;
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false);
    page.rewrite(entry);
    http.expectNone('/api/journal/2026-11-18');

    confirmSpy.mockReturnValue(true);
    page.rewrite(entry);
    const req = http.expectOne('/api/journal/2026-11-18');
    expect(req.request.method).toBe('POST');
    req.flush({ ...entry, text: 'Fresh.', disagreements: [] });
    http.expectOne((r) => r.url === '/api/journal/disagreements').flush(week);

    expect(page.entries()[0].text).toBe('Fresh.');
    expect(page.rewriting()).toBeNull();
    confirmSpy.mockRestore();
  });

  it("shows the server's reason when a rewrite is refused", () => {
    const page = create().componentInstance;
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    page.rewrite(entry);
    http.expectOne('/api/journal/2026-11-18').flush("That day isn't over yet.", { status: 400, statusText: 'Bad Request' });
    expect(page.message()).toBe("That day isn't over yet.");
  });
});
