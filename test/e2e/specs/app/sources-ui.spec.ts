// The sources UI on the real API (CONTRACTS C31.4, C33.4–C33.5, C34.2, C35.2, C36–C40): connected accounts, the
// connectors' own forms, hooks, inbound addresses, the GitHub App and Import from Google Docs, from a project's Sources
// tab against the connector stub. compose.e2e.yaml turns hooks and inbound email (mailgun) on and sets the GitHub App's
// six settings when the harness exports GITHUB_APP_PRIVATE_KEY.
//
// Users: sage (the owner of a team).
//
//   1. The catalog and the Connect an account chooser (the shared-account note, named controls, Tab kept inside);
//      Linear through the stub's sign-in in a window of its own, and a denied one coming back with fixed words.
//   2. Jira (its site first) and Linear tokens pasted; a refused one is marked at the field.
//   3. A Token hook turned on, its URL copied and called, rotated behind a confirmation (the old URL then refused), and
//      Check now.
//   4. The GitHub App installed from Add source, and a source added through it.
//   5. An edit that moves a token GitHub source to another repository asks for its token again (400 secret-required);
//      without it, a repository the App's connection can't read is refused (422), and one it can is saved.
//   6. The Google Drive (a Sheet chosen in the stub's picker, with a range), Jira and Linear forms, with their settings as saved.
//   7. Hooks in Jira's and Linear's modes (Linear's signing secret asked for once), and none for notes.
//   8. Notion (a page by link, a database by ID) and Slack (#name) through pasted tokens and their forms, with the Slack
//      app's hook note.
//   9. An inbound email source's address shown at once, mail sent to it, and Rotate.
//  10. A Google Doc imported from the project page.
//  11. The Health page: a web page that can't be read, with the live section that reads it, until Check now reads it again.
//
// Screenshots: sources-ui-<name>-1280.png and -390.png in E2E_OUT, with no sideways scroll at 390 px.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { chooseInDrive, githubInstall, resetStub, viaApp } from '../../lib/connectors.ts';
import { APP, CONNECTOR_STUB, OUT, RUN } from '../../lib/env.ts';
import { signIn, toasts } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

/** The stub's Jira site as the backend reaches it (the compose network), and its Cloud account (providers/jira.mjs). */
const JIRA_SITE = 'http://connector-stub:8080/jira';

type Credential = { provider: string; kind: string; label: string; status: string; account: string | null };
type Source = { id: string; name: string; connectionConfig: string; hasToken: boolean };
type Hook = { url: string; secret: string | null };
type Doc = { id: string; title: string };

const sage = new Api('sage');
let team = '';
let projectId = '';
const sourcesTab = () => `${APP}/w/${team}/projects/${projectId}?tab=sources`;
const sourcesUrl = () => `/workspaces/${team}/projects/${projectId}/sources`;

async function stub(method: string, path: string, body?: unknown): Promise<unknown> {
  const res = await fetch(`${CONNECTOR_STUB}${path}`, {
    method,
    headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!res.ok) throw new Error(`stub ${method} ${path} → ${res.status} ${await res.text()}`);
  return res.headers.get('content-type')?.includes('json') ? res.json() : null;
}

/** Phone and desktop screenshots of what the page shows now. */
async function shots(page: Page, name: string): Promise<void> {
  for (const [width, height] of [[1280, 900], [390, 844]] as const) {
    await page.setViewportSize({ width, height });
    await page.waitForTimeout(300);
    await page.screenshot({ path: `${OUT}sources-ui-${name}-${width}.png`, fullPage: true });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), `${name} at ${width}`).toBe(true);
  }
  await page.setViewportSize({ width: 1280, height: 900 });
}

