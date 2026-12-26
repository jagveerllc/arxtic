import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocument, testDocumentDetail, testProject } from '@/features/projects/testing';
import { templateTimeZone } from '@/features/editor/live-sections/section-state';
import type { DocumentSummary } from '@/api/documents';
import type { TemplateSummary } from '@/api/sections';
import type { SharedDocument } from '@/api/sharing';
import { testSharedDocument } from '@/features/sharing/testing';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import { HomePageComponent } from './home.page';

const DOCUMENTS_URL = '/api/workspaces/acme/documents';
const PROJECTS_URL = '/api/workspaces/acme/projects';
const REVIEW_URL = '/api/workspaces/acme/needs-review';
const TEMPLATES_URL = '/api/workspaces/acme/templates';
const STARRED_URL = '/api/workspaces/acme/documents/starred';
const RECENT_URL = '/api/workspaces/acme/documents/recent';
const SHARED_URL = '/api/shared';

async function render(role: WorkspaceRole = 'Owner') {
  TestBed.configureTestingModule({
    imports: [HomePageComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
    ],
  });
  const canEdit = role !== 'Viewer';
  const fixture = TestBed.createComponent(HomePageComponent);
  fixture.detectChanges();
  await fixture.whenStable();
  const element = fixture.nativeElement as HTMLElement;
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  return {
    fixture,
    element,
    http,
    settle,
    find: <T extends Element = HTMLElement>(id: string) =>
      element.querySelector<T>(`[data-testid="${id}"]`),
    /** Answers home's requests: projects, documents, needs-review and templates, and the person's stars and visits. */
    respond: async (
      projects = [testProject()],
      documents = [testDocument()],
      review: DocumentSummary[] = [],
      templates: TemplateSummary[] = [],
      {
        starred = [],
        opened = [],
        shared = [],
      }: {
        starred?: DocumentSummary[];
        opened?: DocumentSummary[];
        shared?: SharedDocument[];
      } = {}
    ) => {
      http.expectOne(SHARED_URL).flush(shared);
      http.expectOne(PROJECTS_URL).flush(projects);
      http.expectOne(STARRED_URL).flush(starred);
      // Only the rows home shows, never the whole workspace.
      http
        .expectOne(
          (r) => r.url === DOCUMENTS_URL && r.method === 'GET' && r.params.get('limit') === '8'
        )
        .flush(documents);
      http.expectOne((r) => r.url === RECENT_URL && r.params.get('limit') === '8').flush(opened);
      // Not for Viewers, who can't review anything.
      if (canEdit) http.expectOne(REVIEW_URL).flush(review);
      else http.expectNone(REVIEW_URL);
      await settle();
      // Asked for once there is a project to use one in.
      http.match(TEMPLATES_URL).forEach((request) => request.flush(templates));
      await settle();
    },
  };
}

function testTemplate(overrides: Partial<TemplateSummary> = {}): TemplateSummary {
  return {
    key: 'battlecard',
    name: 'Sales battlecard',
    description: "Track a competitor's pricing.",
    sections: [{ ref: 'pricing', title: 'Pricing', mode: 'KeepCurrent' }],
    inputs: [
      {
        slot: 'pricingPage',
        label: 'Pricing page URL',
        connector: 'WebPage',
        fields: ['url'],
        hint: null,
      },
    ],
    requires: ['WebPage'],
    available: true,
    ...overrides,
  };
}

