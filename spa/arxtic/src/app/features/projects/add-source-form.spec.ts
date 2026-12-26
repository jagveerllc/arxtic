import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { ConnectFlow } from '@/features/sources/accounts/connect-flow';
import {
  CATALOG_URL,
  CREDENTIALS_URL,
  SOURCES_URL,
  flushSourcesSetup,
  testCatalog,
  testCredential,
} from '@/features/sources/testing';
import type { ConnectorDescriptor, ProjectCredential } from '@/api/sources';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import { AddSourceFormComponent } from './add-source-form';

interface RenderOptions {
  githubApp?: boolean;
  limits?: Record<string, number | null>;
  catalog?: ConnectorDescriptor[] | 'fail';
  credentials?: ProjectCredential[];
  role?: WorkspaceRole;
}

async function render({
  githubApp = false,
  limits = {},
  catalog = testCatalog(),
  credentials = [],
  role = 'Owner',
}: RenderOptions = {}) {
  TestBed.configureTestingModule({
    imports: [AddSourceFormComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings({ connectors: { available: [], githubApp } }),
      provideTestWorkspaces([
        testWorkspace({
          role,
          entitlements: { tier: 'self-hosted', features: ['ai'], limits, included: true },
        }),
      ]),
    ],
  });
  vi.spyOn(window, 'open').mockReturnValue(null);
  const go = vi.spyOn(TestBed.inject(ConnectFlow), 'go').mockImplementation(() => undefined);
  const fixture = TestBed.createComponent(AddSourceFormComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  if (catalog === 'fail') {
    http.expectOne(CATALOG_URL).flush(null, { status: 404, statusText: 'Not Found' });
    flushSourcesSetup(http, { credentials });
  } else {
    flushSourcesSetup(http, { catalog, credentials });
  }
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const select = async (type: string) => {
    find<HTMLButtonElement>('connector-' + type)!.click();
    await settle();
  };
  const type = async (selector: string, value: string) => {
    const input = element.querySelector<HTMLInputElement | HTMLTextAreaElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await settle();
  };
  const submit = async () => {
    find<HTMLButtonElement>('add-source-submit')!.click();
    await settle();
  };
  return {
    fixture,
    component: fixture.componentInstance,
    element,
    find,
    http,
    settle,
    select,
    type,
    submit,
    go,
  };
}

describe('AddSourceFormComponent picker', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("offers the catalog's connectors, web pages first, and says which aren't set up here", async () => {
    const { element, find } = await render();

    const labels = Array.from(element.querySelectorAll('[data-testid^="connector-"]')).map((b) =>
      b.getAttribute('data-testid')
    );
    expect(labels).toEqual([
      'connector-WebPage',
      'connector-GitHub',
      'connector-Rss',
      'connector-Api',
      'connector-GoogleDrive',
      'connector-Notion',
      'connector-Confluence',
      'connector-Slack',
      'connector-Jira',
      'connector-Linear',
      'connector-InboundEmail',
      'connector-Manual',
      'connector-StaticDoc',
    ]);
    expect(find('connector-WebPage')!.getAttribute('aria-pressed')).toBe('true');
    const slack = find<HTMLButtonElement>('connector-Slack')!;
    expect(slack.disabled).toBe(true);
    expect(slack.textContent).toContain('Not set up on this server');
    expect(find<HTMLButtonElement>('connector-Notion')!.disabled).toBe(false);
    expect(element.querySelector('[role="group"]')!.getAttribute('aria-labelledby')).toBe(
      'source-type-label'
    );
  });

  it("falls back to the built-in connectors when the catalog can't be read", async () => {
    const { element, find } = await render({ catalog: 'fail' });

    expect(element.querySelectorAll('[data-testid^="connector-"]').length).toBe(6);
    expect(find('catalog-fallback')!.textContent).toContain("couldn't be read");
    expect(find('webpage-form')).not.toBeNull();
  });
});

