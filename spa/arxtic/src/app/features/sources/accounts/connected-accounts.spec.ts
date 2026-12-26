import { setRegion } from '@jagveerllc/platform/i18n';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { ToastService } from '@jagveerllc/platform/ui';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import type { ConnectorDescriptor, ProjectCredential } from '@/api/sources';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import {
  CATALOG_URL,
  CREDENTIALS_URL,
  testCatalog,
  testCredential,
  testGoogleAccount,
} from '../testing';
import { ConnectFlow } from './connect-flow';
import { ConnectedAccountsComponent } from './connected-accounts';

async function render({
  credentials = [] as ProjectCredential[],
  catalog = testCatalog() as ConnectorDescriptor[],
  role = 'Member' as WorkspaceRole,
  failCredentials = false,
} = {}) {
  TestBed.configureTestingModule({
    imports: [ConnectedAccountsComponent],
    providers: [
      provideRouter([]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
    ],
  });
  vi.spyOn(window, 'open').mockReturnValue(null);
  const go = vi.spyOn(TestBed.inject(ConnectFlow), 'go').mockImplementation(() => undefined);
  const fixture = TestBed.createComponent(ConnectedAccountsComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne(CATALOG_URL).flush(catalog);
  if (failCredentials) {
    http.expectOne(CREDENTIALS_URL).flush(null, { status: 404, statusText: 'Not Found' });
  } else {
    http.expectOne(CREDENTIALS_URL).flush(credentials);
  }
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const find = <T extends Element = HTMLElement>(testId: string, root: ParentNode = element) =>
    root.querySelector<T>(`[data-testid="${testId}"]`);
  const all = (testId: string) =>
    Array.from(element.querySelectorAll<HTMLElement>(`[data-testid="${testId}"]`));
  const click = async (testId: string) => {
    find<HTMLButtonElement>(testId)!.click();
    await settle();
  };
  const type = async (selector: string, value: string) => {
    const input = element.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event(input.tagName === 'SELECT' ? 'change' : 'input'));
    await settle();
  };
  return {
    fixture,
    element,
    http,
    settle,
    find,
    all,
    click,
    type,
    go,
    toasts: () => TestBed.inject(ToastService).toasts(),
  };
}

describe('ConnectedAccountsComponent', () => {
  beforeEach(() => setRegion({ locale: 'en-GB' }));
  afterEach(() => setRegion({}));

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists each account with who connected it, its kind and its account', async () => {
    const view = await render({
      credentials: [
        testCredential(),
        testCredential({
          provider: 'github',
          kind: 'GitHubApp',
          label: 'GitHub (acme)',
          account: 'acme',
          connectedBy: null,
        }),
      ],
    });

    const rows = view.all('account-row').map((row) => row.textContent!.replace(/\s+/g, ' '));
    expect(rows[0]).toContain('Notion (Acme)');
    expect(rows[0]).toContain('Token');
    expect(rows[0]).toContain('Connected by Ada Lovelace 2 days ago');
    expect(rows[1]).toContain('GitHub App');
    expect(rows[1]).toContain('acme');
    expect(rows[1]).not.toContain('Connected by');
  });

  it('says which connectors read through an account when there are none', async () => {
    const view = await render();

    expect(view.find('accounts-empty')!.textContent).toContain('GitHub, Notion and Linear');
  });

  it("isn't shown when there's nothing to connect and nothing connected", async () => {
    const catalog = testCatalog().filter((d) => !d.credentialProvider);
    const view = await render({ catalog });

    expect(view.find('connected-accounts')).toBeNull();
  });

  it("says when the accounts couldn't be loaded, and tries again", async () => {
    const view = await render({ failCredentials: true });

    expect(view.find('accounts-error')!.textContent).toContain("couldn't be loaded");
    expect(view.toasts()).toEqual([]);
    view.find<HTMLButtonElement>('accounts-error')!.querySelector('button')!.click();
    await view.settle();
    view.http.expectOne(CREDENTIALS_URL).flush([testCredential()]);
    await view.settle();
    expect(view.all('account-row').length).toBe(1);
  });

  it('offers Reconnect when the provider stopped accepting the account, the way it was connected', async () => {
    const view = await render({
      credentials: [
        testGoogleAccount(
          { Prices: 'spreadsheet', Policy: 'document' },
          { status: 'NeedsReconnect' }
        ),
        testCredential({ status: 'NeedsReconnect' }),
      ],
    });
    expect(view.all('account-status').map((s) => s.textContent!.trim())).toEqual([
      'Needs reconnecting',
      'Needs reconnecting',
    ]);

    expect(view.find('account-files')!.textContent).toBe('2 files');

    view.all('account-reconnect')[0].click();
    await view.settle();
    view.http
      .expectOne(
        (r) =>
          r.url === '/api/connectors/google/authorize' && r.params.get('projectId') === 'project-1'
      )
      .flush({
        authorizeUrl: 'https://accounts.example/o/oauth2/v2/auth?state=xyz',
      });
    expect(view.go).toHaveBeenCalledWith(
      'https://accounts.example/o/oauth2/v2/auth?state=xyz',
      null
    );
    await view.settle();

    view.all('account-reconnect')[1].click();
    await view.settle();
    expect(view.find('connect-account-dialog')!.textContent).toContain('Connect Notion');
    expect(view.find('connect-replaces')!.textContent).toContain('Notion (Acme) is connected now');
  });

  it("doesn't promise to replace a working GitHub App connection, which needs a disconnect first", async () => {
    const view = await render({
      credentials: [
        testCredential({
          provider: 'github',
          kind: 'GitHubApp',
          label: 'GitHub (acme)',
          canDisconnect: false,
        }),
      ],
    });
    await view.click('connect-account');
    await view.click('connect-pick-github');

    const note = view.find('connect-replaces')!.textContent!;
    expect(note).toContain('GitHub (acme) is connected through the GitHub App');
    expect(note).toContain('by whoever connected it, an Owner or an Admin');
    expect(note).not.toContain('replaces it');
  });

  it('disconnects after a confirmation', async () => {
    const view = await render({ credentials: [testCredential()] });

    await view.click('account-disconnect');
    const confirm = view.element.querySelector('[role="alertdialog"]')!;
    expect(confirm.textContent).toContain('Disconnect Notion (Acme)?');
    expect(confirm.textContent).toContain('revoke it');
    await view.click('confirm');

    view.http
      .expectOne({ method: 'DELETE', url: `${CREDENTIALS_URL}/account-1` })
      .flush(null, { status: 204, statusText: 'No Content' });
    await view.settle();
    expect(view.all('account-row').length).toBe(0);
    expect(view.toasts().map((t) => t.message)).toEqual(['Notion (Acme) disconnected.']);
  });

  it('leaves out Disconnect where the server says the person may not, and every action for Viewers', async () => {
    const member = await render({ credentials: [testCredential({ canDisconnect: false })] });
    expect(member.find('account-disconnect')).toBeNull();
    TestBed.resetTestingModule();

    const viewer = await render({
      credentials: [testCredential({ status: 'NeedsReconnect' })],
      role: 'Viewer',
    });
    expect(viewer.find('account-disconnect')).toBeNull();
    expect(viewer.find('account-reconnect')).toBeNull();
    expect(viewer.find('connect-account')).toBeNull();
    expect(viewer.all('account-row').length).toBe(1);
  });
});