/** Every control in the dialog has a name, and Tab never leaves it. */
async function dialogKeyboard(page: Page, testId: string): Promise<void> {
  const dialog = page.getByTestId(testId);
  const unnamed = await dialog.evaluate((root) =>
    [...root.querySelectorAll('button, input, select, textarea, [role="tab"]')]
      .filter((el) => {
        const labelledBy = (el.getAttribute('aria-labelledby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent ?? '');
        const aria = (el.getAttribute('aria-label') ?? '') + labelledBy.join('');
        const labels = 'labels' in el && (el as HTMLInputElement).labels ? [...(el as HTMLInputElement).labels!].map((l) => l.textContent).join('') : '';
        const text = el.tagName === 'BUTTON' || el.getAttribute('role') === 'tab' ? (el.textContent ?? '') : '';
        return !(aria + labels + text).trim();
      })
      .map((el) => el.outerHTML.slice(0, 100))
  );
  expect(unnamed, 'controls without a name').toEqual([]);
  for (let i = 0; i < 25; i++) {
    await page.keyboard.press('Tab');
    expect(await dialog.evaluate((root) => root.contains(document.activeElement))).toBe(true);
  }
}

/** The toasts since the page loaded; empty while a navigation is under way (the OAuth round trips leave the app). */
const seen = (page: Page) => toasts(page).catch(() => [] as string[]);

async function connect(page: Page, provider: string): Promise<void> {
  await page.getByTestId('connect-account').click();
  await page.getByTestId(`connect-pick-${provider}`).click();
}

test.beforeAll(async () => {
  await sage.provision();
  team = (await sage.createTeam(`Sources UI ${RUN}`)).slug;
  projectId = (await sage.project(team, 'Sources UI E2E')).id;
  // Each provider this scenario uses, back to its fixtures; never github (lib/connectors.ts, githubInstall), whose
  // install page is pointed at this stack instead.
  for (const provider of ['google', 'jira', 'linear', 'notion', 'slack']) await resetStub(provider);
  await githubInstall(42);
});

test('lists the connectors, connects Linear through its sign-in, then a denied one says so', async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());
  await expect(page.getByTestId('connected-accounts')).toBeVisible();
  await page.getByTestId('add-source').click();
  for (const type of ['WebPage', 'GitHub', 'GoogleDrive', 'Jira', 'Linear']) {
    await expect(page.getByTestId(`connector-${type}`)).toBeEnabled();
  }
  await page.getByTestId('connector-Linear').click();
  await expect(page.getByTestId('source-needs-account')).toContainText('Connect Linear first');
  await page.getByRole('button', { name: 'Cancel' }).click();

  await page.getByTestId('connect-account').click();
  await expect(page.getByTestId('connect-account-dialog')).toContainText('Everyone who can edit this project can add sources from this account.');
  await dialogKeyboard(page, 'connect-account-dialog');
  await shots(page, 'connect-chooser');
  await expect(page.getByTestId('connect-pick-google'), "Google's comes with choosing a file").toHaveCount(0);
  await page.getByTestId('connect-pick-linear').click();
  // The stub approves at once, in a window that closes itself.
  await page.getByTestId('connect-oauth-button').click();
  await expect.poll(() => seen(page)).toContain('Linear connected.');
  await expect(page.getByTestId('connect-account-dialog')).toHaveCount(0);
  await expect(page.getByTestId('account-row').filter({ hasText: 'Linear' })).toContainText('Connected by Sage');
  const credentials = await sage.get<Credential[]>(`/workspaces/${team}/projects/${projectId}/credentials`);
  expect(credentials.find((c) => c.provider === 'linear')).toMatchObject({ kind: 'OAuth', status: 'Active' });
  expect(JSON.stringify(credentials)).not.toMatch(/token|secret/i);
  await shots(page, 'linear-connected');

  await stub('POST', '/_oauth', { provider: 'linear', deny: true });
  await connect(page, 'linear');
  await page.getByTestId('connect-oauth-button').click();
  await expect.poll(() => seen(page)).toContain("Linear didn't give access, so nothing was connected.");
  // Blocked windows: the sign-in goes through the app's own tab and ends on a page of its own.
  await page.goto(`${APP}/connected?connector=linear&result=error&reason=denied`);
  await expect(page.getByRole('heading')).toHaveText("Linear didn't give access, so nothing was connected.");
  await shots(page, 'connected');
});