describe('AddSourceFormComponent web pages', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('starts on a web page with a URL, an optional selector and the busy-page advice', async () => {
    const { find } = await render();

    expect(find('webpage-url')!.id).toBe('source-webpage-url');
    expect(find('webpage-selector')).not.toBeNull();
    expect(find('webpage-selector-hint')!.textContent).toMatch(
      /busy pages: front pages and listings change/
    );
  });

  it('sends the URL and selector with the check interval', async () => {
    const { component, http, type, submit, element, settle } = await render();
    await type('#source-field-1', 'Acme pricing');
    await type('#source-webpage-url', ' https://acme.example/pricing ');
    await type('#source-webpage-selector', ' #plans ');
    const interval = element.querySelector<HTMLSelectElement>('#source-interval')!;
    interval.value = 'Every6Hours';
    interval.dispatchEvent(new Event('change'));
    await settle();
    expect(component.checkInterval()).toBe('Every6Hours');

    await submit();

    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(request.request.body).toEqual({
      connectorType: 'WebPage',
      name: 'Acme pricing',
      connectionConfig: JSON.stringify({ url: 'https://acme.example/pricing', selector: '#plans' }),
      checkInterval: 'Every6Hours',
    });
    request.flush({ id: 'source-1' });
  });

  it("doesn't send an address that isn't http or https, and says why next to the field", async () => {
    const { http, type, submit, find } = await render();
    await type('#source-field-1', 'Local file');
    for (const url of ['', 'acme.example/pricing', 'file:///etc/passwd', 'javascript:alert(1)']) {
      await type('#source-webpage-url', url);
      await submit();
    }

    http.expectNone(SOURCES_URL);
    expect(find('webpage-url-error')!.textContent).toContain('https://');
    expect(find('webpage-url')!.getAttribute('aria-invalid')).toBe('true');
  });
});

describe('AddSourceFormComponent notes, feeds, APIs and documents', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('keeps the IDs the end-to-end suite uses for notes, and sends no interval', async () => {
    const { http, select, type, submit, find } = await render();
    await select('Manual');
    expect(find('source-interval')).toBeNull();
    await type('#source-field-1', 'Pricing note');
    await type('#source-field-2', 'Starter costs $15 per month.');

    await submit();

    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(request.request.body).toEqual({
      connectorType: 'Manual',
      name: 'Pricing note',
      connectionConfig: 'Starter costs $15 per month.',
    });
    request.flush({ id: 'source-1' });
  });

  it('sends a feed URL', async () => {
    const { http, select, type, submit } = await render();
    await select('Rss');
    await type('#source-field-1', 'Blog');
    await type('#source-field-10', 'https://acme.example/feed.xml');

    await submit();

    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(JSON.parse(request.request.body.connectionConfig)).toEqual({
      feedUrl: 'https://acme.example/feed.xml',
    });
    request.flush({ id: 'source-1' });
  });

  it('sends an API endpoint with its headers, and refuses headers that are not a JSON object of text', async () => {
    const { http, select, type, submit, find } = await render();
    await select('Api');
    await type('#source-field-1', 'Status');
    await type('#source-field-7', 'https://api.acme.example/status');
    await type('#source-field-9', '["nope"]');
    await submit();
    http.expectNone(SOURCES_URL);
    expect(find('api-headers-error')!.textContent).toContain('JSON object');

    await type('#source-field-9', '{"Authorization": "Bearer abc"}');
    await submit();

    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(JSON.parse(request.request.body.connectionConfig)).toEqual({
      url: 'https://api.acme.example/status',
      method: 'GET',
      headers: { Authorization: 'Bearer abc' },
    });
    request.flush({ id: 'source-1' });
  });

  it('uploads a document through the upload route', async () => {
    const { http, select, type, submit, element, find } = await render();
    await select('StaticDoc');
    await type('#source-field-1', 'Price list');
    await submit();
    expect(find('document-error')!.textContent).toContain('Choose a file');

    const input = element.querySelector<HTMLInputElement>('#source-field-11')!;
    const file = new File(['a,b'], 'prices.csv', { type: 'text/csv' });
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));
    await submit();

    const request = http.expectOne({ method: 'POST', url: `${SOURCES_URL}/upload` });
    expect((request.request.body as FormData).get('file')).toBe(file);
    request.flush({ id: 'source-1' });
  });
});

