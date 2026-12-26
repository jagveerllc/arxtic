// Jira (CONTRACTS C39.1, C34.3): a token connected in the browser, a JQL source, and a Jira-mode
// hook. Jira has no server settings: the site comes with the token, and compose.e2e.yaml's connector stub block lets
// the backend reach the stub's site (http://connector-stub:8080/jira) over http on a private address. The stub's
// `jira` provider plays a Jira Cloud site (Basic stub@example.org:stub-jira-token); `POST /_jira/issue` changes an issue
// and posts Jira's signed webhook through the frontend's nginx. The backend's JiraConnectorTests,
// JiraTokenCredentialCheckerTests, JiraLinearHookVerifierTests and JiraLinearApiTests cover the same rules.
//
// Users: jade (Owner of a new team).
//
//   1. Connecting Jira in the browser: a token Jira refuses says so on the token field; a site on a private address
//      that isn't allowlisted is refused; the stub's site with its token connects, as "Jira (connector-stub)".
//   2. A JQL source fills a Keep current section: the prompt holds the issues' table, and the stub saw one enhanced
//      search (POST /jira/rest/api/3/search/jql) signed with Basic, never the token in its call log.
//   3. A Jira-mode hook: the stub changes ENG-2 and posts Jira's webhook (X-Hub-Signature) twice, a CheckSource job
//      (Webhook) runs within 15 s, and the next prompt shows ENG-2 Done; the second delivery asks for nothing, and so
//      does a delivery replayed once the source may be checked again. A body signed with another secret is a 404.
//   4. A 401 from Jira fails the check saying to connect it again, and the account shows Reconnect.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import {
  checkJobs,
  connectorCalls,
  hmacHex,
  hookIdOf,
  lastConnectorSeq,
  resetStub,
  stub,
  untilCheckable,
  viaApp,
  type ProjectCredential,
  type SourceHook,
} from '../../lib/connectors.ts';
import { APP, RUN } from '../../lib/env.ts';
import { pendingSuggestion, stubCalls, suggestions } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

/** The stub's Jira site as the backend reaches it inside the compose network. */
const SITE = 'http://connector-stub:8080/jira';

const jade = new Api('jade');
let team = '';
let projectId = '';
let sourceId = '';
let docId = '';
let sectionId = '';
const sourcePath = (id: string) => `/workspaces/${team}/projects/${projectId}/sources/${id}`;
const credentials = () => jade.get<ProjectCredential[]>(`/workspaces/${team}/projects/${projectId}/credentials`);

test.beforeAll(async () => {
  await jade.provision();
  team = (await jade.createTeam(`Jira ${RUN}`)).slug;
  projectId = (await jade.project(team, 'Jira E2E')).id;
  await resetStub('jira');
});

test('connecting Jira in the browser checks the token at the site', async ({ browser }) => {
  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.connectors.available).toContain('Jira');

  const { page } = await signIn(browser, 'jade', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-jira').click();
  const fill = async (token: string, site: string) => {
    await page.getByTestId('connect-token-input').fill(token);
    await page.locator('#connect-meta-site').fill(site);
    await page.locator('#connect-meta-flavor').selectOption('cloud');
    await page.locator('#connect-meta-email').fill('stub@example.org');
    await page.getByTestId('connect-token-submit').click();
  };

  await fill('not-the-token', SITE);
  await expect(page.getByTestId('connect-token-error')).toHaveText("Jira didn't accept this token.");

  const refused = await jade.call('PUT', `/workspaces/${team}/projects/${projectId}/credentials/jira`, {
    token: 'stub-jira-token',
    metadata: { site: 'https://10.0.0.5', flavor: 'datacenter' },
  });
  expect(refused.status, 'a private address outside Sources:Outbound:AllowedHosts').toBe(400);
  expect(refused.text).toContain('metadata.site');

  await fill('stub-jira-token', SITE);
  await expect(page.getByTestId('connect-account-dialog')).toBeHidden();
  await expect(page.getByTestId('account-label').filter({ hasText: 'Jira (connector-stub)' })).toBeVisible();
  expect(await credentials()).toContainEqual(expect.objectContaining({ provider: 'jira', kind: 'Token', account: 'connector-stub', status: 'Active' }));
});