test('pastes a Jira token with its site, and a Linear API key; a refused token is marked at the field', async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());
  await connect(page, 'jira');
  // The account's settings come first: the site, then its kind, the email (Cloud) and the token.
  await expect(page.locator('#connect-meta-site')).toBeFocused();
  await page.locator('#connect-meta-site').fill(JIRA_SITE);
  await page.locator('#connect-meta-email').fill('stub@example.org');
  await page.locator('#connect-token').fill('not-the-token');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('connect-token-error')).toContainText("Jira didn't accept this token.");
  await shots(page, 'connect-jira-refused');

  await page.locator('#connect-token').fill('stub-jira-token');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('connect-account-dialog')).toHaveCount(0);
  await expect(page.getByTestId('account-row').filter({ hasText: 'Jira' })).toContainText('connector-stub');

  await connect(page, 'linear');
  await expect(page.getByTestId('connect-oauth')).toBeVisible();
  await page.locator('#connect-token').fill('lin_api_stub');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('account-row').filter({ hasText: 'Linear' })).toBeVisible();
  await shots(page, 'accounts');
});

test('turns on a Token hook, calls it, rotates it so the old URL stops, and asks for a check', async ({ browser }) => {
  const source = await sage.post<Source>(sourcesUrl(), {
    connectorType: 'WebPage',
    name: `Hooked page ${RUN}`,
    connectionConfig: JSON.stringify({ url: 'http://connector-stub:8080/example/pages/pricing' }),
  });
  const { page, context } = await signIn(browser, 'sage');
  await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: APP });
  await page.goto(sourcesTab());
  const row = page.getByTestId('source-row').filter({ hasText: source.name });
  await row.getByTestId('source-edit').click();
  await page.getByTestId('source-tab-hook').click();
  await page.getByTestId('hook-create').click();
  await expect(page.getByTestId('hook-on')).toBeVisible();
  await dialogKeyboard(page, 'source-settings');
  await shots(page, 'hook-on');

  await page.getByTestId('hook-url-copy').click();
  const copied = await page.evaluate(() => navigator.clipboard.readText());
  const first = await sage.get<Hook>(`${sourcesUrl()}/${source.id}/hook`);
  expect(copied).toBe(first.url);
  // Accepted is the empty 200; refused, a 404.
  const call = (hook: Hook) => fetch(viaApp(hook.url), { method: 'POST', headers: { Authorization: `Bearer ${hook.secret}` } });
  expect((await call(first)).status).toBe(200);

  await page.getByTestId('hook-rotate').click();
  await expect(page.getByRole('alertdialog')).toContainText('stop working at once');
  await page.getByTestId('confirm').click();
  await expect(page.getByTestId('hook-url-value')).not.toHaveValue(first.url);
  expect((await call(first)).status).toBe(404);
  expect((await call(await sage.get<Hook>(`${sourcesUrl()}/${source.id}/hook`))).status).toBe(200);

  await page.getByTestId('check-now').click();
  await expect.poll(async () => (await seen(page)).some((t) => /check/i.test(t))).toBe(true);
  await page.getByTestId('source-settings-done').click();
  await expect(row.getByTestId('source-hook')).toContainText('Hook on');
});

test('installs the GitHub App, and a GitHub source reads through it', async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());
  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-GitHub').click();
  await expect(page.getByText('Connect GitHub')).toHaveCount(0);
  await page.getByTestId('github-install-app').click();

  // The stub's install page, in a window of its own, redirects to the setup route with a code and the installation.
  await expect.poll(() => seen(page)).toContain('GitHub connected.');
  await expect(page.getByTestId('account-row').filter({ hasText: 'GitHub' })).toContainText('GitHub App');

  // The form is still open, and reads through the App now.
  await expect(page.getByTestId('github-app-installed')).toBeVisible();
  await page.locator('#source-field-1').fill(`App repo ${RUN}`);
  await page.locator('#source-field-3').fill('octo-org');
  await page.locator('#source-field-4').fill('hello-world');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: `App repo ${RUN}` })).toBeVisible();
  await shots(page, 'github-app');
});