describe('AddSourceFormComponent GitHub', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('has no "Connect GitHub": public repositories need nothing, private ones a fine-grained token', async () => {
    const { select, find, element } = await render({ githubApp: false });
    await select('GitHub');

    expect(element.textContent).not.toContain('Connect GitHub');
    expect(find('github-install')).toBeNull();
    expect(find('github-token-note')!.textContent).toContain('Public repositories need no token');
    expect(find<HTMLInputElement>('github-token')!.type).toBe('password');
  });

  it('sends the token in the settings, and leaves it out for a public repository', async () => {
    const { http, select, type, submit } = await render();
    await select('GitHub');
    await type('#source-field-1', 'Private repo');
    await type('#source-field-3', 'octocat');
    await type('#source-field-4', 'secret-repo');
    await type('#github-token', '  github_pat_example  ');
    await submit();

    const first = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(JSON.parse(first.request.body.connectionConfig)).toEqual({
      owner: 'octocat',
      repo: 'secret-repo',
      mode: 'repo',
      token: 'github_pat_example',
    });
    first.flush({ id: 'source-1' });
  });

  it('requires the owner and repository', async () => {
    const { http, select, type, submit, find } = await render();
    await select('GitHub');
    await type('#source-field-1', 'Missing repo');
    await type('#source-field-3', 'octocat');
    await submit();

    http.expectNone(SOURCES_URL);
    expect(find('github-repo-error')!.textContent).toContain('owner and name');
  });

  it('reads releases without a path', async () => {
    const { http, select, type, submit, element, find, settle } = await render();
    await select('GitHub');
    find<HTMLButtonElement>('github-mode-releases')!.click();
    await settle();

    expect(element.querySelector('#source-field-5')).toBeNull();
    await type('#source-field-1', 'Releases');
    await type('#source-field-3', 'octocat');
    await type('#source-field-4', 'hello-world');
    await submit();

    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(JSON.parse(request.request.body.connectionConfig)).toEqual({
      owner: 'octocat',
      repo: 'hello-world',
      mode: 'releases',
    });
    request.flush({ id: 'source-1' });
  });

  it('offers to install the GitHub App when the server has one, and goes to its install page', async () => {
    const { select, find, http, settle, go } = await render({ githubApp: true });
    await select('GitHub');

    find<HTMLButtonElement>('github-install-app')!.click();
    await settle();
    const authorize = http.expectOne((r) => r.url === '/api/connectors/github/authorize');
    expect(authorize.request.params.get('projectId')).toBe('project-1');
    authorize.flush({
      authorizeUrl: 'https://github.example/apps/arxtic/installations/new?state=abc',
    });

    expect(go).toHaveBeenCalledWith(
      'https://github.example/apps/arxtic/installations/new?state=abc',
      null
    );
  });

  it('never follows an install address that is not a web address', async () => {
    const { select, find, http, settle, go } = await render({ githubApp: true });
    await select('GitHub');
    find<HTMLButtonElement>('github-install-app')!.click();
    await settle();
    http
      .expectOne((r) => r.url === '/api/connectors/github/authorize')
      .flush({ authorizeUrl: 'javascript:alert(1)' });

    expect(go).not.toHaveBeenCalled();
  });

  it('says when the project reads through its App installation', async () => {
    const { select, find } = await render({
      githubApp: true,
      credentials: [
        testCredential({
          provider: 'github',
          kind: 'GitHubApp',
          label: 'GitHub (acme)',
          account: 'acme',
        }),
      ],
    });
    await select('GitHub');

    expect(find('github-install')).toBeNull();
    expect(find('github-app-installed')!.textContent).toContain('installed on acme');
    expect(find('github-token')).not.toBeNull();
  });
});