describe('HomePageComponent', () => {
  it('says when the recent documents fail to load instead of offering a first document', async () => {
    const view = await render();
    view.http.expectOne(PROJECTS_URL).flush([testProject()]);
    view.http.expectOne(SHARED_URL).flush([]);
    view.http.expectOne(STARRED_URL).flush([]);
    view.http
      .expectOne((r) => r.url === DOCUMENTS_URL && r.params.get('limit') === '8')
      .flush({}, { status: 500, statusText: 'Error' });
    // The failed list cancels the one of opened documents.
    view.http.match((r) => r.url === RECENT_URL);
    view.http.expectOne(REVIEW_URL).flush([]);
    await view.settle();
    view.http.expectOne(TEMPLATES_URL).flush([]);
    await view.settle();

    expect(view.find('recent-error')).not.toBeNull();
    expect(view.find('recent-empty')).toBeNull();
    view.find<HTMLButtonElement>('recent-error')!.querySelector('button')!.click();
    view.http
      .expectOne((r) => r.url === DOCUMENTS_URL && r.params.get('limit') === '8')
      .flush([testDocument()]);
    view.http.expectOne((r) => r.url === RECENT_URL).flush([]);
    view.http.expectOne(SHARED_URL).flush([]);
    await view.settle();
    expect(view.find('recent-error')).toBeNull();
    expect(view.find('recent-documents')).not.toBeNull();
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists the most recently edited documents with their project, at most eight', async () => {
    const view = await render();
    const documents = Array.from({ length: 10 }, (_, i) =>
      testDocument({ id: `d${i}`, title: `Doc ${i}` })
    );
    await view.respond([testProject({ id: 'project-1', name: 'Payments' })], documents);

    const rows = view.find('recent-documents')!.querySelectorAll('[data-testid="document-row"]');
    expect(rows.length).toBe(8);
    expect(rows[0].textContent).toContain('Doc 0');
    expect(rows[0].textContent).toContain('Payments');
    expect(rows[0].textContent).toMatch(/Edited .+ by Ada Lovelace/);
    expect(rows[0].querySelector('a')!.getAttribute('href')).toBe('/w/acme/d/d0');
  });

  it('says when nothing needs review, and offers the templates', async () => {
    const view = await render();
    await view.respond([testProject()], [testDocument()], [], [testTemplate()]);

    expect(view.find('needs-review-empty')).not.toBeNull();
    const shelf = view.find('template-shelf')!;
    expect(shelf.textContent).toContain('Sales battlecard');
    expect(shelf.querySelector('[data-testid="use-template"]')).not.toBeNull();
  });

  it('shows only the templates this server can use', async () => {
    const view = await render();
    const off = (key: string) =>
      testTemplate({ key, name: `Off ${key}`, requires: ['Slack'], available: false });
    const on = (key: string) => testTemplate({ key, name: `On ${key}` });
    await view.respond(
      [testProject()],
      [testDocument()],
      [],
      [off('a'), on('b'), off('c'), on('d'), on('e')]
    );

    const names = Array.from(view.element.querySelectorAll('[data-testid="template-name"]')).map(
      (n) => n.textContent
    );
    expect(names).toEqual(['On b', 'On d', 'On e']);
  });

  it('lists the documents needs-review returns: changes waiting or stale sections', async () => {
    const view = await render();
    await view.respond(
      [testProject()],
      [testDocument({ id: 'calm', title: 'Calm' })],
      [
        testDocument({ id: 'waiting', title: 'Waiting', changesWaiting: 2, liveSectionCount: 1 }),
        testDocument({ id: 'stale', title: 'Stale', staleSections: 1, liveSectionCount: 1 }),
      ]
    );

    const review = view.find('needs-review')!;
    expect(
      Array.from(review.querySelectorAll('[data-testid="document-title"]')).map(
        (e) => e.textContent
      )
    ).toEqual(['Waiting', 'Stale']);
    expect(review.textContent).toContain('2 changes waiting');
    expect(view.find('needs-review-empty')).toBeNull();
  });

  it('creates a document in the chosen project and opens it', async () => {
    const view = await render();
    await view.respond(
      [testProject({ id: 'p-b', name: 'Beta' }), testProject({ id: 'p-a', name: 'Alpha' })],
      []
    );
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);

    view.find<HTMLButtonElement>('new-document')!.click();
    await view.settle();
    const project = view.find<HTMLSelectElement>('document-project')!;
    expect(Array.from(project.options).map((o) => o.textContent?.trim())).toEqual([
      'Alpha',
      'Beta',
    ]);
    project.value = 'p-b';
    project.dispatchEvent(new Event('change'));
    await view.settle();
    view.find<HTMLButtonElement>('create-document-submit')!.click();
    await view.settle();

    const request = view.http.expectOne({ method: 'POST', url: DOCUMENTS_URL });
    expect(request.request.body).toEqual({ projectId: 'p-b', title: 'Untitled' });
    request.flush(testDocumentDetail({ id: 'new-doc', projectId: 'p-b' }));
    await view.settle();

    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'new-doc']);
  });

  it('offers Create project instead when there are no projects yet', async () => {
    const view = await render();
    await view.respond([], []);

    expect(view.find('create-project')).not.toBeNull();
    expect(view.find('new-document')).toBeNull();
    expect(view.find('start-card')).not.toBeNull();
  });

  it("doesn't let Viewers create anything", async () => {
    const view = await render('Viewer');
    await view.respond([testProject()], [], [], [testTemplate()]);

    expect(view.find('new-document')).toBeNull();
    expect(view.find('import-markdown')).toBeNull();
    expect(view.find('create-project')).toBeNull();
    expect(view.find('home-summary')!.textContent).toContain("You're a Viewer here");
    expect(view.find('recent-empty')!.textContent).toContain('Nobody has written a document');
    expect(view.find('template-shelf')).toBeNull();
    expect(view.element.textContent).not.toContain('Needs review');
  });

  it('asks what should stay up to date first: a link makes the project, the document and its section', async () => {
    const view = await render();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await view.respond([], []);
    expect(view.find('needs-review-empty')).toBeNull();
    expect(view.find('recent-empty')).toBeNull();

    const link = view.find<HTMLInputElement>('start-link')!;
    const type = async (text: string) => {
      link.value = text;
      link.dispatchEvent(new Event('input'));
      await view.settle();
      view.find<HTMLButtonElement>('start-submit')!.click();
      await view.settle();
    };
    await type('our pricing');
    expect(view.find('start-problem')).not.toBeNull();
    await type('acme.example/pricing');
    expect(view.find('start-problem')).toBeNull();
    const project = view.http.expectOne({ method: 'POST', url: PROJECTS_URL });
    expect(project.request.body).toEqual({ name: 'Getting started' });
    project.flush(testProject({ id: 'p1' }));
    const document = view.http.expectOne({ method: 'POST', url: DOCUMENTS_URL });
    expect(document.request.body).toMatchObject({
      projectId: 'p1',
      title: 'acme.example: pricing',
      content: {
        templateKey: 'web-page',
        inputs: {
          page: { connector: 'WebPage', config: { url: 'https://acme.example/pricing' } },
        },
      },
    });
    document.flush(testDocumentDetail({ id: 'started' }));
    await view.settle();
    view.http.match(TEMPLATES_URL);
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'started']);
  });

  it('keeps asking beside the sample, and stops once there is a document of their own', async () => {
    const view = await render();
    const sample = testDocument({ id: 's', title: 'Sample', templateKey: 'sample:battlecard' });
    await view.respond([testProject()], [sample]);
    expect(view.find('start-card')).not.toBeNull();
    expect(view.find('start-sample')).toBeNull();
    expect(view.find('recent-documents')!.textContent).toContain('Sample');
  });

  it('makes the sample in the project there is', async () => {
    const view = await render();
    await view.respond([testProject({ id: 'p1' })], []);
    view.find<HTMLButtonElement>('start-sample')!.click();
    const document = view.http.expectOne({ method: 'POST', url: DOCUMENTS_URL });
    expect(document.request.body).toMatchObject({
      projectId: 'p1',
      title: 'Sample: sales battlecard',
      content: { templateKey: 'sample:battlecard' },
    });
    document.flush({}, { status: 402, statusText: 'Limit' });
    await view.settle();
    expect(view.find<HTMLButtonElement>('start-sample')!.disabled).toBe(false);
  });

  it('starts a document from a template on the shelf and opens it', async () => {
    const view = await render();
    await view.respond([testProject({ id: 'p1' })], [], [], [testTemplate()]);
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);

    view.find<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne('/api/workspaces/acme/projects/p1/sources').flush([]);
    await view.settle();
    const url = view.find<HTMLInputElement>('slot-field-pricingPage-url')!;
    url.value = 'https://acme.example/pricing';
    url.dispatchEvent(new Event('input'));
    view.find<HTMLButtonElement>('template-create')!.click();
    await view.settle();

    const request = view.http.expectOne({ method: 'POST', url: DOCUMENTS_URL });
    expect(request.request.body).toEqual({
      projectId: 'p1',
      title: 'Sales battlecard',
      content: {
        templateKey: 'battlecard',
        inputs: {
          pricingPage: { connector: 'WebPage', config: { url: 'https://acme.example/pricing' } },
        },
        timezone: templateTimeZone() ?? undefined,
      },
    });
    request.flush(testDocumentDetail({ id: 'from-template' }));
    await view.settle();
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'from-template']);
  });

  it('says so in place when needs-review fails, without a toast', async () => {
    const view = await render();
    view.http.expectOne(PROJECTS_URL).flush([testProject()]);
    view.http.expectOne(SHARED_URL).flush([]);
    view.http.expectOne(STARRED_URL).flush([]);
    view.http
      .expectOne((r) => r.url === DOCUMENTS_URL && r.method === 'GET')
      .flush([testDocument()]);
    view.http.expectOne((r) => r.url === RECENT_URL).flush([]);
    const review = view.http.expectOne(REVIEW_URL);
    expect(review.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    review.flush({}, { status: 500, statusText: 'Server Error' });
    await view.settle();
    view.http.expectOne(TEMPLATES_URL).flush([]);
    await view.settle();

    expect(view.find('needs-review-error')).not.toBeNull();
  });

  it('shows the starred documents above the recent ones, each star pressed', async () => {
    const view = await render();
    await view.respond([testProject()], [testDocument({ id: 'd1', title: 'Edited' })], [], [], {
      starred: [
        testDocument({ id: 's1', title: 'Roadmap' }),
        testDocument({ id: 's2', title: 'Pricing' }),
      ],
    });

    const starred = view.find('starred-documents')!;
    expect(
      Array.from(starred.querySelectorAll('[data-testid="document-title"]')).map(
        (e) => e.textContent
      )
    ).toEqual(['Roadmap', 'Pricing']);
    const star = starred.querySelector<HTMLButtonElement>('[data-testid="star-document"]')!;
    expect(star.getAttribute('aria-pressed')).toBe('true');
    expect(star.textContent).toContain('Star Roadmap');
    expect(starred.querySelector('a')!.getAttribute('href')).toBe('/w/acme/d/s1');
    // Without anything opened yet, the recent list is the one edited last, with no choice to make.
    expect(view.find('recent-views')).toBeNull();
    expect(view.find('recent-documents')!.textContent).toContain('Edited');
  });

  it('has no Starred section until something is starred', async () => {
    const view = await render();
    await view.respond();

    expect(view.find('starred-documents')).toBeNull();
    expect(view.element.textContent).not.toContain('Starred');
  });

  it('lists what the person opened last first, and what anyone edited on request', async () => {
    const view = await render();
    await view.respond(
      [testProject()],
      [testDocument({ id: 'e1', title: 'Edited by someone' })],
      [],
      [],
      {
        opened: [
          testDocument({ id: 'o1', title: 'Opened last' }),
          testDocument({ id: 'o2', title: 'Opened before' }),
        ],
      }
    );

    const titles = () =>
      Array.from(
        view.find('recent-documents')!.querySelectorAll('[data-testid="document-title"]')
      ).map((e) => e.textContent);
    expect(titles()).toEqual(['Opened last', 'Opened before']);
    expect(view.find('recent-opened')!.getAttribute('aria-pressed')).toBe('true');

    view.find<HTMLButtonElement>('recent-edited')!.click();
    await view.settle();
    expect(titles()).toEqual(['Edited by someone']);
    expect(view.find('recent-edited')!.getAttribute('aria-pressed')).toBe('true');
    expect(view.find('recent-opened')!.getAttribute('aria-pressed')).toBe('false');
  });

  it('falls back to what anyone edited, quietly, when the opened list fails', async () => {
    const view = await render();
    view.http.expectOne(PROJECTS_URL).flush([testProject()]);
    view.http.expectOne(SHARED_URL).flush([]);
    view.http.expectOne(STARRED_URL).flush([]);
    view.http
      .expectOne((r) => r.url === DOCUMENTS_URL && r.method === 'GET')
      .flush([testDocument({ title: 'Edited' })]);
    const recent = view.http.expectOne((r) => r.url === RECENT_URL);
    expect(recent.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    recent.flush({}, { status: 500, statusText: 'Server Error' });
    view.http.expectOne(REVIEW_URL).flush([]);
    await view.settle();
    view.http.expectOne(TEMPLATES_URL).flush([]);
    await view.settle();

    expect(view.find('recent-documents')!.textContent).toContain('Edited');
    expect(view.find('recent-views')).toBeNull();
  });

  it('stars a recent document, which then shows under Starred, and takes the star away again', async () => {
    const view = await render();
    await view.respond([testProject()], [testDocument({ id: 'd1', title: 'Plan' })]);

    view
      .find('recent-documents')!
      .querySelector<HTMLButtonElement>('[data-testid="star-document"]')!
      .click();
    await view.settle();
    const put = view.http.expectOne({ method: 'PUT', url: `${DOCUMENTS_URL}/d1/star` });
    expect(view.find('starred-documents')!.textContent).toContain('Plan');
    put.flush({ documentId: 'd1', starredAt: '2026-12-10T00:00:00Z' });
    await view.settle();

    view
      .find('starred-documents')!
      .querySelector<HTMLButtonElement>('[data-testid="star-document"]')!
      .click();
    await view.settle();
    view.http
      .expectOne({ method: 'DELETE', url: `${DOCUMENTS_URL}/d1/star` })
      .flush(null, { status: 204, statusText: 'No Content' });
    await view.settle();
    expect(view.find('starred-documents')).toBeNull();
    expect(
      view
        .find('recent-documents')!
        .querySelector('[data-testid="star-document"]')!
        .getAttribute('aria-pressed')
    ).toBe('false');
  });

  it('shows what other workspaces shared with the person, first while there is nothing else', async () => {
    const shared = Array.from({ length: 6 }, (_, i) =>
      testSharedDocument({ id: `s${i}`, title: `Shared ${i}` })
    );
    const order = (element: HTMLElement) =>
      [...element.querySelectorAll('[data-testid="home-shared"], #recent-title')].map(
        (e) => e.id || 'shared'
      );
    const guest = await render('Viewer');
    await guest.respond([], [], [], [], { shared });
    expect(order(guest.element)).toEqual(['shared', 'recent-title']);
    const list = guest.find('home-shared')!;
    expect(list.querySelectorAll('[data-testid="shared-document"]')).toHaveLength(5);
    expect(list.textContent).toContain('See all 6');
    expect(list.querySelector('[data-testid="shared-open"]')!.getAttribute('href')).toBe(
      '/shared/d/s0'
    );
    TestBed.resetTestingModule();

    const member = await render();
    await member.respond([testProject()], [testDocument()], [], [], {
      shared: shared.slice(0, 1),
    });
    expect(order(member.element)).toEqual(['recent-title', 'shared']);
    expect(member.find('home-shared')!.textContent).not.toContain('See all');
  });

  it('puts the star back when the API refuses it', async () => {
    const view = await render();
    await view.respond([testProject()], [testDocument({ id: 'd1', title: 'Plan' })]);

    view
      .find('recent-documents')!
      .querySelector<HTMLButtonElement>('[data-testid="star-document"]')!
      .click();
    await view.settle();
    view.http
      .expectOne({ method: 'PUT', url: `${DOCUMENTS_URL}/d1/star` })
      .flush(
        { type: 'conflict', detail: 'You can star at most 200 documents.' },
        { status: 409, statusText: 'Conflict' }
      );
    await view.settle();

    expect(view.find('starred-documents')).toBeNull();
  });
});
