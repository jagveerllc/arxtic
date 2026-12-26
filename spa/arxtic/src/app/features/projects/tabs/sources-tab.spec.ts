import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import {
  SOURCES_URL,
  flushSourcesSetup,
  testCredential,
  testHook,
} from '@/features/sources/testing';
import type { ProjectCredential } from '@/api/sources';
import { testSource } from '../testing';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import type { Source } from '@/api/types';
import { SourcesTabComponent } from './sources-tab';

async function render(
  sources: Source[] = [testSource()],
  {
    role = 'Member' as WorkspaceRole,
    limits = {} as Record<string, number | null>,
    credentials = [] as ProjectCredential[],
    hooks = true,
  } = {}
) {
  TestBed.configureTestingModule({
    imports: [SourcesTabComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings({ hooks }),
      provideTestWorkspaces([
        testWorkspace({
          role,
          entitlements: { tier: 'self-hosted', features: ['ai'], limits, included: true },
        }),
      ]),
    ],
  });
  const fixture = TestBed.createComponent(SourcesTabComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.detectChanges();
  await fixture.whenStable();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne({ method: 'GET', url: SOURCES_URL }).flush(sources);
  flushSourcesSetup(http, { credentials });
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  return {
    fixture,
    element,
    http,
    settle,
    find: <T extends Element = HTMLElement>(testId: string) =>
      element.querySelector<T>(`[data-testid="${testId}"]`),
    interval: () => element.querySelector<HTMLSelectElement>('[data-testid="source-interval"]'),
  };
}

describe('SourcesTabComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("never shows one project's sources under another after the page moves", async () => {
    const view = await render([testSource()]);
    const rows = () =>
      [...view.element.querySelectorAll('[data-testid="source-row"]')].map(
        (r) => r.textContent ?? ''
      );
    const sourcesOf = (project: string) => `/api/workspaces/acme/projects/${project}/sources`;
    expect(rows().length).toBe(1);

    view.fixture.componentRef.setInput('projectId', 'project-2');
    await view.settle();
    // Project 1's sources are gone at once, before project 2's arrive.
    expect(rows()).toEqual([]);
    const second = view.http.expectOne({ method: 'GET', url: sourcesOf('project-2') });

    view.fixture.componentRef.setInput('projectId', 'project-3');
    await view.settle();
    view.http
      .expectOne({ method: 'GET', url: sourcesOf('project-3') })
      .flush([testSource({ id: 'source-3', projectId: 'project-3', name: 'Globex changelog' })]);
    // Project 2's answer arrives last: it's dropped.
    second.flush([testSource({ id: 'source-2', projectId: 'project-2', name: 'Initech status' })]);
    for (const request of view.http.match(
      (r) => r.method === 'GET' && /\/credentials$/.test(r.url)
    ))
      request.flush([]);
    await view.settle();

    expect(rows().length).toBe(1);
    expect(rows()[0]).toContain('Globex changelog');
  });

  it('offers to try again when the sources could not be read, instead of saying there are none', async () => {
    const view = await render([]);
    expect(view.element.textContent).toContain('No sources yet');
    view.fixture.componentRef.setInput('projectId', 'project-2');
    await view.settle();
    const list = () =>
      view.http.expectOne({
        method: 'GET',
        url: '/api/workspaces/acme/projects/project-2/sources',
      });
    list().flush(null, { status: 500, statusText: 'Server Error' });
    for (const request of view.http.match(
      (r) => r.method === 'GET' && /\/credentials$/.test(r.url)
    ))
      request.flush([]);
    await view.settle();
    expect(view.element.textContent).not.toContain('No sources yet');

    view.find('sources-error')!.querySelector('button')!.click();
    list().flush([testSource({ projectId: 'project-2' })]);
    await view.settle();
    expect(view.find('sources-error')).toBeNull();
    expect(view.element.querySelectorAll('[data-testid="source-row"]').length).toBe(1);
  });

  it('shows what each source reads, its health and when it last changed', async () => {
    const view = await render([
      testSource({ lastChangedAt: new Date(Date.now() - 2 * 3600_000).toISOString() }),
    ]);

    const row = view.element.querySelector('[data-testid="source-row"]')!;
    expect(row.textContent).toContain('Acme pricing');
    expect(row.textContent).toContain('Web page');
    expect(row.textContent).toContain('https://acme.example/pricing');
    expect(row.textContent).toContain('Healthy');
    expect(row.textContent).toContain('Changed 2 hours ago');
    expect(view.interval()!.value).toBe('Daily');
  });

  it('saves a new check interval, sending the settings back as they came', async () => {
    const source = testSource();
    const view = await render([source]);

    view.interval()!.value = 'Every6Hours';
    view.interval()!.dispatchEvent(new Event('change'));
    await view.settle();

    const request = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(request.request.body).toEqual({
      name: 'Acme pricing',
      connectionConfig: source.connectionConfig,
      checkInterval: 'Every6Hours',
    });
    request.flush({ ...source, checkInterval: 'Every6Hours' });
    await view.settle();
    expect(view.interval()!.value).toBe('Every6Hours');
  });

  it('goes back to the saved interval when the server refuses one below its floor', async () => {
    const view = await render();

    view.interval()!.value = 'Every15Minutes';
    view.interval()!.dispatchEvent(new Event('change'));
    await view.settle();
    view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` }).flush(
      {
        type: 'check-interval-too-short',
        detail: 'This workspace checks sources at most every hour.',
      },
      { status: 422, statusText: 'Unprocessable Entity' }
    );
    await view.settle();

    expect(view.interval()!.value).toBe('Daily');
    expect(view.interval()!.disabled).toBe(false);
  });

  it("disables intervals below the plan's floor", async () => {
    const view = await render([testSource()], { limits: { min_check_interval: 60 } });

    const disabled = Array.from(view.interval()!.options)
      .filter((o) => o.disabled)
      .map((o) => o.value);
    expect(disabled).toEqual(['Every15Minutes']);
  });

  it('has no interval for notes, which change only when edited', async () => {
    const view = await render([testSource({ connectorType: 'Manual', connectionConfig: 'text' })]);

    expect(view.interval()).toBeNull();
    expect(view.element.textContent).toContain('Notes');
  });

  it('shows Viewers the interval as text, with nothing to change', async () => {
    const view = await render([testSource({ checkInterval: 'Weekly' })], { role: 'Viewer' });

    expect(view.interval()).toBeNull();
    expect(view.element.querySelector('[data-testid="add-source"]')).toBeNull();
    expect(view.element.querySelector('[aria-label="Delete source"]')).toBeNull();
    expect(view.element.textContent).toContain('Checked every week');
  });

  it('names the live sections that read a source before it deletes it', async () => {
    const view = await render();
    const one = { method: 'GET', url: `${SOURCES_URL}/source-1` };
    const place = (section: string) => ({
      document: { id: 'd', title: 'Competitor brief', projectId: 'project-1' },
      section: { id: section, title: section },
    });
    const ask = async (readBy: Source['readBy']) => {
      view.element.querySelector<HTMLButtonElement>('[aria-label="Delete source"]')!.click();
      view.http.expectOne(one).flush(testSource({ readBy }));
      await view.settle();
      return document.querySelector('[role="alertdialog"], [role="dialog"]')!.textContent!;
    };

    expect(await ask([])).not.toContain('live sections');
    expect(await ask([place('Prices'), place('News')])).toContain(
      'need another source: Prices (Competitor brief), News (Competitor brief).'
    );
  });

  it("lists the project's connected accounts above its sources", async () => {
    const view = await render([testSource()], { credentials: [testCredential()] });

    const accounts = view.find('connected-accounts')!;
    expect(accounts.textContent).toContain('Notion (Acme)');
    expect(accounts.textContent!.replace(/\s+/g, ' ')).toContain(
      'Connected by Ada Lovelace 2 days ago'
    );
    expect(
      accounts.compareDocumentPosition(view.find('sources')!) & Node.DOCUMENT_POSITION_FOLLOWING
    ).toBeTruthy();
  });

  it("shows a source's hook, and opens its settings on the Hook tab", async () => {
    const view = await render([
      testSource({
        hook: {
          enabled: true,
          mode: 'Token',
          lastReceivedAt: new Date(Date.now() - 3 * 60_000).toISOString(),
        },
      }),
    ]);

    const line = view.find<HTMLButtonElement>('source-hook')!;
    expect(line.textContent).toContain('Hook on · last request 3 minutes ago');
    line.click();
    await view.settle();
    view.http.expectOne(`${SOURCES_URL}/source-1/hook`).flush(testHook());
    await view.settle();

    expect(view.find('source-settings')).not.toBeNull();
    expect(view.find('source-tab-hook')!.getAttribute('aria-selected')).toBe('true');
    expect(view.find('hook-on')).not.toBeNull();
  });

  it('edits a source and shows the saved name in the list', async () => {
    const source = testSource();
    const view = await render([source]);

    view.find<HTMLButtonElement>('source-edit')!.click();
    await view.settle();
    const name = view.find<HTMLInputElement>('source-settings-name')!;
    name.value = 'Acme plans';
    name.dispatchEvent(new Event('input'));
    await view.settle();
    view.find<HTMLButtonElement>('source-settings-save')!.click();
    await view.settle();

    const request = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(request.request.body.name).toBe('Acme plans');
    request.flush({ ...source, name: 'Acme plans' });
    await view.settle();
    expect(view.find('source-settings')).toBeNull();
    expect(view.find('source-row')!.textContent).toContain('Acme plans');
  });

  it("shows Viewers a hook's state without a way into its settings", async () => {
    const view = await render(
      [testSource({ hook: { enabled: false, mode: 'Token', lastReceivedAt: null } })],
      {
        role: 'Viewer',
      }
    );

    expect(view.find('source-hook')!.tagName).toBe('SPAN');
    expect(view.find('source-hook')!.textContent).toContain('Hook off');
    expect(view.find('source-edit')).toBeNull();
  });

  it("shows an inbound email source's address and opens its settings once it is added", async () => {
    const view = await render([]);
    const source = testSource({
      id: 'source-9',
      connectorType: 'InboundEmail',
      name: 'Support inbox',
      connectionConfig: JSON.stringify({ attachments: true }),
      inboundAddress: 'arxtic+k3j9x2m4@in.example.org',
    });

    view.fixture.componentInstance.onSourceCreated(source);
    await view.settle();

    expect(view.find('source-row')!.textContent).toContain('arxtic+k3j9x2m4@in.example.org');
    expect(view.find<HTMLInputElement>('inbound-address-value')!.value).toBe(
      'arxtic+k3j9x2m4@in.example.org'
    );

    view.find<HTMLButtonElement>('inbound-rotate')!.click();
    await view.settle();
    view.element.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click();
    await view.settle();
    view.http
      .expectOne(`${SOURCES_URL}/source-9/inbound-address/rotate`)
      .flush({ inboundAddress: 'arxtic+new@in.example.org' });
    await view.settle();
    expect(view.find('source-row')!.textContent).toContain('arxtic+new@in.example.org');
  });
});
