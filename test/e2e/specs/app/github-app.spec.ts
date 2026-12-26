// The GitHub App (CONTRACTS C33.5, C35): installed through the connector stub in the browser, a
// source on the installed repository, push deliveries through the App's webhook and a per-source GitHub-mode hook.
//
// The App is on in the e2e stack only when the harness exports GITHUB_APP_PRIVATE_KEY (README step 2 makes it with
// `openssl genrsa` at run time; it's never committed): compose.e2e.yaml then sets all six App settings, and gives the
// key to the stub, which checks the App's JWTs with it. The stub's `github` provider plays GitHub: its install page
// redirects to state.app.setupUrl, which beforeAll points at this stack (lib/connectors.ts, githubInstall, which
// never resets the provider: the backend caches installation tokens). The backend's GitHubAppEndpointTests,
// GitHubAppHookTests and GitHubAppTests cover the same rules.
//
// Users: gil (Owner of a new team).
//
//   1. Install in the browser: Connect an account, GitHub, Install the GitHub App, the stub's install page, and back
//      to the project connected; the credential is "GitHub (octo-org)", kind GitHubApp.
//   2. A source on the installed private repository fills its section; its token was asked for with repositories
//      ["hello-world"] and contents and metadata read only.
//   3. /_github/push delivered to the App's webhook: a CheckSource job (Webhook) within 10 s of the check being due, then
//      a new suggestion. The same delivery again (the same X-GitHub-Delivery) asks for no second check.
//   4. A token source (the stub's fine-grained token) with a per-source GitHub-mode hook: a push to another branch
//      brings no check; a push to its branch does.
//   5. A forged installation: the setup URL names installation 999, which isn't the person's, and nothing is stored.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import {
  checkJobs,
  disconnect,
  githubInstall,
  hookIdOf,
  landedOn,
  landings,
  stub,
  stubState,
  untilCheckable,
  type ProjectCredential,
  type SourceHook,
} from '../../lib/connectors.ts';
import { APP, RUN } from '../../lib/env.ts';
import { pendingSuggestion, suggestions } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

/** The stub's fine-grained token for octo-org/hello-world (state.tokens). */
const FINE_GRAINED_TOKEN = 'github_pat_stub_fine_grained';

const gil = new Api('gil');
let team = '';
let projectId = '';
let appSourceId = '';
let docId = '';
let sectionId = '';
const credentials = () => gil.get<ProjectCredential[]>(`/workspaces/${team}/projects/${projectId}/credentials`);

/** The Sources tab's way in: Connect an account, GitHub, Install the GitHub App. */
async function installApp(page: Page): Promise<void> {
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-github').click();
  await page.getByTestId('connect-install-app').click();
}

test.beforeAll(async () => {
  await gil.provision();
  team = (await gil.createTeam(`GitHub ${RUN}`)).slug;
  projectId = (await gil.project(team, 'GitHub E2E')).id;
  await githubInstall(42);
});

test('installing the App in the browser connects the project', async ({ browser }) => {
  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.connectors.githubApp, 'the App is set up on this server (GITHUB_APP_PRIVATE_KEY)').toBe(true);

  const { page } = await signIn(browser, 'gil', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  const landed = landings(page);
  await installApp(page);
  await landedOn(landed, /[?&]connector=github&result=connected/);

  expect(await credentials()).toContainEqual(expect.objectContaining({ provider: 'github', kind: 'GitHubApp', label: 'GitHub (octo-org)', status: 'Active' }));
  await expect(page.getByTestId('account-label').filter({ hasText: 'GitHub (octo-org)' })).toBeVisible();
});

test('a source on the installed repository reads through a token narrowed to it', async () => {
  appSourceId = (
    await gil.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'GitHub',
      name: 'Hello world',
      connectionConfig: JSON.stringify({ owner: 'octo-org', repo: 'hello-world' }),
      checkInterval: 'Manual',
    })
  ).id;
  const doc = await gil.createDocument(team, projectId, `Release notes ${RUN}`, '# Release notes\n\nNotes go here.\n');
  docId = doc.id;
  sectionId = (
    await gil.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      title: 'What changed',
      instruction: 'Summarize the README.',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythm: { kind: 'OnChange', timezone: 'UTC' },
      inputs: [{ kind: 'Source', sourceId: appSourceId, name: 'Hello world', enabled: true }],
      placement: {},
    })
  ).id;
  await pendingSuggestion(gil, team, docId, sectionId);

  const state = await stubState('github');
  // Narrowed to the repository's ID, listed when the App was connected (C35.2).
  expect(state.lastTokenRequest).toEqual({
    installationId: 42,
    repositories: null,
    repositoryIds: [1296269],
    permissions: { contents: 'read', metadata: 'read' },
  });
});

