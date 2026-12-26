import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { ToastService } from '@jagveerllc/platform/ui';
import { flushSourcesSetup } from '@/features/sources/testing';
import { testDocument, testProject } from './testing';
import { ProjectDetailPageComponent } from './project-detail.page';

const PROJECTS_URL = '/api/workspaces/acme/projects';
const DOCUMENTS_URL = '/api/workspaces/acme/documents';
const STARRED_URL = '/api/workspaces/acme/documents/starred';

async function render(url: string) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter(
        [{ path: 'projects/:id', component: ProjectDetailPageComponent }],
        withComponentInputBinding()
      ),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const harness = await RouterTestingHarness.create();
  await harness.navigateByUrl(url);
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    harness.detectChanges();
    await harness.fixture.whenStable();
    harness.detectChanges();
  };
  return { harness, http, settle, element: () => harness.routeNativeElement as HTMLElement };
}

describe('ProjectDetailPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('opens on the documents tab', async () => {
    const view = await render('/projects/p1');
    view.http.expectOne(`${PROJECTS_URL}/p1`).flush(testProject({ id: 'p1', name: 'Payments' }));
    await view.settle();
    view.http.expectOne(STARRED_URL).flush([]);
    view.http.expectOne((r) => r.url === DOCUMENTS_URL).flush([testDocument({ projectId: 'p1' })]);
    await view.settle();

    expect(view.element().querySelector('[data-testid="project-name"]')!.textContent).toContain(
      'Payments'
    );
    expect(
      view.element().querySelector('[data-testid="tab-documents"]')!.getAttribute('aria-selected')
    ).toBe('true');
    expect(view.element().querySelectorAll('[data-testid="document-row"]').length).toBe(1);
    expect(view.element().textContent).not.toMatch(/artifact/i);
  });

  it('opens the tab named in the URL', async () => {
    const view = await render('/projects/p1?tab=sources');
    view.http.expectOne(`${PROJECTS_URL}/p1`).flush(testProject({ id: 'p1' }));
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    view.http.match((r) => r.url === `${PROJECTS_URL}/p1/credentials`).forEach((r) => r.flush([]));
    flushSourcesSetup(view.http);
    await view.settle();

    expect(
      view.element().querySelector('[data-testid="tab-sources"]')!.getAttribute('aria-selected')
    ).toBe('true');

    // Clicking the same project in the sidebar strips the query without recreating the page.
    await view.harness.navigateByUrl('/projects/p1');
    await view.settle();
    view.http.expectNone(PROJECTS_URL + '/p1');
    view.http.expectOne(STARRED_URL).flush([]);
    view.http.expectOne((r) => r.url === DOCUMENTS_URL).flush([]);
    await view.settle();
    expect(
      view.element().querySelector('[data-testid="tab-documents"]')!.getAttribute('aria-selected')
    ).toBe('true');
  });

  it('loads the next project when the route moves to it', async () => {
    const view = await render('/projects/p1');
    view.http.expectOne(`${PROJECTS_URL}/p1`).flush(testProject({ id: 'p1', name: 'Payments' }));
    await view.settle();
    // The person's stars, once (C12.1).
    view.http.expectOne(STARRED_URL).flush([]);
    view.http
      .expectOne((r) => r.url === DOCUMENTS_URL && r.params.get('projectId') === 'p1')
      .flush([]);
    await view.settle();

    await view.harness.navigateByUrl('/projects/p2');
    view.http.expectOne(`${PROJECTS_URL}/p2`).flush(testProject({ id: 'p2', name: 'Growth' }));
    await view.settle();
    view.http
      .expectOne((r) => r.url === DOCUMENTS_URL && r.params.get('projectId') === 'p2')
      .flush([]);
    await view.settle();

    expect(view.element().querySelector('[data-testid="project-name"]')!.textContent).toContain(
      'Growth'
    );
  });

  it('says when the project is not found', async () => {
    const view = await render('/projects/missing');
    view.http
      .expectOne(`${PROJECTS_URL}/missing`)
      .flush(null, { status: 404, statusText: 'Not Found' });
    await view.settle();

    expect(view.element().textContent).toContain('Project not found');
  });

  it('offers to try again when the project could not be read', async () => {
    const view = await render('/projects/project-1');
    view.http
      .expectOne(`${PROJECTS_URL}/project-1`)
      .flush(null, { status: 500, statusText: 'Server Error' });
    await view.settle();
    expect(view.element().textContent).not.toContain('Project not found');

    view
      .element()
      .querySelector<HTMLButtonElement>('[data-testid="project-error"] button')!
      .click();
    view.http
      .expectOne(`${PROJECTS_URL}/project-1`)
      .flush(null, { status: 404, statusText: 'Not Found' });
    await view.settle();
    expect(view.element().querySelector('[data-testid="project-error"]')).toBeNull();
    expect(view.element().textContent).toContain('Project not found');
  });
});