test('an edit that moves a token GitHub source to another repository asks for its token again', async ({ browser }) => {
  // The project has the GitHub App (above), whose connection may read only octo-org/hello-world: a source without its
  // own token reads through the App, so it may move there and nowhere else (C35.2's list, 422 credential-rejected).
  const source = await sage.post<Source>(sourcesUrl(), {
    connectorType: 'GitHub',
    name: `Token repo ${RUN}`,
    connectionConfig: JSON.stringify({ owner: 'octo-org', repo: 'old-site', mode: 'repo', token: 'github_pat_stub_fine_grained' }),
  });
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());
  await page.getByTestId('source-row').filter({ hasText: source.name }).getByTestId('source-edit').click();
  await expect(page.getByTestId('github-token')).toHaveAttribute('placeholder', 'Saved. Leave empty to keep it.');
  await page.locator('#edit-source-field-4').fill('other');
  await page.getByTestId('source-settings-save').click();
  await expect(page.getByTestId('github-token-needed')).toBeVisible();
  await expect(page.getByTestId('github-token')).toBeFocused();
  await shots(page, 'secret-required');

  // Without the token, octo-org/other would read through the App, which can't: refused, and the settings stay open.
  await page.getByTestId('github-token-remove').check();
  await page.getByTestId('source-settings-save').click();
  await expect.poll(() => seen(page)).toContainEqual(expect.stringContaining("octo-org/other isn't among the repositories"));
  await expect(page.getByTestId('source-settings')).toBeVisible();

  await page.locator('#edit-source-field-4').fill('hello-world');
  await page.getByTestId('source-settings-save').click();
  await expect(page.getByTestId('source-settings')).toHaveCount(0);
  const saved = await sage.get<Source>(`${sourcesUrl()}/${source.id}`);
  expect(saved.hasToken).toBe(false);
  expect(JSON.parse(saved.connectionConfig)).toMatchObject({ repo: 'hello-world' });
});

test('adds a Sheet chosen in Google Drive, a Jira query and a Linear filter', async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());

  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-GoogleDrive').click();
  await page.locator('#source-field-1').fill(`Prices ${RUN}`);
  await shots(page, 'drive-form-empty');
  await chooseInDrive(page, () => page.getByTestId('drive-choose').click(), 'Prices');
  await expect(page.getByTestId('drive-file')).toHaveValue('1sheetPrices012345678');
  await expect(page.locator('#source-drive-sheet')).toBeVisible();
  await page.locator('#source-drive-range').fill('A1:C10');
  await shots(page, 'drive-form');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: `Prices ${RUN}` })).toBeVisible();

  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Jira').click();
  await expect(page.getByTestId('account-line')).toContainText('connector-stub');
  await page.locator('#source-field-1').fill(`Open issues ${RUN}`);
  await page.locator('#source-Jira-jql').fill('project = ENG AND status != Done ORDER BY updated DESC');
  await page.locator('#source-Jira-fields').fill('labels\nnot a field');
  await page.getByTestId('add-source-submit').click();
  await expect.poll(() => seen(page)).toContainEqual(expect.stringContaining('Jira field ID'));
  await page.locator('#source-Jira-fields').fill('labels');
  await shots(page, 'jira-form');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: `Open issues ${RUN}` })).toBeVisible();

  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Linear').click();
  await page.locator('#source-field-1').fill(`My issues ${RUN}`);
  await page.locator('#source-Linear-team').fill('ENG');
  await page.locator('#source-Linear-states').fill('In Progress\nTodo');
  await page.locator('#source-Linear-assignee').selectOption('me');
  await shots(page, 'linear-form');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: `My issues ${RUN}` })).toBeVisible();

  const sources = await sage.get<(Source & { connectorType: string })[]>(sourcesUrl());
  const config = (name: string) => JSON.parse(sources.find((s) => s.name === name)!.connectionConfig);
  expect(config(`Prices ${RUN}`)).toEqual({ file: '1sheetPrices012345678', name: 'Prices', range: 'A1:C10' });
  expect(config(`Open issues ${RUN}`)).toEqual({ jql: 'project = ENG AND status != Done ORDER BY updated DESC', fields: ['labels'] });
  expect(config(`My issues ${RUN}`)).toEqual({ team: 'ENG', states: ['In Progress', 'Todo'], assignee: 'me' });
});