test('a push through the App brings a check within 10 s and a new suggestion; a replay brings none', async () => {
  const first = (await suggestions(gil, team, docId, 'Pending')).find((s) => s.sectionId === sectionId)!;
  await untilCheckable(appSourceId);
  const before = checkJobs(appSourceId).length;
  const delivery = crypto.randomUUID();

  const pushed = await stub('/_github/push', {
    owner: 'octo-org',
    repo: 'hello-world',
    // Run-unique text: the github provider is never reset, so the next run's first fill reads this one's push.
    files: { 'README.md': `# Hello world\n\nThe second release ships in April, run ${RUN}.\n` },
    deliver: { app: true, delivery },
  });
  expect(pushed.delivered.status).toBe(200);
  await expect.poll(() => checkJobs(appSourceId).slice(before), { timeout: 10_000 }).toContain('Webhook:Done');
  await expect
    .poll(async () => (await suggestions(gil, team, docId, 'Pending')).find((s) => s.sectionId === sectionId)?.id, { timeout: 90_000 })
    .not.toBe(first.id);

  await untilCheckable(appSourceId);
  const settled = checkJobs(appSourceId).length;
  const replay = await stub('/_github/push', { owner: 'octo-org', repo: 'hello-world', deliver: { app: true, delivery } });
  expect(replay.delivered.status).toBe(200);
  await new Promise((r) => setTimeout(r, 3000));
  expect(checkJobs(appSourceId).slice(settled).filter((j) => j.startsWith('Webhook:'))).toEqual([]);
});

test('a token source with a GitHub-mode hook: a push to its branch brings a check, another branch none', async () => {
  const tokenSourceId = (
    await gil.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'GitHub',
      name: 'Hello world (token)',
      connectionConfig: JSON.stringify({ owner: 'octo-org', repo: 'hello-world', token: FINE_GRAINED_TOKEN }),
      checkInterval: 'Manual',
    })
  ).id;
  await gil.post(`/workspaces/${team}/documents/${docId}/sections`, {
    title: 'Token view',
    instruction: 'Summarize the README.',
    mode: 'Watch',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    inputs: [{ kind: 'Source', sourceId: tokenSourceId, name: 'Token', enabled: true }],
    placement: {},
  });
  const put = await gil.call<SourceHook>('PUT', `/workspaces/${team}/projects/${projectId}/sources/${tokenSourceId}/hook`, { mode: 'GitHub', enabled: true });
  expect(put.status).toBe(201);
  const hook = put.json;
  expect(hook).toMatchObject({ mode: 'GitHub', instructions: 'github', urlWithToken: null });
  const deliver = { hookId: hookIdOf(hook), secret: hook.secret };

  await untilCheckable(tokenSourceId);
  const before = checkJobs(tokenSourceId).length;
  const other = await stub('/_github/push', { owner: 'octo-org', repo: 'hello-world', branch: 'feature', deliver });
  expect(other.delivered.status).toBe(200);
  await new Promise((r) => setTimeout(r, 3000));
  expect(checkJobs(tokenSourceId).slice(before).filter((j) => j.startsWith('Webhook:'))).toEqual([]);

  // A Token proof on a GitHub-mode hook is refused.
  const tokenProof = await fetch(`${APP}${new URL(hook.url).pathname}`, { method: 'POST', headers: { Authorization: `Bearer ${hook.secret}` }, body: '{}' });
  expect(tokenProof.status).toBe(404);

  const main = await stub('/_github/push', { owner: 'octo-org', repo: 'hello-world', deliver });
  expect(main.delivered.status).toBe(200);
  await expect.poll(() => checkJobs(tokenSourceId).slice(before), { timeout: 10_000 }).toContain('Webhook:Done');
});

test('a forged installation stores nothing', async ({ browser }) => {
  // The person installs, but the setup URL names an installation that isn't theirs.
  await githubInstall(999);
  expect(await disconnect(gil, team, projectId, 'github')).toBe(204);

  const { page } = await signIn(browser, 'gil', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  const landed = landings(page);
  await installApp(page);
  await landedOn(landed, /[?&]connector=github&result=error&reason=forbidden/);

  expect((await credentials()).filter((c) => c.provider === 'github')).toEqual([]);
  await githubInstall(42);
});