describe('ConnectAccountDialogComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists the providers this server can connect, then the ways to connect one', async () => {
    const view = await render();
    await view.click('connect-account');

    const dialog = view.find('connect-account-dialog')!;
    expect(dialog.querySelector('h2')!.textContent).toContain('Connect an account');
    expect(dialog.textContent).toContain(
      'Everyone who can edit this project can add sources from this account.'
    );
    expect(
      Array.from(dialog.querySelectorAll('[data-testid^="connect-pick-"]')).map((b) =>
        b.getAttribute('data-testid')
      )
    ).toEqual(['connect-pick-github', 'connect-pick-notion', 'connect-pick-linear']);

    expect(view.find('connect-pick-linear')!.textContent).toContain('Sign in or Token');
    await view.click('connect-pick-linear');
    expect(view.find('connect-oauth')).not.toBeNull();
    expect(view.find('connect-token')).not.toBeNull();
    expect(view.element.querySelector('label[for="connect-token"]')!.textContent).toContain(
      'API key'
    );
  });

  it('offers only the App for GitHub', async () => {
    const view = await render();
    await view.click('connect-account');
    await view.click('connect-pick-github');
    expect(view.find('connect-install-app')!.textContent).toContain('Install the GitHub App');
    expect(view.find('connect-oauth')).toBeNull();
    expect(view.find('connect-token')).toBeNull();
  });

  it('connects a pasted token, which the list then shows', async () => {
    const view = await render();
    await view.click('connect-account');
    await view.click('connect-pick-notion');
    await view.type('#connect-token', '  ntn_secret  ');
    await view.click('connect-token-submit');

    const request = view.http.expectOne({ method: 'PUT', url: `${CREDENTIALS_URL}/notion` });
    expect(request.request.body).toEqual({ token: 'ntn_secret' });
    request.flush(testCredential());
    await view.settle();

    expect(view.find('connect-account-dialog')).toBeNull();
    expect(view.all('account-row').length).toBe(1);
    expect(view.toasts().map((t) => t.message)).toEqual(['Notion connected.']);
  });

  it('asks for the token when it is empty, without disabling Connect', async () => {
    const view = await render();
    await view.click('connect-account');
    await view.click('connect-pick-notion');

    expect(view.find<HTMLButtonElement>('connect-token-submit')!.disabled).toBe(false);
    await view.click('connect-token-submit');
    view.http.expectNone(`${CREDENTIALS_URL}/notion`);
    expect(view.find('connect-token-error')!.textContent).toBe('Paste the token.');
  });

  it("says next to the field when the provider refuses the token, and doesn't toast twice", async () => {
    const view = await render();
    await view.click('connect-account');
    await view.click('connect-pick-notion');
    await view.type('#connect-token', 'ntn_wrong');
    await view.click('connect-token-submit');

    view.http
      .expectOne({ method: 'PUT', url: `${CREDENTIALS_URL}/notion` })
      .flush(
        { type: 'credential-rejected', detail: 'Notion refused the token.' },
        { status: 422, statusText: 'Unprocessable' }
      );
    await view.settle();

    expect(view.find('connect-account-dialog')).not.toBeNull();
    expect(view.find('connect-token-error')!.textContent).toContain(
      "Notion didn't accept this token."
    );
    expect(view.find('connect-token-input')!.getAttribute('aria-invalid')).toBe('true');
    expect(view.toasts().map((t) => t.message)).toEqual(['Notion refused the token.']);
  });

  it("asks for Jira's site, and its email for Jira Cloud only", async () => {
    const catalog = testCatalog().map((d) => (d.type === 'Jira' ? { ...d, available: true } : d));
    const view = await render({ catalog });
    await view.click('connect-account');
    await view.click('connect-pick-jira');
    expect(view.element.querySelector('label[for="connect-meta-site"]')!.textContent).toContain(
      'Site'
    );
    expect(view.element.querySelector('#connect-meta-email')).not.toBeNull();

    await view.type('#connect-token', 'atlassian-token');
    await view.click('connect-token-submit');
    view.http.expectNone(`${CREDENTIALS_URL}/jira`);
    expect(view.find('field-error-site')!.textContent.trim()).toBe('Enter site.');

    await view.type('#connect-meta-flavor', 'datacenter');
    expect(view.element.querySelector('#connect-meta-email')).toBeNull();
    await view.type('#connect-meta-site', 'https://jira.acme.example');
    await view.click('connect-token-submit');

    const request = view.http.expectOne({ method: 'PUT', url: `${CREDENTIALS_URL}/jira` });
    expect(request.request.body).toEqual({
      token: 'atlassian-token',
      metadata: { site: 'https://jira.acme.example', flavor: 'datacenter' },
    });
    request.flush(testCredential({ provider: 'jira', label: 'Jira (jira.acme.example)' }));
  });

  it('moves the focus to what comes next, and closes on Escape', async () => {
    const view = await render();
    await view.click('connect-account');
    // The dialog's own first focus needs layout (offsetParent), which jsdom doesn't have: the browser checks cover it.

    await view.click('connect-pick-notion');
    expect(document.activeElement?.id).toBe('connect-token');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.find('connect-account-dialog')).toBeNull();
  });
});
