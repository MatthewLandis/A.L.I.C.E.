import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { JournalPage } from './journal-page';
import { DisagreementSummary, JournalEntry, Reflection } from '../interfaces/interfaces';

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

  const reflection: Reflection = {
    id: 1, weekStart: '2026-11-16', weekEnd: '2026-11-22', text: '## What I noticed\n- I folded twice.',
    changed: true, reason: 'I gave in twice this week.', entryCount: 5, createdAt: '2026-11-23T08:00:00Z',
    previousVersionId: 3, before: 'You are ALICE.', after: "You are ALICE. You don't fold.", isCurrent: true,
  };

  function create(reflections: Reflection[] = [reflection]) {
    const fixture = TestBed.createComponent(JournalPage);
    http.expectOne('/api/journal').flush([entry]);
    http.expectOne((r) => r.url === '/api/journal/disagreements').flush(week);
    http.expectOne('/api/reflections').flush(reflections);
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

  it('shows a weekly reflection and the change she made to self.md', () => {
    const text: string = create().nativeElement.textContent;
    expect(text).toContain('Week of November 16 – November 22');
    expect(text).toContain('I folded twice.');
    expect(text).toContain('I gave in twice this week.');
    expect(text).toContain("You don't fold.");
    expect(text).toContain('Undo this change');
  });

  it('says so when she kept her personality, and offers no undo', () => {
    const text: string = create([{ ...reflection, changed: false, reason: '', previousVersionId: null, before: null, after: null, isCurrent: false }])
      .nativeElement.textContent;
    expect(text).toContain("She didn't change her personality this week.");
    expect(text).not.toContain('Undo this change');
  });

  it('undoes her change only after you confirm, by rolling self.md back to the version before', () => {
    const page = create().componentInstance;
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false);
    page.undo(reflection);
    http.expectNone('/api/self/rollback/3');

    confirmSpy.mockReturnValue(true);
    page.undo(reflection);
    const req = http.expectOne('/api/self/rollback/3');
    expect(req.request.method).toBe('POST');
    req.flush(null, { status: 204, statusText: 'No Content' });
    http.expectOne('/api/reflections').flush([{ ...reflection, isCurrent: false }]);

    expect(page.reflections()[0].isCurrent).toBe(false);
    expect(page.message()).toContain('Undone');
    confirmSpy.mockRestore();
  });
});
