import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { Palette } from '@jagveerllc/platform/palette';
import type { Workspace } from '@jagveerllc/platform/shell';
import { testProject } from '@/features/projects/testing';
import type { SearchHit, SearchResults } from '@/api/documents';
import { SearchPageComponent } from './search.page';

const SEARCH_URL = '/api/workspaces/acme/search';
const PROJECTS_URL = '/api/workspaces/acme/projects';

const hit = (overrides: Partial<SearchHit> = {}): SearchHit => ({
  documentId: 'd1',
  projectId: 'p1',
  title: 'Pricing brief',
  snippetHtml: 'The <mark>pricing</mark>',
  updatedAt: '2026-10-31T00:00:00Z',
  ...overrides,
});
const found = (...hits: SearchHit[]): SearchResults => ({ hits, corrected: null });

async function render(
  url: string,
  { role = 'Owner' as Workspace['role'], answers = true, features = ['ai'] } = {}
) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter(
        [{ path: 'search', component: SearchPageComponent }],
        withComponentInputBinding()
      ),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings({ answers }),
      provideTestWorkspaces([testWorkspace({ role, entitlements: { features } })]),
    ],
  });
  const harness = await RouterTestingHarness.create();
  await harness.navigateByUrl(url);
  const http = TestBed.inject(HttpTestingController);
  http.expectOne(PROJECTS_URL).flush([testProject({ id: 'p1', name: 'Payments' })]);
  http.expectOne('/api/workspaces/acme').flush({
    members: [
      { userId: 'u2', name: 'Bob' },
      { userId: 'u1', name: 'Alice' },
    ],
  });
  const settle = async () => {
    harness.detectChanges();
    await harness.fixture.whenStable();
    harness.detectChanges();
  };
  await settle();
  /** Answers the search, and the one for related documents that follows it. */
  const answer = async (results: SearchResults, ...related: SearchHit[]) => {
    http.expectOne((r) => r.url === SEARCH_URL).flush(results);
    await settle();
    http.expectOne((r) => r.url === SEARCH_URL && r.params.has('related')).flush(found(...related));
    await settle();
  };
  return { harness, http, settle, answer, element: harness.routeNativeElement as HTMLElement };
}