test("hooks in a connector's own mode: Jira's signature, and Linear's with its signing secret only to turn it on", async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());
  const openHook = async (name: string) => {
    await page.getByTestId('source-row').filter({ hasText: name }).getByTestId('source-edit').click();
    await page.getByTestId('source-tab-hook').click();
    await expect(page.getByTestId('hook-off')).toBeVisible();
  };

  await openHook(`Open issues ${RUN}`);
  await page.getByTestId('hook-mode').selectOption('Jira');
  await page.getByTestId('hook-create').click();
  await expect(page.getByTestId('hook-instructions')).toContainText('WebHooks');
  await expect(page.getByTestId('hook-url-token-value')).toHaveCount(0);
  await page.getByTestId('check-now').click();
  await expect.poll(async () => (await seen(page)).some((t) => /check/i.test(t))).toBe(true);
  await page.getByTestId('source-settings-done').click();

  await openHook(`My issues ${RUN}`);
  await page.getByTestId('hook-mode').selectOption('Linear');
  await page.getByTestId('hook-create').click();
  await expect(page.getByTestId('hook-provider-secret')).toHaveAttribute('aria-invalid', 'true');
  await page.getByTestId('hook-provider-secret').fill('lin_wh_stub_secret');
  await page.getByTestId('hook-create').click();
  await expect(page.getByTestId('hook-on')).toBeVisible();
  await expect(page.getByTestId('hook-secret-value')).toHaveCount(0);
  // Off and on again: Linear's secret is stored, so it isn't asked for.
  await page.getByTestId('hook-enabled').uncheck();
  await expect(page.getByTestId('hook-on')).toContainText('Off: requests are refused');
  await page.getByTestId('hook-enabled').check();
  await expect(page.getByTestId('hook-on')).toContainText('On: a request');
  await shots(page, 'hook-linear');
  await page.getByTestId('source-settings-done').click();

  // Notes have no hook: no Hook tab, and the API refuses one.
  const note = await sage.post<Source>(sourcesUrl(), { connectorType: 'Manual', name: `Note ${RUN}`, connectionConfig: 'Text.' });
  expect((await sage.call('PUT', `${sourcesUrl()}/${note.id}/hook`, { mode: 'Token', enabled: true })).status).toBe(422);
  await page.reload();
  await page.getByTestId('source-row').filter({ hasText: `Note ${RUN}` }).getByTestId('source-edit').click();
  await expect(page.getByTestId('source-tab-hook')).toHaveCount(0);
});

