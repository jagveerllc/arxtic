import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { ToastService } from '@jagveerllc/platform/ui';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testSource } from '@/features/projects/testing';
import type { ConnectorDescriptor, ProjectCredential } from '@/api/sources';
import type { SourceHookSummary } from '@/api/types';
import { ProjectCredentialsStore } from '../accounts/credentials.store';
import { SOURCES_URL, testCredential, testDescriptor, testHook } from '../testing';
import { HookPanelComponent } from './hook-panel';

const HOOK_URL = `${SOURCES_URL}/source-1/hook`;

async function render({
  descriptor = testDescriptor({ type: 'WebPage' }) as ConnectorDescriptor,
  hook = testHook() as ReturnType<typeof testHook> | 404 | 403,
  credentials = [] as ProjectCredential[],
} = {}) {
  TestBed.configureTestingModule({
    imports: [HookPanelComponent],
    providers: [
      provideRouter([]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  if (credentials.length) {
    const store = TestBed.inject(ProjectCredentialsStore);
    store.load('project-1');
    http.expectOne(`/api/workspaces/acme/projects/project-1/credentials`).flush(credentials);
  }
  const fixture = TestBed.createComponent(HookPanelComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.componentRef.setInput('source', testSource({ connectorType: descriptor.type }));
  fixture.componentRef.setInput('descriptor', descriptor);
  const changes: (SourceHookSummary | null)[] = [];
  fixture.componentInstance.changed.subscribe((change) => changes.push(change));
  fixture.detectChanges();
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const request = http.expectOne({ method: 'GET', url: HOOK_URL });
  if (hook === 404) request.flush(null, { status: 404, statusText: 'Not Found' });
  else if (hook === 403) request.flush(null, { status: 403, statusText: 'Forbidden' });
  else request.flush(hook);
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const click = async (testId: string) => {
    find<HTMLButtonElement>(testId)!.click();
    await settle();
  };
  return {
    fixture,
    element,
    http,
    settle,
    find,
    click,
    changes,
    toasts: () => TestBed.inject(ToastService).toasts(),
  };
}

describe('HookPanelComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("offers to turn a hook on when the source has none, without saying anything's wrong", async () => {
    const view = await render({ hook: 404 });

    expect(view.find('hook-off')).not.toBeNull();
    expect(view.find('hook-mode')).toBeNull();
    expect(view.toasts()).toEqual([]);
    await view.click('hook-create');

    const request = view.http.expectOne({ method: 'PUT', url: HOOK_URL });
    expect(request.request.body).toEqual({ mode: 'Token', enabled: true });
    request.flush(testHook());
    await view.settle();
    expect(view.find('hook-on')).not.toBeNull();
    expect(view.changes).toEqual([{ enabled: true, mode: 'Token', lastReceivedAt: null }]);
  });

  it('shows the URL and the secret, hidden until shown, each with a copy button', async () => {
    const view = await render();

    const url = view.find<HTMLInputElement>('hook-url-value')!;
    expect(url.value).toBe('https://arxtic.example/api/hooks/s/AbCdEfGhIjKlMnOpQrStUv');
    expect(url.readOnly).toBe(true);
    const secret = view.find<HTMLInputElement>('hook-secret-value')!;
    expect(secret.type).toBe('password');
    expect(secret.value).toBe('s3cr3t-hook-secret');
    await view.click('hook-secret-show');
    expect(secret.type).toBe('text');
    expect(view.find('hook-url-token-value')).not.toBeNull();
    expect(view.find('hook-instructions')!.textContent).toContain('Authorization: Bearer');
  });

  it('turns the hook off and on again', async () => {
    const view = await render();

    const box = view.find<HTMLInputElement>('hook-enabled')!;
    expect(box.getAttribute('role')).toBe('switch');
    box.checked = false;
    box.dispatchEvent(new Event('change'));
    await view.settle();
    const request = view.http.expectOne({ method: 'PUT', url: HOOK_URL });
    expect(request.request.body).toEqual({ mode: 'Token', enabled: false });
    request.flush(testHook({ enabled: false }));
    await view.settle();

    expect(view.element.textContent).toContain('Off: requests are refused');
    expect(view.changes).toEqual([{ enabled: false, mode: 'Token', lastReceivedAt: null }]);
  });

  it('rotates after a confirmation that says the old URL stops at once', async () => {
    const view = await render();

    await view.click('hook-rotate');
    const confirm = view.element.querySelector('[role="alertdialog"]')!;
    expect(confirm.textContent).toContain('stop working at once');
    expect(view.fixture.componentInstance.confirming()).toBe('rotate');
    await view.click('confirm');

    view.http
      .expectOne({ method: 'POST', url: `${HOOK_URL}/rotate` })
      .flush(
        testHook({ url: 'https://arxtic.example/api/hooks/s/NewHookId', secret: 'new-secret' })
      );
    await view.settle();
    expect(view.find<HTMLInputElement>('hook-url-value')!.value).toBe(
      'https://arxtic.example/api/hooks/s/NewHookId'
    );
    expect(view.element.querySelector('[role="alertdialog"]')).toBeNull();
  });

  it("doesn't rotate when the confirmation is cancelled", async () => {
    const view = await render();

    await view.click('hook-rotate');
    view.element.querySelector<HTMLButtonElement>('[role="alertdialog"] .btn-ghost')!.click();
    await view.settle();

    view.http.expectNone(`${HOOK_URL}/rotate`);
    expect(view.element.querySelector('[role="alertdialog"]')).toBeNull();
  });

  it('removes the hook after a confirmation', async () => {
    const view = await render();

    await view.click('hook-delete');
    await view.click('confirm');
    view.http
      .expectOne({ method: 'DELETE', url: HOOK_URL })
      .flush(null, { status: 204, statusText: 'No Content' });
    await view.settle();

    expect(view.find('hook-off')).not.toBeNull();
    expect(view.changes).toEqual([null]);
  });

  it("offers GitHub's signature for a GitHub source, with GitHub's instructions", async () => {
    const descriptor = testDescriptor({
      type: 'GitHub',
      hookModes: ['GitHub'],
      credentialProvider: 'github',
      appHook: true,
    });
    const view = await render({ descriptor, hook: 404 });

    const mode = view.find<HTMLSelectElement>('hook-mode')!;
    expect(Array.from(mode.options).map((o) => o.value)).toEqual(['Token', 'GitHub']);
    expect(mode.value).toBe('GitHub');
    expect(view.find('hook-app-note')).toBeNull();
    await view.click('hook-create');

    view.http
      .expectOne({ method: 'PUT', url: HOOK_URL })
      .flush(testHook({ mode: 'GitHub', urlWithToken: null, instructions: 'github' }));
    await view.settle();
    expect(view.find('hook-url-token-value')).toBeNull();
    expect(view.find('hook-instructions')!.textContent).toContain('Settings → Webhooks');
  });

  it('says when the GitHub App already brings pushes', async () => {
    const descriptor = testDescriptor({
      type: 'GitHub',
      hookModes: ['GitHub'],
      credentialProvider: 'github',
      appHook: true,
    });
    const view = await render({
      descriptor,
      hook: 404,
      credentials: [
        testCredential({
          provider: 'github',
          kind: 'GitHubApp',
          label: 'GitHub (acme)',
          account: 'acme',
        }),
      ],
    });

    const note = view.find('hook-app-note')!.textContent!;
    expect(note).toContain(
      'Pushes to the repositories the GitHub App on acme can see already bring checks'
    );
    expect(note).toContain('use a hook of the source’s own');
    expect(note).not.toContain('needs no hook');
  });

  it("says a Slack source's events come through the app only for that app's token, and offers a Token hook", async () => {
    const descriptor = testDescriptor({
      type: 'Slack',
      credentialProvider: 'slack',
      appHook: true,
    });
    const view = await render({
      descriptor,
      hook: 404,
      credentials: [testCredential({ provider: 'slack', label: 'Slack (acme)', account: 'acme' })],
    });

    const note = view.find('hook-app-note')!.textContent!;
    expect(note).toContain('When this project’s Slack token comes from this server’s Slack app');
    expect(note).toContain('a #name channel once a check has found it');
    expect(note).toContain('use a Token hook instead');
    expect(view.find('hook-create')).not.toBeNull();
  });

  it("needs Linear's signing secret for Linear's signature", async () => {
    const descriptor = testDescriptor({ type: 'Linear', hookModes: ['Linear'] });
    const view = await render({ descriptor, hook: 404 });

    const mode = view.find<HTMLSelectElement>('hook-mode')!;
    mode.value = 'Linear';
    mode.dispatchEvent(new Event('change'));
    await view.settle();
    await view.click('hook-create');
    view.http.expectNone({ method: 'PUT', url: HOOK_URL });
    expect(view.element.textContent).toContain("Paste Linear's signing secret.");

    const secret = view.find<HTMLInputElement>('hook-provider-secret')!;
    secret.value = 'lin_wh_secret';
    secret.dispatchEvent(new Event('input'));
    await view.settle();
    await view.click('hook-create');

    const request = view.http.expectOne({ method: 'PUT', url: HOOK_URL });
    expect(request.request.body).toEqual({
      mode: 'Linear',
      enabled: true,
      providerSecret: 'lin_wh_secret',
    });
    request.flush(
      testHook({ mode: 'Linear', secret: null, urlWithToken: null, instructions: 'linear' })
    );
    await view.settle();
    expect(view.find('hook-secret-value')).toBeNull();
  });

  it("keeps Linear's stored secret when the hook is switched off, and replaces it when a new one is pasted", async () => {
    const descriptor = testDescriptor({ type: 'Linear', hookModes: ['Linear'] });
    const view = await render({
      descriptor,
      hook: testHook({ mode: 'Linear', secret: null, urlWithToken: null, instructions: 'linear' }),
    });
    const secret = view.find<HTMLInputElement>('hook-provider-secret')!;
    expect(secret.placeholder).toBe('Saved. Paste a new one to replace it.');

    const box = view.find<HTMLInputElement>('hook-enabled')!;
    box.checked = false;
    box.dispatchEvent(new Event('change'));
    await view.settle();
    const off = view.http.expectOne({ method: 'PUT', url: HOOK_URL });
    expect(off.request.body).toEqual({ mode: 'Linear', enabled: false });
    off.flush(
      testHook({
        mode: 'Linear',
        enabled: false,
        secret: null,
        urlWithToken: null,
        instructions: 'linear',
      })
    );
    await view.settle();

    secret.value = 'lin_wh_new';
    secret.dispatchEvent(new Event('input'));
    await view.settle();
    expect(view.find('hook-save-mode')!.textContent).toContain('Save the new secret');
    await view.click('hook-save-mode');
    const replaced = view.http.expectOne({ method: 'PUT', url: HOOK_URL });
    expect(replaced.request.body).toEqual({
      mode: 'Linear',
      enabled: false,
      providerSecret: 'lin_wh_new',
    });
    replaced.flush(
      testHook({
        mode: 'Linear',
        enabled: false,
        secret: null,
        urlWithToken: null,
        instructions: 'linear',
      })
    );
  });

  it('changes the mode of a hook that exists', async () => {
    const descriptor = testDescriptor({ type: 'Jira', hookModes: ['Jira'] });
    const view = await render({ descriptor });
    expect(view.find('hook-save-mode')).toBeNull();

    const mode = view.find<HTMLSelectElement>('hook-mode')!;
    mode.value = 'Jira';
    mode.dispatchEvent(new Event('change'));
    await view.settle();
    await view.click('hook-save-mode');

    const request = view.http.expectOne({ method: 'PUT', url: HOOK_URL });
    expect(request.request.body).toEqual({ mode: 'Jira', enabled: true });
    request.flush(testHook({ mode: 'Jira', urlWithToken: null, instructions: 'jira' }));
  });

  it('shows when the last request arrived', async () => {
    const view = await render({
      hook: testHook({
        lastReceivedAt: new Date(Date.now() - 5 * 60_000).toISOString(),
        lastAcceptedAt: null,
      }),
    });

    expect(view.find('hook-last-received')!.textContent).toContain('5 minutes ago');
    expect(view.find('hook-activity')!.textContent).toContain('none yet');
  });

  it('asks for a check now, and says what happened', async () => {
    const view = await render();

    await view.click('check-now');
    expect(view.find<HTMLButtonElement>('check-now')!.disabled).toBe(true);
    view.http
      .expectOne({ method: 'POST', url: `${SOURCES_URL}/source-1/check` })
      .flush({ outcome: 'AfterRunning', jobId: 'job-1' });
    await view.settle();

    expect(view.find<HTMLButtonElement>('check-now')!.disabled).toBe(false);
    expect(view.toasts().map((t) => t.message)).toEqual([
      'A check is running now; another one follows it.',
    ]);
  });

  it("says in place when the hook couldn't be loaded", async () => {
    const view = await render({ hook: 403 });

    expect(view.find('hook-error')!.textContent).toContain("couldn't be loaded");
    expect(view.toasts()).toEqual([]);
  });
});
