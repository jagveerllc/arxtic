import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocumentDetail, testProject, testSource } from '@/features/projects/testing';
import { ProjectCredentialsStore } from '@/features/sources/accounts/credentials.store';
import { ConnectFlow } from '@/features/sources/accounts/connect-flow';
import { ToastService } from '@jagveerllc/platform/ui';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { testCredential, testDescriptor, testGoogleAccount } from '@/features/sources/testing';
import type { TemplateSummary } from '@/api/sections';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import { templateTimeZone } from '@/features/editor/live-sections/section-state';
import { TemplatesPageComponent } from './templates.page';

const TEMPLATES_URL = '/api/workspaces/acme/templates';
const PROJECTS_URL = '/api/workspaces/acme/projects';

function battlecard(): TemplateSummary {
  return {
    key: 'battlecard',
    name: 'Sales battlecard',
    description: "Track a competitor's pricing and releases.",
    sections: [
      { ref: 'pricing', title: 'Pricing', mode: 'KeepCurrent' },
      { ref: 'shipped', title: 'What they shipped', mode: 'AddItems' },
      { ref: 'win', title: 'How we win', mode: 'Watch' },
    ],
    inputs: [
      {
        slot: 'pricingPage',
        label: 'Pricing page URL',
        connector: 'WebPage',
        fields: ['url'],
        hint: null,
      },
      {
        slot: 'repository',
        label: 'GitHub repository',
        connector: 'GitHub',
        fields: ['owner', 'repo'],
        hint: null,
      },
    ],
    requires: ['WebPage', 'GitHub'],
    available: true,
    sample: 'sample:battlecard',
  };
}

function helpArticle(): TemplateSummary {
  return {
    key: 'help-article',
    name: 'Help article',
    description: 'Explain one feature to customers.',
    sections: [{ ref: 'steps', title: 'Steps', mode: 'KeepCurrent' }],
    inputs: ['productPage', 'releaseNotes'].map((slot, index) => ({
      slot,
      label: index ? 'Release notes' : 'Product page',
      connector: 'WebPage',
      fields: ['url'],
      hint: null,
      optional: index > 0,
    })),
    requires: ['WebPage'],
    available: true,
  };
}

function sprintStatusJira(overrides: Partial<TemplateSummary> = {}): TemplateSummary {
  return {
    key: 'sprint-status-jira',
    name: 'Sprint status (Jira)',
    description: "A sprint's status from Jira.",
    sections: [
      { ref: 'open', title: 'Open issues', mode: 'KeepCurrent' },
      { ref: 'done', title: 'Done this week', mode: 'AddItems' },
      { ref: 'risks', title: 'Risks', mode: 'Watch' },
    ],
    inputs: [
      {
        slot: 'openIssues',
        label: "Jira query for the sprint's open issues",
        connector: 'Jira',
        fields: ['jql'],
        hint: 'In JQL, such as project = ENG AND sprint in openSprints().',
      },
      {
        slot: 'doneIssues',
        label: 'Jira query for done issues',
        connector: 'Jira',
        fields: ['jql'],
        hint: 'In JQL.',
      },
    ],
    requires: ['Jira'],
    available: true,
    ...overrides,
  };
}

function ownTemplate(overrides: Partial<TemplateSummary> = {}): TemplateSummary {
  return {
    key: 'workspace:t1',
    name: 'Weekly brief',
    description: 'Pricing, then how we compare.',
    sections: [
      { ref: 's1', title: 'Pricing', mode: 'KeepCurrent' },
      { ref: 's2', title: 'News', mode: 'AddItems' },
    ],
    inputs: [
      {
        slot: 'source1',
        label: 'Pricing page',
        connector: 'WebPage',
        fields: ['url'],
        hint: null,
        defaults: { url: 'https://acme.example/pricing' },
        sourceId: 'page',
      },
      {
        slot: 'source2',
        label: 'Acme blog',
        connector: 'Rss',
        fields: ['feedUrl'],
        hint: null,
        defaults: { feedUrl: 'https://acme.example/feed' },
        sourceId: 'gone',
      },
    ],
    requires: ['WebPage', 'Rss'],
    available: true,
    scope: 'Workspace',
    id: 't1',
    createdBy: { id: 'u1', name: 'Max' },
    createdAt: '2026-12-10T00:00:00Z',
    canManage: true,
    leftOut: null,
    ...overrides,
  };
}