test('connects Notion and Slack with pasted tokens, and adds their sources through their own forms', async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(sourcesTab());
  await connect(page, 'notion');
  await page.locator('#connect-token').fill('stub-notion-token');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('account-row').filter({ hasText: 'Notion' })).toBeVisible();
  await connect(page, 'slack');
  await page.locator('#connect-token').fill('xoxb-stub-bot-token');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('account-row').filter({ hasText: 'Slack' })).toBeVisible();

  // A Notion page by its link, and a database by its ID: the form sends the mode with either.
  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Notion').click();
  await page.locator('#source-field-1').fill(`Release plan ${RUN}`);
  await page.locator('#source-notion-ref').fill('https://www.notion.so/acme/Roadmap');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('notion-ref-error')).toContainText('32 letters and digits');
  await page.locator('#source-notion-ref').fill('https://www.notion.so/Release-plan-598337872cf94fdf8782e53db20768a5');
  await shots(page, 'notion-form');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: `Release plan ${RUN}` })).toBeVisible();

  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Notion').click();
  await page.getByTestId('notion-kind-database').click();
  await page.locator('#source-field-1').fill(`Tasks ${RUN}`);
  await page.locator('#source-notion-ref').fill('a1d8501e1ac143e9a6bdea9fe6c8822b');
  await page.locator('#source-notion-maxItems').fill('20');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: `Tasks ${RUN}` })).toBeVisible();

  // A Slack channel by #name: lower case only, found at the first check.
  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Slack').click();
  await page.locator('#source-field-1').fill(`Launch channel ${RUN}`);
  await page.locator('#source-slack-channel').fill('#Launch');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('slack-channel-error')).toContainText('#launch');
  await page.locator('#source-slack-channel').fill('#launch');
  await shots(page, 'slack-form');
  await page.getByTestId('add-source-submit').click();
  const slackRow = page.getByTestId('source-row').filter({ hasText: `Launch channel ${RUN}` });
  await expect(slackRow).toBeVisible();

  // The Slack app (Sources:Slack:SigningSecret is set) may bring its events; the Hook tab says when, and offers a
  // Token hook all the same.
  await slackRow.getByTestId('source-edit').click();
  await page.getByTestId('source-tab-hook').click();
  await expect(page.getByTestId('hook-app-note')).toContainText('use a Token hook instead');
  await expect(page.getByTestId('hook-create')).toBeVisible();
  await page.getByTestId('source-settings-done').click();

  const sources = await sage.get<Source[]>(sourcesUrl());
  const config = (name: string) => JSON.parse(sources.find((s) => s.name === name)!.connectionConfig);
  expect(config(`Release plan ${RUN}`)).toEqual({ mode: 'page', page: 'https://www.notion.so/Release-plan-598337872cf94fdf8782e53db20768a5' });
  expect(config(`Tasks ${RUN}`)).toEqual({ mode: 'database', database: 'a1d8501e1ac143e9a6bdea9fe6c8822b', maxItems: 20 });
  expect(config(`Launch channel ${RUN}`)).toEqual({ channel: '#launch', includeThreads: false, includeBots: false });
});

test("adds an inbound email source, shows its address at once, takes mail at it, and rotates it", async ({ browser }) => {
  const { page, context } = await signIn(browser, 'sage');
  await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: APP });
  await page.goto(sourcesTab());
  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-InboundEmail').click();
  await expect(page.getByTestId('inbound-address-later')).toBeVisible();
  await expect(page.locator('#source-inbound-attachments')).toBeChecked();
  await page.locator('#source-field-1').fill(`Support inbox ${RUN}`);
  await page.getByTestId('add-source-submit').click();

  // The settings open by themselves, with the new address to copy.
  await expect(page.getByTestId('source-settings')).toBeVisible();
  const address = await page.getByTestId('inbound-address-value').inputValue();
  expect(address).toMatch(/^[a-z2-7]{20}@in\.example\.org$/);
  await page.getByTestId('inbound-address-copy').click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(address);
  await dialogKeyboard(page, 'source-settings');
  await shots(page, 'inbound-address');

  await stub('POST', '/_mail/send', {
    to: address,
    from: 'alice@example.org',
    fromName: 'Alice',
    subject: `Refund ${RUN}`,
    text: 'Please refund order 42.',
    format: 'mailgun',
    // To ARXTIC_HOOK_BASE (the frontend's nginx inside the stack), as a provider would.
    deliver: { signingKey: 'stub-mailgun-signing-key' },
  });

  await page.getByTestId('inbound-rotate').click();
  await expect(page.getByRole('alertdialog')).toContainText('stops reaching this source at once');
  await page.getByTestId('confirm').click();
  await expect(page.getByTestId('inbound-address-value')).not.toHaveValue(address);
  const rotated = await page.getByTestId('inbound-address-value').inputValue();
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('source-row').filter({ hasText: `Support inbox ${RUN}` })).toContainText(rotated);
  const saved = (await sage.get<(Source & { inboundAddress: string; connectorType: string })[]>(sourcesUrl())).find(
    (s) => s.name === `Support inbox ${RUN}`
  )!;
  expect(saved.inboundAddress).toBe(rotated);
  expect(JSON.parse(saved.connectionConfig)).toEqual({ attachments: true });
});

