import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { Source, WorkspaceSourceRow } from '@/api/types';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testSource } from '@/features/projects/testing';
import { SourcesPageComponent } from './sources.page';

const ACME_URL = '/api/workspaces/acme/sources';
const GLOBEX_URL = '/api/workspaces/globex/sources';

function row(
  source: Partial<Source>,
  project: Partial<WorkspaceSourceRow['project']> = {}
): WorkspaceSourceRow {
  const projectId = source.projectId ?? project.id ?? 'p1';
  return {
    source: testSource({ ...source, projectId }),
    project: { id: projectId, name: 'Payments', archivedAt: null, ...project },
  };
}

async function render() {
  TestBed.configureTestingModule({
    imports: [SourcesPageComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([
        testWorkspace({ id: 'ws-acme', slug: 'acme', name: 'Acme' }),
        testWorkspace({ id: 'ws-globex', slug: 'globex', name: 'Globex' }),
      ]),
    ],
  });
  const fixture = TestBed.createComponent(SourcesPageComponent);
  fixture.detectChanges();
  await fixture.whenStable();
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const names = () =>
    Array.from(element.querySelectorAll('[data-testid="library-row"]')).map((r) =>
      r.querySelector('a')!.textContent?.trim()
    );
  return {
    element,
    http: TestBed.inject(HttpTestingController),
    settle,
    names,
    workspaces: TestBed.inject(WorkspaceService),
  };
}

describe('SourcesPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("lists every project's sources from one request, most recently changed first", async () => {
    const view = await render();
    view.http.expectOne(ACME_URL).flush([
      row({ id: 's1', projectId: 'p1', name: 'Old page', lastChangedAt: '2026-10-01T00:00:00Z' }),
      row({ id: 's2', projectId: 'p1', name: 'Never changed', lastChangedAt: null }),
      row(
        {
          id: 's3',
          projectId: 'p2',
          name: 'Changelog',
          connectorType: 'Rss',
          connectionConfig: JSON.stringify({ feedUrl: 'https://acme.example/feed.xml' }),
          lastChangedAt: '2026-10-31T00:00:00Z',
          checkInterval: 'Hourly',
        },
        { name: 'Growth', archivedAt: '2026-11-01T00:00:00Z' }
      ),
    ]);
    await view.settle();

    const rows = Array.from(view.element.querySelectorAll('[data-testid="library-row"]'));
    expect(view.names()).toEqual(['Changelog', 'Old page', 'Never changed']);
    expect(rows[0].textContent).toContain('RSS feed');
    expect(rows[0].textContent).toContain('https://acme.example/feed.xml');
    expect(rows[0].textContent).toContain('Growth');
    expect(rows[0].textContent).toContain('(archived)');
    expect(rows[1].textContent).not.toContain('(archived)');
    expect(rows[0].textContent).toContain('Every hour');
    expect(rows[2].textContent).toContain('None yet');
    expect(rows[0].querySelector('a')!.getAttribute('href')).toBe(
      '/w/acme/projects/p2?tab=sources'
    );
  });

  it('says when the sources could not be loaded, and tries again', async () => {
    const view = await render();
    view.http.expectOne(ACME_URL).flush(null, { status: 500, statusText: 'Server Error' });
    await view.settle();

    expect(view.element.querySelector('[data-testid="sources-error"]')).not.toBeNull();
    expect(view.element.querySelector('[data-testid="sources-empty"]')).toBeNull();

    view.element.querySelector<HTMLButtonElement>('[data-testid="sources-error"] button')!.click();
    await view.settle();
    view.http.expectOne(ACME_URL).flush([row({ name: 'Pricing' })]);
    await view.settle();

    expect(view.element.querySelector('[data-testid="sources-error"]')).toBeNull();
    expect(view.names()).toEqual(['Pricing']);
  });

  it("never shows one workspace's sources under another's name after a switch", async () => {
    const view = await render();
    view.http.expectOne(ACME_URL).flush([row({ id: 's1', name: 'Acme pricing' })]);
    await view.settle();
    expect(view.names()).toEqual(['Acme pricing']);

    view.workspaces.select('globex');
    await view.settle();
    expect(view.names()).toEqual([]);
    expect(view.element.querySelector('[aria-busy="true"]')).not.toBeNull();

    // Back to Acme before Globex answers: Globex's request is dropped, Acme's asked again.
    const globex = view.http.expectOne(GLOBEX_URL);
    view.workspaces.select('acme');
    await view.settle();
    expect(globex.cancelled).toBe(true);
    view.http.expectOne(ACME_URL).flush([row({ id: 's1', name: 'Acme pricing' })]);
    await view.settle();
    expect(view.names()).toEqual(['Acme pricing']);
  });

  it('filters by name, address or project', async () => {
    const view = await render();
    view.http.expectOne(ACME_URL).flush([
      row({ id: 's1', name: 'Acme pricing' }),
      row({
        id: 's2',
        name: 'Docs',
        connectionConfig: JSON.stringify({ url: 'https://docs.example' }),
      }),
    ]);
    await view.settle();

    const filter = view.element.querySelector<HTMLInputElement>('[data-testid="source-filter"]')!;
    filter.value = 'docs.example';
    filter.dispatchEvent(new Event('input'));
    await view.settle();
    expect(view.element.querySelectorAll('[data-testid="library-row"]').length).toBe(1);

    filter.value = 'payments acme';
    filter.dispatchEvent(new Event('input'));
    await view.settle();
    expect(view.names()).toEqual(['Acme pricing']);

    filter.value = 'nothing like it';
    filter.dispatchEvent(new Event('input'));
    await view.settle();
    expect(view.element.textContent).toContain('No sources match');
  });

  it('explains sources when there are none', async () => {
    const view = await render();
    view.http.expectOne(ACME_URL).flush([]);
    await view.settle();

    expect(view.element.querySelector('[data-testid="sources-empty"]')).not.toBeNull();
  });
});