const JIRA = testDescriptor({
  type: 'Jira',
  label: 'Jira',
  group: 'Issues',
  credentialProvider: 'jira',
  credential: 'Required',
  credentialKinds: ['Token'],
});

function releaseNotes(): TemplateSummary {
  return {
    key: 'release-notes',
    name: 'Release notes',
    description: 'Release notes for a GitHub repository.',
    sections: [
      { ref: 'unreleased', title: 'Unreleased changes', mode: 'KeepCurrent' },
      { ref: 'released', title: 'Released', mode: 'AddItems' },
    ],
    inputs: [
      {
        slot: 'commits',
        label: 'GitHub repository for commits',
        connector: 'GitHub',
        fields: ['owner', 'repo'],
        hint: null,
        sameAs: null,
      },
      {
        slot: 'releases',
        label: 'GitHub repository for releases',
        connector: 'GitHub',
        fields: ['owner', 'repo'],
        hint: 'Each new release is added to Released.',
        sameAs: 'commits',
      },
    ],
    requires: ['GitHub'],
    available: true,
  };
}

function policyPage(): TemplateSummary {
  return {
    key: 'policy-page',
    name: 'Policy page',
    description: 'A policy kept in Google Drive.',
    sections: [{ ref: 'summary', title: 'Summary', mode: 'KeepCurrent' }],
    inputs: [
      {
        slot: 'policyDocument',
        label: 'Policy document',
        connector: 'GoogleDrive',
        fields: ['file', 'name'],
        hint: null,
      },
    ],
    requires: ['GoogleDrive'],
    available: true,
  };
}