test('imports a Google Doc from the project page', async ({ browser }) => {
  const { page } = await signIn(browser, 'sage');
  await page.goto(`${APP}/w/${team}/projects/${projectId}`);
  await page.getByTestId('import-google-doc').click();
  const dialog = page.getByTestId('import-google-dialog');
  await expect(dialog).toBeVisible();
  await dialogKeyboard(page, 'import-google-dialog');
  await page.getByTestId('import-google-submit').click();
  await expect(page.getByTestId('drive-file-error')).toContainText('Choose a Google Doc.');
  await chooseInDrive(page, () => page.getByTestId('drive-choose').click(), 'Travel policy');
  await expect(page.getByTestId('drive-file')).toHaveValue('1docPolicy0123456789');
  await shots(page, 'import-google');
  await page.getByTestId('import-google-submit').click();
  await page.waitForURL(new RegExp(`/w/${team}/d/`));
  const docs = await sage.get<Doc[]>(`/workspaces/${team}/documents?projectId=${projectId}`);
  expect(docs.map((d) => d.title)).toContain('Travel policy');
});

test('the Health page lists a source that can\'t be read until a check reads it again', async ({ browser }) => {
  const name = `gone${RUN}`;
  const source = await sage.post<Source>(sourcesUrl(), {
    connectorType: 'WebPage',
    name: `Plans page ${RUN}`,
    connectionConfig: JSON.stringify({ url: `http://connector-stub:8080/example/pages/${name}` }),
  });
  const doc = await sage.createDocument(team, projectId, `Plans ${RUN}`, '# Plans\n\nPlans go here.\n');
  await sage.post(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Starter plan',
    instruction: 'The Starter plan and its price.',
    inputs: [{ kind: 'Source', sourceId: source.id }],
    placement: {},
  });
  type Health = { sources: { id: string }[]; sections: { section: { title: string }; state: string }[] };
  const health = () => sage.get<Health>(`/workspaces/${team}/health`);
  await expect.poll(async () => (await health()).sources.map((s) => s.id), { timeout: 60_000 }).toContain(source.id);

  const { page } = await signIn(browser, 'sage', { path: `/w/${team}/review` });
  await page.getByTestId('review-tab-health').click();
  await expect(page.getByTestId('review-tab-health')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('nav-review')).toHaveAttribute('aria-current', 'page');
  const row = page.getByTestId('health-source').filter({ hasText: source.name });
  await expect(row).toContainText('404');
  await expect(row.getByRole('link', { name: 'Starter plan' })).toHaveAttribute('href', new RegExp(`/d/${doc.id}\\?section=`));
  await expect(page.getByTestId('health-document').filter({ hasText: doc.title })).toContainText('Nobody is asked to review it.');
  await shots(page, 'health');

  await stub('POST', '/_example/page', { name, html: '<html><body><main><h1>Plans</h1><p>Starter costs $10 per month.</p></main></body></html>' });
  await row.getByTestId('health-fix').click();
  await expect(row).toHaveCount(0, { timeout: 60_000 });
  expect((await health()).sources.map((s) => s.id)).not.toContain(source.id);
});
