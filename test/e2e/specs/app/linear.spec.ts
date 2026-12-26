// Linear (CONTRACTS C39.2, C34.3, C33.5): an API key pasted, a filter source, a Linear-mode hook,
// and Sign in with Linear. compose.e2e.yaml's connector stub block points Sources:Linear at the stub and sets its OAuth
// client (stub-linear-client), which turns Sign in with Linear on. The stub's `linear` provider plays Linear: GraphQL
// with the API key lin_api_stub (sent bare) or an OAuth token (Bearer); `POST /_linear/issue` changes an issue and
// posts Linear's signed webhook through the frontend's nginx, with a webhookTimestamp in real time. The backend's
// LinearConnectorTests, LinearSignInTests, JiraLinearHookVerifierTests and JiraLinearApiTests cover the same rules.
//
// Users: lena (Owner of a new team).
//
//   1. Pasting a Linear API key connects the project as "Linear (Acme)"; a wrong key says so on the token field.
//   2. A filter source (team ENG, states In Progress and Todo) fills a section: the key is sent bare and never in the
//      stub's call log; raw GraphQL is refused; Done issues aren't in the prompt.
//   3. A Linear-mode hook with Linear's signing secret pasted: the stub moves ENG-10 back to In Progress and posts the
//      webhook twice, a CheckSource job (Webhook) runs within 15 s, and the next prompt has ENG-10; the second delivery
//      asks for nothing, and so does one replayed once the source may be checked again. A delivery whose
//      webhookTimestamp is two minutes old, or signed with another secret, is a 404.
//   4. A 429 from Linear postpones the check (no Failed snapshot).
//   5. Sign in with Linear in a second project: the stub's authorize page sends the browser back connected, kind OAuth;
//      disconnecting revokes the token at the stub.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import {
  checkJobs,
  connectorCalls,
  disconnect,
  hmacHex,
  hookIdOf,
  landedOn,
  landings,
  lastConnectorSeq,
  resetStub,
  stub,
  untilCheckable,
  viaApp,
  type ProjectCredential,
  type SourceHook,
} from '../../lib/connectors.ts';
import { RUN } from '../../lib/env.ts';
import { pendingSuggestion, stubCalls, suggestions } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const SIGNING_SECRET = `lin_wh_e2e_${RUN}`;

const lena = new Api('lena');
let team = '';
let projectId = '';
let sourceId = '';
let docId = '';
let sectionId = '';
const sourcePath = (id: string) => `/workspaces/${team}/projects/${projectId}/sources/${id}`;
const credentials = (project = projectId) => lena.get<ProjectCredential[]>(`/workspaces/${team}/projects/${project}/credentials`);

test.beforeAll(async () => {
  await lena.provision();
  team = (await lena.createTeam(`Linear ${RUN}`)).slug;
  projectId = (await lena.project(team, 'Linear E2E')).id;
  await resetStub('linear');
});

test('pasting a Linear API key connects the project as its organization', async ({ browser }) => {
  const { page } = await signIn(browser, 'lena', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-linear').click();
  await expect(page.getByTestId('connect-oauth-button'), 'the stack sets up Sign in with Linear').toBeVisible();

  await page.getByTestId('connect-token-input').fill('lin_api_wrong');
  await page.getByTestId('connect-token-submit').click();
  await expect(page.getByTestId('connect-token-error')).toHaveText("Linear didn't accept this token.");

  await page.getByTestId('connect-token-input').fill('lin_api_stub');
  await page.getByTestId('connect-token-submit').click();
  await expect(page.getByTestId('connect-account-dialog')).toBeHidden();
  await expect(page.getByTestId('account-label').filter({ hasText: 'Linear (Acme)' })).toBeVisible();
  expect(await credentials()).toContainEqual(expect.objectContaining({ provider: 'linear', kind: 'Token', account: 'Acme' }));
});

test('a filter source fills a section with the matching issues, the key sent bare', async () => {
  const since = await lastConnectorSeq('linear');
  sourceId = (
    await lena.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Linear',
      name: 'Sprint (Linear)',
      connectionConfig: JSON.stringify({ team: 'ENG', states: ['In Progress', 'Todo'], maxItems: 20 }),
      checkInterval: 'Manual',
    })
  ).id;
  const refused = await lena.call('POST', `/workspaces/${team}/projects/${projectId}/sources`, {
    connectorType: 'Linear',
    name: 'Raw',
    connectionConfig: JSON.stringify({ query: '{ users { nodes { email } } }' }),
  });
  expect(refused.status, 'raw GraphQL is refused').toBe(400);

  const doc = await lena.createDocument(team, projectId, `Sprint status ${RUN}`, '# Sprint status\n\nStatus goes here.\n');
  docId = doc.id;
  sectionId = (
    await lena.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      title: 'This sprint',
      instruction: 'Summarize the open issues.',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythm: { kind: 'OnChange', timezone: 'UTC' },
      inputs: [{ kind: 'Source', sourceId, name: 'Sprint (Linear)', enabled: true }],
      placement: {},
    })
  ).id;
  await pendingSuggestion(lena, team, docId, sectionId);

  const prompt = (await stubCalls({ section: sectionId })).at(-1)?.prompt ?? '';
  expect(prompt).toContain('| ID | Title | State | Assignee | Updated |');
  expect(prompt).toContain('| ENG-12 | Export the sprint report as CSV | In Progress | Mia Krystof |');
  expect(prompt, 'a Done issue is filtered out').not.toContain('ENG-10');
  const calls = await connectorCalls('linear', since);
  expect(calls.filter((c) => c.path === '/linear/graphql').map((c) => c.auth?.scheme)).toContain('');
  expect(JSON.stringify(calls)).not.toContain('lin_api_stub');
});