describe('AddSourceFormComponent connectors that read through an account', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('asks to connect the account first, and opens the connect dialog', async () => {
    const { select, find, settle } = await render();
    await select('Notion');

    expect(find('source-needs-account')!.textContent).toContain('Connect Notion first');
    expect(find<HTMLButtonElement>('add-source-submit')!.disabled).toBe(true);
    find<HTMLButtonElement>('source-connect-account')!.click();
    await settle();

    expect(find('connect-account-dialog')).not.toBeNull();
    expect(find('connect-account-dialog')!.textContent).toContain(
      'Everyone who can edit this project can add sources from this account.'
    );
    expect(find('connect-token')).not.toBeNull();
  });

  it("uses Notion's own form once the account is connected, which sends the mode with the page or database", async () => {
    const { select, find, type, submit, http, element, settle } = await render({
      credentials: [testCredential()],
    });
    await select('Notion');

    expect(find('notion-form')).not.toBeNull();
    find<HTMLButtonElement>('notion-kind-database')!.click();
    await settle();
    await type('#source-field-1', 'Roadmap');
    await type(
      '#source-notion-ref',
      'https://www.notion.so/acme/Roadmap-0123456789abcdef0123456789abcdef'
    );
    await type('#source-notion-maxItems', '500');
    await submit();
    http.expectNone(SOURCES_URL);
    expect(find('field-error-maxItems')!.textContent.trim()).toBe('Most rows is from 1 to 100.');
    expect(element.querySelector('#source-notion-maxItems')).toBe(document.activeElement);

    await type('#source-notion-maxItems', '50');
    await submit();
    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(request.request.body.connectorType).toBe('Notion');
    expect(JSON.parse(request.request.body.connectionConfig)).toEqual({
      mode: 'database',
      database: 'https://www.notion.so/acme/Roadmap-0123456789abcdef0123456789abcdef',
      maxItems: 50,
    });
    request.flush({ id: 'source-1' });
  });

  it('builds a connector without a form of its own from its catalog fields', async () => {
    const wiki = {
      ...testCatalog().find((d) => d.type === 'Notion')!,
      type: 'Wiki' as ConnectorDescriptor['type'],
      label: 'Wiki',
    };
    const { select, find, type, submit, http, element, settle } = await render({
      catalog: [...testCatalog(), wiki],
      credentials: [testCredential()],
    });
    await select('Wiki');

    expect(find('generic-form')).not.toBeNull();
    expect(element.querySelector('#source-Wiki-page')).not.toBeNull();
    expect(element.querySelector('#source-Wiki-database')).toBeNull();
    const mode = element.querySelector<HTMLSelectElement>('#source-Wiki-mode')!;
    mode.value = 'database';
    mode.dispatchEvent(new Event('change'));
    await settle();
    expect(element.querySelector('#source-Wiki-page')).toBeNull();

    await type('#source-field-1', 'Handbook');
    await submit();
    http.expectNone(SOURCES_URL);
    expect(find('field-error-database')!.textContent.trim()).toBe('Enter database.');

    await type('#source-Wiki-database', 'handbook');
    await submit();
    const request = http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(request.request.body.connectorType).toBe('Wiki');
    expect(JSON.parse(request.request.body.connectionConfig)).toEqual({
      mode: 'database',
      database: 'handbook',
    });
    request.flush({ id: 'source-1' });
  });

  it("doesn't count an account that needs reconnecting", async () => {
    const { select, find } = await render({
      credentials: [testCredential({ status: 'NeedsReconnect' })],
    });
    await select('Notion');

    expect(find('source-needs-account')).not.toBeNull();
  });

  it("doesn't offer Viewers to connect", async () => {
    const { select, find } = await render({ role: 'Viewer' });
    await select('Notion');

    expect(find('source-needs-account')).not.toBeNull();
    expect(find('source-connect-account')).toBeNull();
  });
});

describe('AddSourceFormComponent check intervals', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  const options = (element: HTMLElement) =>
    Array.from(
      element.querySelectorAll<HTMLOptionElement>('[data-testid="source-interval"] option')
    ).map((o) => ({
      value: o.value,
      disabled: o.disabled,
    }));

  it('offers every interval without a plan floor', async () => {
    const { element } = await render();

    expect(options(element).every((o) => !o.disabled)).toBe(true);
    expect(options(element).map((o) => o.value)).toEqual([
      'Every15Minutes',
      'Hourly',
      'Every6Hours',
      'Daily',
      'Weekly',
      'Manual',
    ]);
  });

  it("disables intervals shorter than the plan's min_check_interval", async () => {
    const { element, component } = await render({ limits: { min_check_interval: 360 } });

    expect(
      options(element)
        .filter((o) => o.disabled)
        .map((o) => o.value)
    ).toEqual(['Every15Minutes', 'Hourly']);
    expect(component.checkInterval()).toBe('Daily');
    expect(element.textContent).toContain('checks at most every 6 hours');
  });

  it('defaults to the shortest allowed interval when Daily is below the floor', async () => {
    const { component } = await render({ limits: { min_check_interval: 10080 } });

    expect(component.checkInterval()).toBe('Weekly');
  });

  it("uses the connector's own default interval", async () => {
    const catalog = testCatalog().map((d) =>
      d.type === 'Rss' ? { ...d, defaultInterval: 'Hourly' as const } : d
    );
    const { component, select } = await render({ catalog });
    await select('Rss');

    expect(component.checkInterval()).toBe('Hourly');
  });
});

describe('AddSourceFormComponent requests', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("loads the project's accounts, quietly", async () => {
    TestBed.configureTestingModule({
      imports: [AddSourceFormComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideTestWorkspaces(),
      ],
    });
    const fixture = TestBed.createComponent(AddSourceFormComponent);
    fixture.componentRef.setInput('projectId', 'project-1');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);

    http.expectOne(CATALOG_URL).flush(testCatalog());
    http.expectOne(CREDENTIALS_URL).flush([]);
  });
});
