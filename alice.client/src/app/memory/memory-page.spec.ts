import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { MemoryPage } from './memory-page';

describe('MemoryPage', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [MemoryPage],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const fact = { id: 7, fact: 'Matthew likes rocks.', createdAt: '2026-11-16T00:00:00Z', sourceConversationId: 3, sourceConversationTitle: 'Rocks' };
  const usage = { replies: 2, inputTokens: 100, cachedTokens: 50, outputTokens: 10, costUsd: null, repliesWithoutCost: 2 };

  function create() {
    const page = TestBed.createComponent(MemoryPage).componentInstance;
    http.expectOne('/api/memories').flush([fact]);
    http.expectOne('/api/usage').flush(usage);
    return page;
  }

  it('loads facts and usage', () => {
    const page = create();
    expect(page.memories()[0].fact).toBe('Matthew likes rocks.');
    expect(page.usage()?.replies).toBe(2);
  });

  it('says nothing is saved only once her memories have loaded', () => {
    const fixture = TestBed.createComponent(MemoryPage);
    const empty = () => {
      fixture.detectChanges();
      return fixture.nativeElement.querySelector('.empty');
    };
    expect(empty()).toBeNull(); // still loading
    http.expectOne('/api/memories').flush([]);
    http.expectOne('/api/usage').flush(usage);
    expect(empty()).not.toBeNull();
  });

  it("says so when her memories can't load, instead of that there are none", () => {
    const fixture = TestBed.createComponent(MemoryPage);
    http.expectOne('/api/memories').flush(null, { status: 500, statusText: 'Server Error' });
    http.expectOne('/api/usage').flush(usage);
    fixture.detectChanges();
    expect(fixture.componentInstance.message()).not.toBe('');
    expect(fixture.nativeElement.querySelector('.empty')).toBeNull();
  });

  it('saves an edit and reloads', () => {
    const page = create();
    page.save(fact, '  Matthew likes rocks and minerals.  ');

    const req = http.expectOne('/api/memories/7');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toEqual({ fact: 'Matthew likes rocks and minerals.' });
    req.flush(null);
    http.expectOne('/api/memories').flush([]);
    http.expectOne('/api/usage').flush(usage);
    expect(page.message()).toContain('Saved');
  });

  it("shows the server's reason when an edit is refused", () => {
    const page = create();
    page.save(fact, 'x');
    http.expectOne('/api/memories/7').flush('Nothing updated: too long', { status: 400, statusText: 'Bad Request' });
    expect(page.message()).toBe('Nothing updated: too long');
  });

  it('deletes only after you confirm', () => {
    const page = create();
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false);
    page.remove(fact);
    http.expectNone('/api/memories/7');

    confirmSpy.mockReturnValue(true);
    page.remove(fact);
    expect(http.expectOne('/api/memories/7').request.method).toBe('DELETE');
    confirmSpy.mockRestore();
  });
});