test('a JQL source fills a section with the issues, through one signed search', async () => {
  const since = await lastConnectorSeq('jira');
  sourceId = (
    await jade.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Jira',
      name: 'Sprint (Jira)',
      connectionConfig: JSON.stringify({ jql: 'project = ENG ORDER BY updated DESC', maxItems: 20, fields: ['labels'] }),
      checkInterval: 'Manual',
    })
  ).id;
  const doc = await jade.createDocument(team, projectId, `Sprint status ${RUN}`, '# Sprint status\n\nStatus goes here.\n');
  docId = doc.id;
  sectionId = (
    await jade.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      title: 'This sprint',
      instruction: 'Summarize the open issues.',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythm: { kind: 'OnChange', timezone: 'UTC' },
      inputs: [{ kind: 'Source', sourceId, name: 'Sprint (Jira)', enabled: true }],
      placement: {},
    })
  ).id;
  await pendingSuggestion(jade, team, docId, sectionId);

  const prompt = (await stubCalls({ section: sectionId })).at(-1)?.prompt ?? '';
  expect(prompt).toContain('| Key | Summary | Status | Assignee | Updated | labels |');
  expect(prompt).toContain('| ENG-3 | Export the sprint report as CSV | In Progress | Mia Krystof |');
  const calls = await connectorCalls('jira', since);
  expect(calls.map((c) => `${c.method} ${c.path} ${c.auth?.scheme}`)).toContain('POST /jira/rest/api/3/search/jql Basic');
  expect(JSON.stringify(calls)).not.toContain('stub-jira-token');
});

test('a Jira-mode hook brings a check within 15 s and a new suggestion; a replay and a wrong signature bring none', async () => {
  const first = (await suggestions(jade, team, docId, 'Pending')).find((s) => s.sectionId === sectionId)!;
  const put = await jade.call<SourceHook>('PUT', `${sourcePath(sourceId)}/hook`, { mode: 'Jira', enabled: true });
  expect(put.status).toBe(201);
  expect(put.json).toMatchObject({ mode: 'Jira', instructions: 'jira', urlWithToken: null });
  const hook = put.json;
  await untilCheckable(sourceId);
  const before = checkJobs(sourceId).length;

  const changed = await stub('/_jira/issue', { key: 'ENG-2', status: 'Done', deliver: { hookId: hookIdOf(hook), secret: hook.secret, repeat: 2 } });
  expect(changed.deliveries.map((d: { status: number }) => d.status), 'nginx and the API accepted both').toEqual([200, 200]);
  await expect.poll(() => checkJobs(sourceId).slice(before), { timeout: 15_000 }).toContain('Webhook:Done');
  await expect
    .poll(async () => (await suggestions(jade, team, docId, 'Pending')).find((s) => s.sectionId === sectionId)?.id, { timeout: 90_000 })
    .not.toBe(first.id);
  expect((await stubCalls({ section: sectionId })).at(-1)?.prompt).toContain('| ENG-2 | Sprint board loads slowly | Done |');
  expect(checkJobs(sourceId).slice(before).filter((j) => j.startsWith('Webhook:')), 'the repeated delivery asked for nothing').toHaveLength(1);

  // A delivery replayed once its check is done and the source may be checked again: still nothing.
  const body = JSON.stringify({ webhookEvent: 'jira:issue_updated', issue: { key: 'ENG-1' } });
  const signed = (id: string) => ({
    'Content-Type': 'application/json',
    'X-Hub-Signature': `sha256=${hmacHex(hook.secret!, body)}`,
    'X-Atlassian-Webhook-Identifier': id,
  });
  await untilCheckable(sourceId);
  const once = checkJobs(sourceId).length;
  expect((await fetch(viaApp(hook.url), { method: 'POST', headers: signed(`replay-${RUN}`), body })).status).toBe(200);
  await expect.poll(() => checkJobs(sourceId).slice(once), { timeout: 15_000 }).toContain('Webhook:Done');
  await untilCheckable(sourceId);
  const settled = checkJobs(sourceId).length;
  expect((await fetch(viaApp(hook.url), { method: 'POST', headers: signed(`replay-${RUN}`), body })).status).toBe(200);
  await new Promise((r) => setTimeout(r, 3000));
  expect(checkJobs(sourceId), 'the replayed delivery asked for nothing').toHaveLength(settled);

  const forged = await fetch(viaApp(hook.url), {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Hub-Signature': `sha256=${'0'.repeat(64)}`, 'X-Atlassian-Webhook-Identifier': `forged-${RUN}` },
    body,
  });
  expect(forged.status).toBe(404);
  expect(await forged.json()).toMatchObject({ type: 'not-found' });
});

test('a 401 from Jira fails the check and the account shows Reconnect', async ({ browser }) => {
  await stub('/_fail', { provider: 'jira', path: '/jira/rest/api/3/search/jql', status: 401, times: 1 });

  const checked = await jade.call<{ outcome: string }>('POST', `${sourcePath(sourceId)}/check`);
  expect(checked.status).toBe(202);
  const latestError = () => psql(`select coalesce(error, '') from source_snapshots where source_id = '${sourceId}' order by fetched_at desc limit 1`);
  await expect.poll(latestError, { timeout: 30_000 }).toBe("Jira (connector-stub) isn't connected any more. Connect it again.");
  expect((await credentials()).find((c) => c.provider === 'jira')?.status).toBe('NeedsReconnect');

  const { page } = await signIn(browser, 'jade', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  await expect(page.getByTestId('account-row').filter({ hasText: 'Jira (connector-stub)' })).toContainText(/Reconnect/);
});