async function render(
  role: WorkspaceRole = 'Owner',
  projects = [testProject({ id: 'p1', name: 'Payments' })],
  query: Record<string, string> | null = null
) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
      ...(query
        ? [
            {
              provide: ActivatedRoute,
              useValue: { snapshot: { queryParamMap: convertToParamMap(query) } },
            },
          ]
        : []),
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(TemplatesPageComponent);
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  await settle();
  http.expectOne(PROJECTS_URL).flush(projects);
  const templates = http.expectOne(TEMPLATES_URL);
  expect(templates.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
  const element = fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`);
  const type = (id: string, value: string) => {
    const input = q<HTMLInputElement>(id)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
  };
  return { fixture, http, settle, element, q, type, templates, navigate };
}

describe('TemplatesPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('shows each template with its live sections and what it needs', async () => {
    const view = await render();
    view.templates.flush([battlecard()]);
    await view.settle();
    const card = view.q('template-card')!;
    expect(card.textContent).toContain('Sales battlecard');
    expect(card.textContent).toContain('What they shipped');
    expect(card.textContent).toContain('Add new items');
    expect(card.textContent).toContain('Needs: Pricing page URL, GitHub repository');
  });

  it('creates a document from new sources, then opens it', async () => {
    const view = await render();
    view.templates.flush([battlecard()]);
    await view.settle();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    await view.settle();
    expect(view.q<HTMLInputElement>('template-title')!.value).toBe('Sales battlecard');

    // Nothing filled in: it says what's missing and sends nothing.
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    expect(view.q('template-problem')!.textContent).toContain('Pricing page URL');

    view.type('slot-field-pricingPage-url', 'acme.example/pricing');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    expect(view.q('template-problem')!.textContent).toContain('https://');

    view.type('slot-field-pricingPage-url', 'https://acme.example/pricing');
    view.type('slot-field-repository-owner', 'acme');
    view.type('slot-field-repository-repo', 'app');
    view.type('template-title', 'Acme');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body).toEqual({
      projectId: 'p1',
      title: 'Acme',
      content: {
        templateKey: 'battlecard',
        inputs: {
          pricingPage: { connector: 'WebPage', config: { url: 'https://acme.example/pricing' } },
          repository: { connector: 'GitHub', config: { owner: 'acme', repo: 'app' } },
        },
        // The template's Daily and Weekly rhythms run in the reader's zone.
        timezone: templateTimeZone() ?? undefined,
      },
    });
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'new-doc']);
  });

  it('goes without an optional source, and takes any source of the project for a page', async () => {
    const view = await render();
    view.templates.flush([helpArticle()]);
    await view.settle();
    expect(view.q('template-card')!.textContent).toContain(
      'Needs: Product page, Release notes (optional)'
    );
    expect(view.q('show-sample')).toBeNull();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http
      .expectOne(`${PROJECTS_URL}/p1/sources`)
      .flush([testSource({ id: 'note', name: 'Export notes', connectorType: 'Manual' })]);
    await view.settle();
    expect(view.q('slot-none-productPage')).toBeNull();
    view.q<HTMLButtonElement>('slot-existing-productPage')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    expect(view.q('template-problem')!.textContent).toContain(
      'Fill in Release notes (Page URL), or choose None.'
    );

    view.q<HTMLButtonElement>('slot-none-releaseNotes')!.click();
    await view.settle();
    expect(view.q('slot-releaseNotes')!.textContent).toContain('leaves out the sections');
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.inputs).toEqual({ productPage: { sourceId: 'note' } });
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
  });

  it('makes a sample at once and opens it', async () => {
    const view = await render();
    view.templates.flush([battlecard()]);
    await view.settle();
    const button = view.q<HTMLButtonElement>('show-sample')!;
    expect(button.textContent!.replace(/\s+/g, ' ').trim()).toBe(
      'Show me a sample of Sales battlecard'
    );
    button.click();
    await view.settle();
    expect(button.disabled).toBe(true);
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body).toEqual({
      projectId: 'p1',
      title: 'Sample: sales battlecard',
      content: { templateKey: 'sample:battlecard', timezone: templateTimeZone() ?? undefined },
    });
    request.flush(testDocumentDetail({ id: 'sample-doc' }));
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'sample-doc']);
  });

  it("opens the form of the template a link names, and tidies the page's address", async () => {
    const view = await render('Owner', undefined, { template: 'help-article' });
    view.templates.flush([battlecard(), helpArticle()]);
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    await view.settle();
    expect(view.q<HTMLInputElement>('template-title')!.value).toBe('Help article');
    expect(view.navigate).toHaveBeenCalledWith(
      [],
      expect.objectContaining({ queryParams: {}, replaceUrl: true })
    );
  });

  it('leaves the time zone out when the browser reports one the server would refuse', async () => {
    const resolved = Intl.DateTimeFormat.prototype.resolvedOptions;
    vi.spyOn(Intl.DateTimeFormat.prototype, 'resolvedOptions').mockImplementation(function (
      this: Intl.DateTimeFormat
    ) {
      return { ...resolved.call(this), timeZone: 'Etc/Unknown' };
    });
    const view = await render();
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    view.templates.flush([battlecard()]);
    await view.settle();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    await view.settle();
    view.type('slot-field-pricingPage-url', 'https://acme.example/pricing');
    view.type('slot-field-repository-owner', 'acme');
    view.type('slot-field-repository-repo', 'app');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    // Left out, so the server uses UTC rather than refusing the document (400).
    expect(request.request.body.content).not.toHaveProperty('timezone');
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
    vi.restoreAllMocks();
  });

  it("fills a slot with one of the project's sources", async () => {
    const view = await render();
    view.templates.flush([battlecard()]);
    await view.settle();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http
      .expectOne(`${PROJECTS_URL}/p1/sources`)
      .flush([
        testSource({ id: 'page', name: 'Acme pricing', connectorType: 'WebPage' }),
        testSource({ id: 'feed', name: 'Acme blog', connectorType: 'Rss' }),
      ]);
    await view.settle();
    // A repository slot takes only a repository; a web page slot takes any source.
    expect(view.q('slot-existing-repository')).toBeNull();
    view.q<HTMLButtonElement>('slot-existing-pricingPage')!.click();
    await view.settle();
    const select = view.q<HTMLSelectElement>('slot-source-pricingPage')!;
    expect(Array.from(select.options).map((o) => o.textContent.trim())).toEqual([
      'Acme pricing',
      'Acme blog',
    ]);
    view.type('slot-field-repository-owner', 'acme');
    view.type('slot-field-repository-repo', 'app');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.inputs.pricingPage).toEqual({ sourceId: 'page' });
    // The API refuses (the live section limit): the dialog stays, ready to try again.
    request.flush({ type: 'limit-reached' }, { status: 402, statusText: 'Payment Required' });
    await view.settle();
    expect(view.q('template-dialog')).not.toBeNull();
    expect(view.q<HTMLButtonElement>('template-create')!.disabled).toBe(false);
  });

  it("leaves out a built-in template whose connector this server hasn't set up, and says which one the workspace's needs", async () => {
    const view = await render();
    view.templates.flush([
      sprintStatusJira({ available: false, scope: 'Workspace', key: 'workspace:t1', id: 't1' }),
      battlecard(),
      sprintStatusJira({ available: false }),
    ]);
    await view.settle();
    const [jira, watch, ...others] = Array.from(
      view.element.querySelectorAll('[data-testid="template-card"]')
    );
    expect(others).toEqual([]);
    expect(jira.querySelector('[data-testid="template-unavailable"]')!.textContent).toContain(
      'Needs Jira set up on this server'
    );
    expect(jira.getAttribute('aria-disabled')).toBe('true');
    expect(jira.querySelector<HTMLButtonElement>('[data-testid="use-template"]')!.disabled).toBe(
      true
    );
    expect(watch.querySelector('[data-testid="template-unavailable"]')).toBeNull();
    expect(watch.querySelector<HTMLButtonElement>('[data-testid="use-template"]')!.disabled).toBe(
      false
    );
  });

  it('asks to connect the account a new source reads through first, then takes its query', async () => {
    const view = await render();
    view.templates.flush([sprintStatusJira()]);
    await view.settle();
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    view.http.expectOne('/api/connectors').flush([JIRA]);
    view.http.expectOne(`${PROJECTS_URL}/p1/credentials`).flush([]);
    await view.settle();

    // No Jira account in the project: each new Jira source offers Connect instead of its query, and nothing is sent.
    expect(view.q('slot-needs-account-openIssues')!.textContent).toContain('Connect Jira first');
    expect(view.q('slot-field-openIssues-jql')).toBeNull();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    expect(view.q('template-problem')!.textContent).toContain(
      "Connect Jira for Jira query for the sprint's open issues."
    );

    view.q<HTMLButtonElement>('slot-connect-openIssues')!.click();
    await view.settle();
    expect(view.q('connect-account-dialog')).not.toBeNull();
    // The token is saved there (its own tests cover how); Escape then closes that dialog only.
    TestBed.inject(ProjectCredentialsStore).upsert(
      'p1',
      testCredential({ provider: 'jira', label: 'Jira (acme)' })
    );
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.q('connect-account-dialog')).toBeNull();
    expect(view.q('template-dialog')).not.toBeNull();

    expect(view.q('slot-needs-account-openIssues')).toBeNull();
    expect(view.q('slot-field-openIssues-jql')!.tagName).toBe('TEXTAREA');
    expect(view.q('slot-hint-openIssues')!.textContent).toContain('sprint in openSprints()');
    view.type('slot-field-openIssues-jql', 'project = ENG\nAND statusCategory != Done');
    view.type('slot-field-doneIssues-jql', 'project = ENG AND statusCategory = Done');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.inputs).toEqual({
      openIssues: {
        connector: 'Jira',
        config: { jql: 'project = ENG\nAND statusCategory != Done' },
      },
      doneIssues: { connector: 'Jira', config: { jql: 'project = ENG AND statusCategory = Done' } },
    });
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
  });

  it('asks a slot with no settings for nothing, says what it gets, and sends no settings', async () => {
    const inbox: TemplateSummary = {
      key: 'inbox-digest',
      name: 'Inbox digest',
      description: 'Forward mail to the document.',
      sections: [{ ref: 'latest', title: 'Latest messages', mode: 'AddItems' }],
      inputs: [
        {
          slot: 'inbox',
          label: 'Email inbox',
          connector: 'InboundEmail',
          fields: [],
          hint: 'Arxtic gives the new source its own email address.',
        },
      ],
      requires: ['InboundEmail'],
      available: true,
    };
    const view = await render();
    view.templates.flush([inbox]);
    await view.settle();
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    // Inbound email reads through no account: no catalog, no accounts.
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    await view.settle();

    expect(view.q('slot-inbox')!.querySelector('input, textarea')).toBeNull();
    expect(view.q('slot-hint-inbox')!.textContent).toContain('its own email address');
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.inputs).toEqual({
      inbox: { connector: 'InboundEmail', config: {} },
    });
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
  });

  it('lets Viewers look but not use, and makes the first project for whoever can', async () => {
    const viewer = await render('Viewer');
    viewer.templates.flush([battlecard()]);
    await viewer.settle();
    expect(viewer.q('templates-viewer')).not.toBeNull();
    expect(viewer.q('use-template')).toBeNull();
    TestBed.inject(HttpTestingController).verify();
    TestBed.resetTestingModule();

    const empty = await render('Owner', []);
    empty.templates.flush([battlecard()]);
    await empty.settle();
    empty.q<HTMLButtonElement>('use-template')!.click();
    const made = empty.http.expectOne((r) => r.method === 'POST' && r.url === PROJECTS_URL);
    expect(made.request.body).toEqual({ name: 'Getting started' });
    made.flush(testProject({ id: 'first', name: 'Getting started' }));
    await empty.settle();
    empty.http.expectOne(`${PROJECTS_URL}/first/sources`).flush([]);
    expect(empty.q<HTMLSelectElement>('template-project')!.value).toBe('first');
  });

  it("shows the workspace's own templates first, with who made them, and renames or deletes those it may", async () => {
    const view = await render();
    const success = vi.spyOn(TestBed.inject(ToastService), 'success');
    view.templates.flush([
      battlecard(),
      ownTemplate(),
      ownTemplate({
        key: 'workspace:t2',
        id: 't2',
        name: 'Status',
        canManage: false,
        createdBy: { id: 'u2', name: 'Vera' },
      }),
    ]);
    await view.settle();
    const own = view.q('own-templates')!;
    const [brief, status] = Array.from(
      own.querySelectorAll<HTMLElement>('[data-testid="template-card"]')
    );
    expect(brief.querySelector('[data-testid="template-maker"]')!.textContent).toContain(
      'Made by Max'
    );
    expect(status.querySelector('[data-testid="rename-template"]')).toBeNull();
    expect(view.q('templates')!.querySelectorAll('[data-testid="template-card"]')).toHaveLength(1);
    const rename = brief.querySelector<HTMLButtonElement>('[data-testid="rename-template"]')!;
    expect(rename.textContent!.replace(/\s+/g, ' ').trim()).toBe('Rename Weekly brief');

    rename.click();
    await view.settle();
    expect(view.q<HTMLInputElement>('template-name-input')!.value).toBe('Weekly brief');
    expect(view.q('template-details-dialog')!.textContent).not.toContain('never their tokens');
    view.type('template-name-input', 'Monday brief');
    await view.settle();
    view.q<HTMLButtonElement>('template-details-submit')!.click();
    await view.settle();
    const put = view.http.expectOne({ method: 'PUT', url: `${TEMPLATES_URL}/t1` });
    expect(put.request.body).toEqual({
      name: 'Monday brief',
      description: 'Pricing, then how we compare.',
    });
    put.flush(ownTemplate({ name: 'Monday brief' }));
    await view.settle();
    expect(view.q('template-details-dialog')).toBeNull();
    expect(own.querySelector('[data-testid="template-name"]')!.textContent).toBe('Monday brief');
    expect(success).toHaveBeenCalledWith('Template renamed.');

    own.querySelector<HTMLButtonElement>('[data-testid="delete-template"]')!.click();
    await view.settle();
    expect(view.element.querySelector('[role="alertdialog"]')!.textContent).toContain(
      'Delete “Monday brief”?'
    );
    view.q<HTMLButtonElement>('confirm')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'DELETE', url: `${TEMPLATES_URL}/t1` })
      .flush(null, { status: 204, statusText: 'No Content' });
    await view.settle();
    expect(
      Array.from(own.querySelectorAll('[data-testid="template-name"]')).map((n) => n.textContent)
    ).toEqual(['Status']);
    expect(success).toHaveBeenCalledWith('Template deleted.');
  });

  it("starts a workspace template's slots with its sources' settings, or the source itself when the project has it", async () => {
    const view = await render();
    view.templates.flush([ownTemplate()]);
    await view.settle();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http
      .expectOne(`${PROJECTS_URL}/p1/sources`)
      .flush([testSource({ id: 'page', name: 'Pricing page', connectorType: 'WebPage' })]);
    await view.settle();
    expect(view.q<HTMLSelectElement>('slot-source-source1')!.value).toBe('page');
    expect(view.q<HTMLInputElement>('slot-field-source2-feedUrl')!.value).toBe(
      'https://acme.example/feed'
    );

    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.templateKey).toBe('workspace:t1');
    expect(request.request.body.content.inputs).toEqual({
      source1: { sourceId: 'page' },
      source2: { connector: 'Rss', config: { feedUrl: 'https://acme.example/feed' } },
    });
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
  });

  it('tells editors how to make their own templates, and shows Viewers only those that exist', async () => {
    const view = await render();
    view.templates.flush([battlecard()]);
    await view.settle();
    expect(view.q('own-templates-empty')!.textContent).toContain('Save as template…');
    TestBed.inject(HttpTestingController).verify();
    TestBed.resetTestingModule();

    const viewer = await render('Viewer');
    viewer.templates.flush([battlecard()]);
    await viewer.settle();
    expect(viewer.q('own-templates')).toBeNull();
    TestBed.inject(HttpTestingController).verify();
    TestBed.resetTestingModule();

    const looking = await render('Viewer');
    looking.templates.flush([battlecard(), ownTemplate({ canManage: false })]);
    await looking.settle();
    expect(looking.q('own-templates')!.textContent).toContain('Weekly brief');
    expect(looking.q('rename-template')).toBeNull();
    expect(looking.q('delete-template')).toBeNull();
  });

  it('says so in place when templates can’t be loaded, and tries again', async () => {
    const view = await render();
    view.templates.flush({}, { status: 500, statusText: 'Server Error' });
    await view.settle();
    expect(view.q('templates-error')).not.toBeNull();
    view.q('templates-error')!.querySelector('button')!.click();
    view.http.expectOne(TEMPLATES_URL).flush([]);
    await view.settle();
    expect(view.q('templates-empty')).not.toBeNull();
  });

  it('reuses the commits repository for releases, unless told otherwise', async () => {
    const view = await render();
    view.templates.flush([releaseNotes()]);
    await view.settle();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    await view.settle();

    // Checked by default: releases asks for nothing of its own.
    expect(view.q<HTMLInputElement>('slot-same-releases')!.checked).toBe(true);
    expect(view.q('slot-same-releases')!.parentElement!.textContent).toContain(
      'Same as GitHub repository for commits'
    );
    expect(view.q('slot-field-releases-owner')).toBeNull();
    expect(view.q('slot-same-commits')).toBeNull();
    view.type('slot-field-commits-owner', 'acme');
    view.type('slot-field-commits-repo', 'app');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.inputs).toEqual({
      commits: { connector: 'GitHub', config: { owner: 'acme', repo: 'app' } },
      releases: { connector: 'GitHub', config: { owner: 'acme', repo: 'app' } },
    });
    // Refused: the form stays, and unchecking asks for the releases' own repository.
    request.flush({ type: 'limit-reached' }, { status: 402, statusText: 'Payment Required' });
    await view.settle();
    const same = view.q<HTMLInputElement>('slot-same-releases')!;
    same.checked = false;
    same.dispatchEvent(new Event('change'));
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    expect(view.q('template-problem')!.textContent).toContain('GitHub repository for releases');
    view.type('slot-field-releases-owner', 'acme');
    view.type('slot-field-releases-repo', 'releases');
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const again = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(again.request.body.content.inputs.releases).toEqual({
      connector: 'GitHub',
      config: { owner: 'acme', repo: 'releases' },
    });
    again.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'new-doc']);
  });

  it("shows a new inbox's address before opening the document", async () => {
    const inbox: TemplateSummary = {
      key: 'inbox-digest',
      name: 'Inbox digest',
      description: 'Forward mail to the document.',
      sections: [{ ref: 'latest', title: 'Latest messages', mode: 'AddItems' }],
      inputs: [
        { slot: 'inbox', label: 'Email inbox', connector: 'InboundEmail', fields: [], hint: null },
      ],
      requires: ['InboundEmail'],
      available: true,
    };
    const view = await render();
    view.templates.flush([inbox]);
    await view.settle();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' }).flush(
      testDocumentDetail({
        id: 'new-doc',
        title: 'Inbox digest',
        createdSources: [
          {
            slot: 'inbox',
            sourceId: 's1',
            name: 'Inbox',
            connectorType: 'InboundEmail',
            inboundAddress: 'in+abc@mail.example',
          },
        ],
      })
    );
    await view.settle();

    expect(view.navigate).not.toHaveBeenCalled();
    expect(view.q('template-done')!.textContent).toContain('Inbox digest is ready');
    expect(view.q<HTMLInputElement>('template-inbox-inbox-value')!.value).toBe(
      'in+abc@mail.example'
    );
    view.q<HTMLButtonElement>('template-open')!.click();
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'new-doc']);
  });

  it('reads a file chosen in Google Drive', async () => {
    const view = await render();
    view.templates.flush([policyPage()]);
    await view.settle();
    view.q<HTMLButtonElement>('use-template')!.click();
    await view.settle();
    view.http.expectOne(`${PROJECTS_URL}/p1/sources`).flush([]);
    view.http
      .expectOne(`${PROJECTS_URL}/p1/credentials`)
      .flush([testGoogleAccount({ 'Travel policy': 'document' })]);
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    expect(view.q('template-problem')!.textContent).toContain('Policy document');

    const select = view.q<HTMLSelectElement>('drive-file')!;
    select.value = 'file-travel-policy';
    select.dispatchEvent(new Event('change'));
    await view.settle();
    view.q<HTMLButtonElement>('template-create')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/documents' });
    expect(request.request.body.content.inputs).toEqual({
      policyDocument: {
        connector: 'GoogleDrive',
        config: { file: 'file-travel-policy', name: 'Travel policy' },
      },
    });
    request.flush(testDocumentDetail({ id: 'new-doc' }));
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'new-doc']);
  });
});