describe('SearchPageComponent', () => {
  it('says when the search fails, and runs it again on Try again', async () => {
    const view = await render('/search?q=pricing');
    view.http
      .expectOne((r) => r.url === SEARCH_URL)
      .flush({}, { status: 503, statusText: 'Unavailable' });
    await view.settle();

    expect(view.element.querySelector('[data-testid="search-error"]')).not.toBeNull();
    expect(view.element.querySelector('[data-testid="search-empty"]')).toBeNull();
    view.element.querySelector<HTMLButtonElement>('[data-testid="search-error"] button')!.click();
    await view.answer(found());
    expect(view.element.querySelector('[data-testid="search-error"]')).toBeNull();
    expect(view.element.querySelector('[data-testid="search-empty"]')).not.toBeNull();
  });

  it('refreshes an unchanged query and removes stale hits when switching workspaces', async () => {
    const view = await render('/search?q=pricing');
    await view.answer(found(hit()));
    const workspaces = TestBed.inject(WorkspaceService);
    workspaces.setWorkspaces([testWorkspace(), testWorkspace({ id: 'b', slug: 'other' })]);
    workspaces.select('other');
    await view.settle();
    expect(view.element.querySelector('[data-testid="search-hit"]')).toBeNull();
    view.http.expectOne('/api/workspaces/other/projects').flush([]);
    view.http.expectOne('/api/workspaces/other').flush({ members: [] });
    const request = view.http.expectOne((r) => r.url === '/api/workspaces/other/search');
    expect(request.request.params.get('q')).toBe('pricing');
    request.flush(found());
    view.http.expectOne((r) => r.params.has('related'));
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('invites a search when there is no query', async () => {
    const view = await render('/search');

    view.http.expectNone((r) => r.url === SEARCH_URL);
    expect(view.element.querySelector('[data-testid="search-idle"]')).not.toBeNull();
  });

  it('searches the query and project in the URL', async () => {
    const view = await render('/search?q=pricing&project=p1');

    const request = view.http.expectOne((r) => r.url === SEARCH_URL);
    expect(request.request.params.get('q')).toBe('pricing');
    expect(request.request.params.get('projectId')).toBe('p1');
    request.flush(found(hit()));
    await view.settle();
    const related = view.http.expectOne((r) => r.url === SEARCH_URL).request.params;
    expect(related.get('related')).toBe('true');
    expect(related.get('projectId')).toBe('p1');

    const hits = view.element.querySelectorAll('[data-testid="search-hit"]');
    expect(hits.length).toBe(1);
    expect(hits[0].querySelector('a')!.getAttribute('href')).toBe('/w/acme/d/d1');
    expect(hits[0].textContent).toContain('Payments');
    expect(
      view.element.querySelector<HTMLInputElement>('[data-testid="search-input"]')!.value
    ).toBe('pricing');
    expect(
      view.element.querySelector<HTMLSelectElement>('[data-testid="search-project"]')!.value
    ).toBe('p1');
  });

  it('narrows the search to a person, a time and waiting changes, and drops all of it at once', async () => {
    const view = await render('/search?q=pricing&by=u1&since=week&waiting=1');
    const { params } = view.http.expectOne((r) => r.url === SEARCH_URL).request;
    expect(params.get('editedBy')).toBe('u1');
    expect(params.get('waiting')).toBe('true');
    const days = (Date.now() - Date.parse(params.get('editedAfter')!)) / 86_400_000;
    expect(days).toBeGreaterThanOrEqual(6.9);
    expect(days).toBeLessThan(8.1);
    const person = view.element.querySelector<HTMLSelectElement>('[data-testid="search-person"]')!;
    expect([...person.options].map((o) => o.text)).toEqual(['Edited by anyone', 'Alice', 'Bob']);
    expect(person.value).toBe('u1');

    person.value = '';
    person.dispatchEvent(new Event('change'));
    await view.settle();
    const anyone = view.http.expectOne((r) => r.url === SEARCH_URL && !r.params.has('editedBy'));
    anyone.flush(found());
    await view.settle();
    view.http.expectOne((r) => r.params.has('related')).flush(found());
    await view.settle();
    view.element.querySelector<HTMLButtonElement>('[data-testid="search-widen"]')!.click();
    await view.settle();

    expect(TestBed.inject(Router).url).toBe('/search?q=pricing');
    const all = view.http.expectOne((r) => r.url === SEARCH_URL);
    expect(all.request.params.keys()).toEqual(['q']);
  });

  it("doesn't offer waiting changes to someone who can't decide on them", async () => {
    const view = await render('/search?q=pricing&waiting=1', { role: 'Viewer' });

    expect(view.element.querySelector('[data-testid="search-waiting"]')).toBeNull();
    const request = view.http.expectOne((r) => r.url === SEARCH_URL).request;
    expect(request.params.has('waiting')).toBe(false);
  });

  it('says which words it searched for instead of a misspelled one', async () => {
    const view = await render('/search?q=pricng');
    await view.answer({ hits: [hit()], corrected: 'pricing' });

    const line = view.element.querySelector('[data-testid="search-corrected"]')!;
    expect(line.textContent!.replace(/\s+/g, ' ').trim()).toBe(
      'Nothing matches “pricng”. These match “pricing”.'
    );
  });

  it('shows the documents that say it in other words under the ones with the words', async () => {
    const view = await render('/search?q=pricing');
    const others = ['d2', 'd3', 'd4', 'd5', 'd6', 'd7'].map((documentId) => hit({ documentId }));
    await view.answer(found(hit()), hit(), ...others);

    const shown = [...view.element.querySelectorAll('[data-testid="search-related"] a')];
    expect(shown.map((a) => a.getAttribute('href'))).toEqual(
      ['d2', 'd3', 'd4', 'd5', 'd6'].map((id) => `/w/acme/d/${id}`)
    );
    expect(view.element.querySelector('[data-testid="search-count"]')!.textContent).toContain(
      '1 document'
    );
  });

  it('says that nothing has the words only once related documents have been looked for', async () => {
    const view = await render('/search?q=get%20out%20early');
    view.http.expectOne((r) => r.url === SEARCH_URL).flush(found());
    await view.settle();
    expect(view.element.querySelector('[data-testid="search-empty"]')).toBeNull();
    expect(view.element.querySelector('[role="status"]')).not.toBeNull();
    view.http
      .expectOne((r) => r.url === SEARCH_URL)
      .flush(found(hit({ title: 'Ending the contract' })));
    await view.settle();

    expect(view.element.querySelector('[data-testid="search-empty"]')).toBeNull();
    expect(view.element.textContent).toContain('Nothing matches “get out early”');
    expect(view.element.querySelector('[data-testid="search-related"]')!.textContent).toContain(
      'Ending the contract'
    );
  });

  it('keeps what it found when related documents fail to load', async () => {
    const view = await render('/search?q=pricing');
    view.http.expectOne((r) => r.url === SEARCH_URL).flush(found(hit()));
    await view.settle();
    view.http
      .expectOne((r) => r.url === SEARCH_URL)
      .flush({}, { status: 503, statusText: 'Unavailable' });
    await view.settle();

    expect(view.element.querySelectorAll('[data-testid="search-hit"]').length).toBe(1);
    expect(view.element.querySelector('[data-testid="search-error"]')).toBeNull();
  });

  it("doesn't look for related documents on a plan without AI", async () => {
    const view = await render('/search?q=pricing', { features: [] });
    view.http.expectOne((r) => r.url === SEARCH_URL).flush(found());
    await view.settle();

    view.http.expectNone((r) => r.url === SEARCH_URL);
    expect(view.element.querySelector('[data-testid="search-empty"]')).not.toBeNull();
  });

  it('puts what is typed into the URL after a pause', async () => {
    vi.useFakeTimers();
    try {
      const view = await render('/search');
      const navigate = vi.spyOn(TestBed.inject(Router), 'navigate');
      const input = view.element.querySelector<HTMLInputElement>('[data-testid="search-input"]')!;

      input.value = 'road';
      input.dispatchEvent(new Event('input'));
      input.value = 'roadmap ';
      input.dispatchEvent(new Event('input'));
      expect(navigate).not.toHaveBeenCalled();
      vi.advanceTimersByTime(300);

      expect(navigate).toHaveBeenCalledTimes(1);
      expect(navigate.mock.calls[0][1]).toMatchObject({
        queryParams: { q: 'roadmap' },
        replaceUrl: true,
      });
    } finally {
      vi.useRealTimers();
    }
  });

  it('offers to ask the workspace the query, in the project searched', async () => {
    const view = await render('/search?q=refund%20window&project=p1');
    await view.answer(found());

    const link = view.element.querySelector<HTMLAnchorElement>('[data-testid="search-ask-link"]')!;
    expect(link.textContent).toContain('Ask “refund window”');
    expect(link.getAttribute('href')).toBe('/w/acme/ask?q=refund%20window&ask=1&project=p1');
  });

  it.each([
    ['Viewers', { role: 'Viewer' as const }],
    ['a server with answers off', { answers: false }],
  ])("doesn't offer to ask for %s", async (_who, options) => {
    const view = await render('/search?q=refunds', options);
    await view.answer(found());

    expect(view.element.querySelector('[data-testid="search-ask"]')).toBeNull();
  });

  it('points to Mod+K and the keyboard shortcuts while idle', async () => {
    const view = await render('/search');

    expect(view.element.querySelector('[data-testid="search-idle"]')!.textContent).toContain(
      'Ctrl+K'
    );
    view.element.querySelector<HTMLButtonElement>('[data-testid="search-shortcuts"]')!.click();
    expect(TestBed.inject(Palette).view()).toBe('shortcuts');
    TestBed.inject(Palette).close();
  });

  it('says when nothing matches', async () => {
    const view = await render('/search?q=zzz');

    await view.answer(found());

    expect(view.element.querySelector('[data-testid="search-empty"]')!.textContent).toContain(
      'Nothing matches “zzz”'
    );
  });

  it('shows snippets as text with only the marked words highlighted', async () => {
    const view = await render('/search?q=starter');
    const snippetHtml =
      'Starter is <mark>$15</mark> <img src=x onerror="alert(1)"><script>alert(2)</script>';
    await view.answer(found(hit({ snippetHtml })));

    const snippet = view.element.querySelector('[data-testid="search-snippet"]')!;
    expect(snippet.querySelectorAll('mark').length).toBe(1);
    expect(snippet.querySelector('mark')!.textContent).toBe('$15');
    expect(snippet.querySelector('img, script')).toBeNull();
    expect(snippet.textContent).toContain('alert(2)');
  });
});
