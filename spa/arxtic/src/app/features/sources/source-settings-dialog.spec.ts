import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { ToastService } from '@jagveerllc/platform/ui';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testSource } from '@/features/projects/testing';
import type { Source } from '@/api/types';
import { SOURCES_URL, flushSourcesSetup, testHook } from './testing';
import { SourceSettingsDialogComponent, type SourceSettingsTab } from './source-settings-dialog';

const GITHUB = testSource({
  connectorType: 'GitHub',
  name: 'App repo',
  connectionConfig: JSON.stringify({ owner: 'acme', repo: 'app', mode: 'repo', paths: ['docs'] }),
  hasToken: true,
});

async function render(
  source: Source,
  { tab = 'settings' as SourceSettingsTab, hooks = true } = {}
) {
  TestBed.configureTestingModule({
    imports: [SourceSettingsDialogComponent],
    providers: [
      provideRouter([]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings({ hooks }),
      provideTestWorkspaces(),
    ],
  });
  const fixture = TestBed.createComponent(SourceSettingsDialogComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.componentRef.setInput('source', source);
  fixture.componentRef.setInput('initialTab', tab);
  const saved: Source[] = [];
  let closed = 0;
  fixture.componentInstance.saved.subscribe((s) => saved.push(s));
  fixture.componentInstance.closed.subscribe(() => closed++);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  flushSourcesSetup(http);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  flushSourcesSetup(http);
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const type = async (selector: string, value: string) => {
    const input = element.querySelector<HTMLInputElement | HTMLTextAreaElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await settle();
  };
  const save = async () => {
    find<HTMLButtonElement>('source-settings-save')!.click();
    await settle();
  };
  return {
    fixture,
    element,
    http,
    settle,
    find,
    type,
    save,
    saved,
    closed: () => closed,
    toasts: () => TestBed.inject(ToastService).toasts(),
  };
}

describe('SourceSettingsDialogComponent settings', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("opens on the source's settings, with its saved token kept unless it's typed again", async () => {
    const view = await render(GITHUB);

    expect(view.find<HTMLInputElement>('source-settings-name')!.value).toBe('App repo');
    expect(view.element.querySelector<HTMLInputElement>('#edit-source-field-3')!.value).toBe(
      'acme'
    );
    expect(view.element.querySelector<HTMLInputElement>('#edit-source-field-4')!.value).toBe('app');
    expect(view.find<HTMLInputElement>('github-token')!.placeholder).toBe(
      'Saved. Leave empty to keep it.'
    );
    await view.type('#edit-source-field-6', 'main');
    await view.save();

    const request = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(request.request.body.name).toBe('App repo');
    // The settings it doesn't edit (paths) stay; the token is left out, so the stored one is kept.
    expect(JSON.parse(request.request.body.connectionConfig)).toEqual({
      paths: ['docs'],
      owner: 'acme',
      repo: 'app',
      mode: 'repo',
      branch: 'main',
    });
    expect(request.request.body).not.toHaveProperty('checkInterval');
    request.flush({ ...GITHUB, connectionConfig: request.request.body.connectionConfig });
    await view.settle();
    expect(view.saved.length).toBe(1);
  });

  it('removes the saved token when asked', async () => {
    const view = await render(GITHUB);
    const remove = view.find<HTMLInputElement>('github-token-remove')!;
    remove.checked = true;
    remove.dispatchEvent(new Event('change'));
    await view.settle();
    await view.save();

    const request = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(JSON.parse(request.request.body.connectionConfig).token).toBe('');
    request.flush(GITHUB);
  });

  it('asks for the token again when the source now reads another repository (400 secret-required)', async () => {
    const view = await render(GITHUB);
    await view.type('#edit-source-field-4', 'other-app');
    await view.save();

    view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` }).flush(
      {
        type: 'secret-required',
        detail: 'The source now points somewhere else, so its saved token must be entered again.',
        keys: ['token'],
      },
      { status: 400, statusText: 'Bad Request' }
    );
    await view.settle();

    expect(view.find('source-settings')).not.toBeNull();
    expect(view.saved).toEqual([]);
    expect(view.find('github-token-needed')!.textContent).toContain('enter its token again');
    expect(view.find('github-token')!.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(view.find('github-token'));
    expect(view.element.querySelector<HTMLInputElement>('#edit-source-field-4')!.value).toBe(
      'other-app'
    );
    // The interceptor's toast is the only one.
    expect(view.toasts().length).toBe(1);

    // Saving without the token or "remove" is stopped here.
    await view.save();
    view.http.expectNone(`${SOURCES_URL}/source-1`);

    await view.type('#edit-github-token', 'github_pat_new');
    await view.save();
    const retry = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(JSON.parse(retry.request.body.connectionConfig)).toMatchObject({
      repo: 'other-app',
      token: 'github_pat_new',
    });
    retry.flush(GITHUB);
  });

  it("asks for an API source's saved headers again, by name", async () => {
    const api = testSource({
      connectorType: 'Api',
      connectionConfig: JSON.stringify({
        url: 'https://api.acme.example/v1',
        method: 'GET',
        headers: {},
      }),
      hasToken: true,
    });
    const view = await render(api);
    expect(view.find('api-headers-saved')!.textContent).toContain('Saved headers are kept');
    await view.type('#edit-source-field-7', 'https://api.other.example/v1');
    await view.save();
    const first = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    // With saved headers, the object is always sent, so the server names each header it can't keep.
    expect(JSON.parse(first.request.body.connectionConfig).headers).toEqual({});
    first.flush(
      { type: 'secret-required', keys: ['Authorization'] },
      { status: 400, statusText: 'Bad Request' }
    );
    await view.settle();

    expect(view.find('api-headers-needed')!.textContent).toContain('enter Authorization again');
    const remove = view.find<HTMLInputElement>('api-headers-remove')!;
    remove.checked = true;
    remove.dispatchEvent(new Event('change'));
    await view.settle();
    await view.save();

    const retry = view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(JSON.parse(retry.request.body.connectionConfig).headers).toEqual({ Authorization: '' });
    retry.flush(api);
  });

  it('says what stands for a saved key in the address, until a new one is typed', async () => {
    const view = await render(
      testSource({
        connectorType: 'Rss',
        connectionConfig: JSON.stringify({ feedUrl: 'https://blog.acme.example/feed?token=***' }),
      })
    );
    expect(view.find('saved-key')!.textContent).toContain('saved and hidden');
    await view.type('#edit-source-field-10', 'https://blog.acme.example/feed?token=new');
    expect(view.find('saved-key')).toBeNull();
  });

  it('says which secrets to enter again when the form has no field for them', async () => {
    const view = await render(testSource());
    await view.type('#edit-source-webpage-url', 'https://other.example/pricing');
    await view.save();
    view.http
      .expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` })
      .flush(
        { type: 'secret-required', keys: ['password'] },
        { status: 400, statusText: 'Bad Request' }
      );
    await view.settle();

    expect(view.find('source-settings-problem')!.textContent).toContain(
      'Enter this again, or leave it empty to remove it: password.'
    );
  });

  it('keeps the dialog and what was typed when the server refuses the settings (400 invalid-config)', async () => {
    const view = await render(testSource());
    await view.type('#edit-source-webpage-selector', 'main:has(.x)');
    await view.save();

    view.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` }).flush(
      {
        type: 'invalid-config',
        detail: 'The CSS selector uses :has, which Arxtic does not support.',
      },
      { status: 400, statusText: 'Bad Request' }
    );
    await view.settle();

    const problem = view.find('source-settings-problem')!;
    expect(problem.getAttribute('role')).toBe('alert');
    expect(problem.textContent).toContain(
      'These settings were refused: The CSS selector uses :has'
    );
    expect(
      view.element.querySelector<HTMLInputElement>('#edit-source-webpage-selector')!.value
    ).toBe('main:has(.x)');
    expect(view.saved).toEqual([]);
    expect(view.toasts().length).toBe(1);
  });

  it("changes a note's text, and only the name of an uploaded document", async () => {
    const note = await render(
      testSource({ connectorType: 'Manual', connectionConfig: 'Old text' })
    );
    expect(note.element.querySelector<HTMLTextAreaElement>('#edit-source-field-2')!.value).toBe(
      'Old text'
    );
    await note.type('#edit-source-field-2', 'New text');
    await note.save();
    const request = note.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(request.request.body.connectionConfig).toBe('New text');
    request.flush(testSource());
    TestBed.resetTestingModule();

    const doc = testSource({
      connectorType: 'StaticDoc',
      connectionConfig: JSON.stringify({ fileName: 'prices.pdf' }),
    });
    const upload = await render(doc);
    expect(upload.find('document-form')!.textContent).toContain('prices.pdf');
    await upload.type('#edit-source-name', 'Price list');
    await upload.save();
    const update = upload.http.expectOne({ method: 'PUT', url: `${SOURCES_URL}/source-1` });
    expect(update.request.body).toEqual({
      name: 'Price list',
      connectionConfig: doc.connectionConfig,
    });
    update.flush(doc);
  });
});

describe('SourceSettingsDialogComponent tabs', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('has Settings and Hook tabs that the arrow keys move between', async () => {
    const view = await render(testSource());

    const tablist = view.element.querySelector('[role="tablist"]')!;
    const tabs = Array.from(tablist.querySelectorAll<HTMLButtonElement>('[role="tab"]'));
    expect(
      tabs.map((t) => [t.textContent!.trim(), t.getAttribute('aria-selected'), t.tabIndex])
    ).toEqual([
      ['Settings', 'true', 0],
      ['Hook', 'false', -1],
    ]);
    expect(
      view.element.querySelector('#source-panel-settings')!.getAttribute('aria-labelledby')
    ).toBe('source-tab-settings');

    tabs[0].focus();
    tabs[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    await view.settle();
    view.http.expectOne(`${SOURCES_URL}/source-1/hook`).flush(testHook());
    await view.settle();

    expect(view.find('source-tab-hook')!.getAttribute('aria-selected')).toBe('true');
    expect(document.activeElement).toBe(view.find('source-tab-hook'));
    expect(view.find('hook-panel')).not.toBeNull();
  });

  it("has no Hook tab for notes, or when this server's hooks are off", async () => {
    const note = await render(testSource({ connectorType: 'Manual', connectionConfig: 'text' }), {
      tab: 'hook',
    });
    expect(note.element.querySelector('[role="tablist"]')).toBeNull();
    expect(note.find('hook-panel')).toBeNull();
    TestBed.resetTestingModule();

    const off = await render(testSource(), { tab: 'hook', hooks: false });
    expect(off.element.querySelector('[role="tablist"]')).toBeNull();
    expect(off.find('webpage-form')).not.toBeNull();
  });

  it("closes on Escape, but not while the hook panel's confirmation is open", async () => {
    const view = await render(testSource(), { tab: 'hook' });
    view.http.expectOne(`${SOURCES_URL}/source-1/hook`).flush(testHook());
    await view.settle();

    view.find<HTMLButtonElement>('hook-rotate')!.click();
    await view.settle();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.closed()).toBe(0);
    expect(view.element.querySelector('[role="alertdialog"]')).toBeNull();

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.closed()).toBe(1);
  });
});

describe('SourceSettingsDialogComponent inbound email', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  const inbound = () =>
    testSource({
      connectorType: 'InboundEmail',
      name: 'Support inbox',
      connectionConfig: JSON.stringify({ attachments: true }),
      inboundAddress: 'arxtic+k3j9x2m4@in.example.org',
    });

  it('shows the address with Copy, and rotates it after a confirmation', async () => {
    const view = await render(inbound());
    const addresses: string[] = [];
    view.fixture.componentInstance.inboundAddressChanged.subscribe((a) => addresses.push(a));

    expect(view.find<HTMLInputElement>('inbound-address-value')!.value).toBe(
      'arxtic+k3j9x2m4@in.example.org'
    );
    expect(view.find('inbound-address-copy')).not.toBeNull();
    expect(view.element.querySelector('[role="tablist"]')).toBeNull();

    view.find<HTMLButtonElement>('inbound-rotate')!.click();
    await view.settle();
    expect(view.element.querySelector('[role="alertdialog"]')!.textContent).toContain(
      'stops reaching this source at once'
    );
    // Escape closes the confirmation only.
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.closed()).toBe(0);
    expect(view.element.querySelector('[role="alertdialog"]')).toBeNull();

    view.find<HTMLButtonElement>('inbound-rotate')!.click();
    await view.settle();
    view.element.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${SOURCES_URL}/source-1/inbound-address/rotate` })
      .flush({ inboundAddress: 'arxtic+p7q2w8z1@in.example.org' });
    await view.settle();

    expect(view.find<HTMLInputElement>('inbound-address-value')!.value).toBe(
      'arxtic+p7q2w8z1@in.example.org'
    );
    expect(addresses).toEqual(['arxtic+p7q2w8z1@in.example.org']);
    expect(view.toasts().map((t) => t.message)).toEqual([
      'New address made. The old one no longer works.',
    ]);
  });

  it('keeps the address when the rotation fails', async () => {
    const view = await render(inbound());
    view.find<HTMLButtonElement>('inbound-rotate')!.click();
    await view.settle();
    view.element.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click();
    await view.settle();
    view.http
      .expectOne(`${SOURCES_URL}/source-1/inbound-address/rotate`)
      .flush(
        { type: 'forbidden', detail: 'Only editors can rotate it.' },
        { status: 403, statusText: 'Forbidden' }
      );
    await view.settle();

    expect(view.find<HTMLInputElement>('inbound-address-value')!.value).toBe(
      'arxtic+k3j9x2m4@in.example.org'
    );
    expect(view.element.querySelector('[role="alertdialog"]')).toBeNull();
  });
});