test('a Linear-mode hook brings a check within 15 s; a replay and a stale delivery bring none', async () => {
  const first = (await suggestions(lena, team, docId, 'Pending')).find((s) => s.sectionId === sectionId)!;
  const put = await lena.call<SourceHook>('PUT', `${sourcePath(sourceId)}/hook`, { mode: 'Linear', enabled: true, providerSecret: SIGNING_SECRET });
  expect(put.status).toBe(201);
  expect(put.json).toMatchObject({ mode: 'Linear', instructions: 'linear', secret: null, urlWithToken: null });
  const hook = put.json;
  const hookId = hookIdOf(hook);
  await untilCheckable(sourceId);
  const before = checkJobs(sourceId).length;

  const moved = await stub('/_linear/issue', { identifier: 'ENG-10', state: 'In Progress', deliver: { hookId, secret: SIGNING_SECRET, repeat: 2 } });
  expect(moved.deliveries.map((d: { status: number }) => d.status)).toEqual([200, 200]);
  await expect.poll(() => checkJobs(sourceId).slice(before), { timeout: 15_000 }).toContain('Webhook:Done');
  await expect
    .poll(async () => (await suggestions(lena, team, docId, 'Pending')).find((s) => s.sectionId === sectionId)?.id, { timeout: 90_000 })
    .not.toBe(first.id);
  expect((await stubCalls({ section: sectionId })).at(-1)?.prompt).toContain('| ENG-10 | Set up the sprint board | In Progress |');
  expect(checkJobs(sourceId).slice(before).filter((j) => j.startsWith('Webhook:')), 'the repeated delivery asked for nothing').toHaveLength(1);

  // A delivery replayed once its check is done and the source may be checked again: still nothing.
  const body = JSON.stringify({ action: 'update', type: 'Issue', data: { identifier: 'ENG-12' }, webhookTimestamp: Date.now() });
  const signed = { 'Content-Type': 'application/json', 'Linear-Signature': hmacHex(SIGNING_SECRET, body), 'Linear-Delivery': crypto.randomUUID() };
  await untilCheckable(sourceId);
  const once = checkJobs(sourceId).length;
  expect((await fetch(viaApp(hook.url), { method: 'POST', headers: signed, body })).status).toBe(200);
  await expect.poll(() => checkJobs(sourceId).slice(once), { timeout: 15_000 }).toContain('Webhook:Done');
  await untilCheckable(sourceId);
  const settled = checkJobs(sourceId).length;
  // Re-signed with a fresh timestamp, so only the delivery ID can refuse it.
  const again = JSON.stringify({ ...JSON.parse(body), webhookTimestamp: Date.now() });
  expect((await fetch(viaApp(hook.url), { method: 'POST', headers: { ...signed, 'Linear-Signature': hmacHex(SIGNING_SECRET, again) }, body: again })).status).toBe(200);

  const stale = await stub('/_linear/issue', { identifier: 'ENG-11', state: 'Done', deliver: { hookId, secret: SIGNING_SECRET, ageSeconds: 120 } });
  expect(stale.delivered.status, 'webhookTimestamp more than 60 s old').toBe(404);
  const wrong = await stub('/_linear/issue', { identifier: 'ENG-11', state: 'Todo', deliver: { hookId, secret: 'another-secret' } });
  expect(wrong.delivered.status).toBe(404);
  await new Promise((resolve) => setTimeout(resolve, 3_000));
  expect(checkJobs(sourceId), 'the replayed, stale and wrongly signed deliveries asked for nothing').toHaveLength(settled);
});

test('a 429 from Linear postpones the check without failing it', async () => {
  const failedBefore = psql(`select count(*) from source_snapshots where source_id = '${sourceId}' and status = 'Failed'`);
  await stub('/_fail', { provider: 'linear', path: '/linear/graphql', status: 429, times: 1, retryAfter: 120 });

  expect((await lena.call('POST', `${sourcePath(sourceId)}/check`)).status).toBe(202);
  await expect
    .poll(
      () =>
        psql(
          `select count(*) from "UpdateJobs" where "Kind" = 'CheckSource' and "TargetId" = '${sourceId}' and "Status" = 'Queued' and "ScheduledFor" > now() + interval '60 seconds'`
        ),
      { timeout: 30_000 }
    )
    .toBe('1');
  expect(psql(`select count(*) from source_snapshots where source_id = '${sourceId}' and status = 'Failed'`)).toBe(failedBefore);
});

test('Sign in with Linear connects a second project with OAuth, and disconnecting revokes it', async ({ browser }) => {
  const second = (await lena.project(team, 'Linear OAuth')).id;
  const { page } = await signIn(browser, 'lena', { path: `/w/${team}/projects/${second}?tab=sources` });
  const landed = landings(page);
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-linear').click();
  await page.getByTestId('connect-oauth-button').click();
  await landedOn(landed, /[?&]connector=linear&result=connected/);
  expect(await credentials(second)).toContainEqual(expect.objectContaining({ provider: 'linear', kind: 'OAuth', label: 'Linear (Acme)' }));

  // The first project's key is for the same organization, and access ends at Linear once no project uses it.
  const since = await lastConnectorSeq('linear');
  for (const id of [projectId, second]) expect(await disconnect(lena, team, id, 'linear')).toBe(204);
  await expect.poll(async () => (await connectorCalls('linear', since)).some((c) => c.path === '/linear/oauth/revoke')).toBe(true);
  expect(await credentials(second)).not.toContainEqual(expect.objectContaining({ provider: 'linear' }));
});
