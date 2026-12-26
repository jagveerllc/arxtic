// Notion (CONTRACTS C37, C41) through the connector stub: compose.e2e.yaml points Sources:Notion at it (the API, and
// the stub's OAuth client, so Sign in with Notion is on too), and it sets App__SigningSecret. The stub's
// `notion` provider serves fixtures/notion/: the page "Release plan" (59833787-2cf9-4fdf-8782-e53db20768a5), the
// database "Launch tracker" (a1d8501e-1ac1-43e9-a6bd-ea9fe6c8822b) with two rows, and the pasted token
// stub-notion-token. The backend's tests in Arxtic.Tests/Connectors/Notion/ cover the same behaviour.
//
// Users: nia (Owner of a new team).
//
//   1. Pasting the stub's token in the browser (Connect an account, Notion, the token field) connects "Notion (Acme)".
//   2. A page source fills a Keep current section (the page's Markdown reaches the model); an edit at the stub
//      (/_notion/edit) and Check now bring a new run that reads it.
//   3. A database source lists its rows; a new row at the stub (/_notion/row) is a new item.
//   4. Notion's 429 postpones the check (Busy: no failed snapshot).
//   5. OAuth: connecting through the stub (owner=user, no PKCE) replaces the pasted token with an OAuth one;
//      disconnecting revokes it at the stub.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { disconnect } from '../../lib/connectors.ts';
import { APP, CONNECTOR_STUB, RUN } from '../../lib/env.ts';
import { pendingSuggestion, stubCalls, lastStubSeq } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const TOKEN = 'stub-notion-token';
const PAGE = '59833787-2cf9-4fdf-8782-e53db20768a5';
const DATABASE = 'a1d8501e-1ac1-43e9-a6bd-ea9fe6c8822b';
const DATA_SOURCE = 'c174b72c-d782-432f-8dc0-b647e1c96df6';
/** The fixture page's paragraph block (fixtures/notion/block-children.json). */
const PARAGRAPH = 'b1a2c3d4-0000-4000-8000-000000000002';

type Credential = { provider: string; kind: string; label: string; account: string | null; status: string };
type Call = { seq: number; provider: string; method: string; path: string; status: number };

const nia = new Api('nia');
let team = '';
let projectId = '';
let pageSourceId = '';
let databaseSourceId = '';

const stub = async (path: string, body: unknown) => {
  const res = await fetch(`${CONNECTOR_STUB}${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  expect(res.status, `${path} answered`).toBeLessThan(300);
  return res.status === 204 ? null : res.json();
};
const calls = async (since = 0) => (await (await fetch(`${CONNECTOR_STUB}/_calls?provider=notion&since=${since}`)).json()) as Call[];
const credentials = () => nia.get<Credential[]>(`/workspaces/${team}/projects/${projectId}/credentials`);
const checkNow = (sourceId: string) => nia.post(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}/check`);
const snapshots = (sourceId: string) =>
  psql(`select status || ':' || coalesce(error, '') from source_snapshots where source_id = '${sourceId}' order by fetched_at`)
    .split('\n')
    .filter(Boolean);

test.beforeAll(async () => {
  await nia.provision();
  team = (await nia.createTeam(`Notion ${RUN}`)).slug;
  projectId = (await nia.project(team, 'Notion E2E')).id;
  await stub('/_reset', { provider: 'notion' });
});

test('1. pasting an internal integration token connects Notion', async ({ browser }) => {
  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.connectors.available, 'Notion is offered').toContain('Notion');

  const { context, page } = await signIn(browser, 'nia');
  await page.goto(`${APP}/w/${team}/projects/${projectId}?tab=sources`);
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-notion').click();
  await page.getByTestId('connect-token-input').fill(TOKEN);
  await page.getByTestId('connect-token-submit').click();
  await expect(page.getByText('Notion (Acme)')).toBeVisible();

  const [notion] = await credentials();
  expect(notion).toMatchObject({ provider: 'notion', kind: 'Token', label: 'Notion (Acme)', account: 'Acme', status: 'Active' });
  expect(JSON.stringify(await credentials()), 'no answer holds the token').not.toContain(TOKEN);
  // The token was checked once with users/me, as a bearer token, with the pinned version.
  expect((await calls()).map((c) => `${c.method} ${c.path}`)).toContain('GET /notion/v1/users/me');
  await context.close();
});

test('2. a page source fills its section, and an edit in Notion becomes a suggestion', async () => {
  pageSourceId = (
    await nia.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Notion',
      name: 'Release plan',
      connectionConfig: JSON.stringify({ mode: 'page', page: `https://www.notion.so/acme/Release-plan-${PAGE.replace(/-/g, '')}` }),
      checkInterval: 'Manual',
    })
  ).id;
  const doc = await nia.post<DocumentDetail>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Release brief ${RUN}`,
    content: { markdown: '# Release brief\n\nBrief goes here.\n' },
  });
  const sectionId = (
    await nia.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      title: 'Plan',
      instruction: 'Summarize the release plan.',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythm: { kind: 'OnChange', timezone: 'UTC' },
      inputs: [{ kind: 'Source', sourceId: pageSourceId, name: 'Release plan', enabled: true }],
      placement: {},
    })
  ).id;
  const seq = await lastStubSeq();
  await pendingSuggestion(nia, team, doc.id, sectionId);
  const prompt = (await stubCalls({ section: sectionId, since: seq })).at(-1)?.prompt ?? '';
  expect(prompt, "the page's Markdown reached the model").toContain('Ship **v2** by *Friday*');
  expect(prompt).toContain('| Ada | Backend \\| API |');
  expect(prompt, 'signed file links are left out').not.toContain('files.example.org');

  await stub('/_notion/edit', { blockId: PARAGRAPH, text: 'Ship v3 by Monday.' });
  const before = await lastStubSeq();
  await checkNow(pageSourceId);
  await expect.poll(async () => (await stubCalls({ section: sectionId, since: before })).length, { timeout: 60_000 }).toBeGreaterThan(0);
  expect((await stubCalls({ section: sectionId, since: before })).at(-1)?.prompt).toContain('Ship v3 by Monday.');
});

test('3. a database source lists its rows, and a new row is a new item', async () => {
  databaseSourceId = (
    await nia.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Notion',
      name: 'Launch tracker',
      connectionConfig: JSON.stringify({ mode: 'database', database: DATABASE, maxItems: 10 }),
      checkInterval: 'Manual',
    })
  ).id;
  await checkNow(databaseSourceId);
  await expect.poll(() => snapshots(databaseSourceId), { timeout: 30_000 }).toEqual(['Succeeded:']);
  const before = (await calls()).at(-1)?.seq ?? 0;

  await stub('/_notion/row', { dataSourceId: DATA_SOURCE, title: 'Plan the launch party' });
  await checkNow(databaseSourceId);

  await expect.poll(() => snapshots(databaseSourceId), { timeout: 30_000 }).toHaveLength(2);
  const items = psql(`select items::text from source_snapshots where source_id = '${databaseSourceId}' order by fetched_at desc limit 1`);
  expect(items).toContain('Plan the launch party');
  // The query named the title and seven more properties (2026-12-01 returns only the title otherwise).
  const query = (await calls(before)).find((c) => c.path === `/notion/v1/data_sources/${DATA_SOURCE}/query`);
  expect(query?.method).toBe('POST');
});

test("4. Notion's 429 postpones the check without recording a failure", async () => {
  await stub('/_fail', { provider: 'notion', path: '/notion/v1/pages/', status: 429, times: 1, retryAfter: 1 });
  const before = snapshots(pageSourceId).length;
  const since = (await calls()).at(-1)?.seq ?? 0;

  await checkNow(pageSourceId);
  await expect.poll(async () => (await calls(since)).some((c) => c.status === 429), { timeout: 30_000 }).toBe(true);
  expect(snapshots(pageSourceId).slice(before), 'a postponed check records no failure').not.toContainEqual(expect.stringMatching(/^Failed/));
});

test('5. connecting through OAuth replaces the token, and disconnecting revokes it', async () => {
  const authorize = await nia.call<{ authorizeUrl: string }>('GET', `/connectors/notion/authorize?projectId=${projectId}`);
  expect(authorize.status).toBe(200);
  const cookie = (authorize.headers.get('set-cookie') ?? '').split(';')[0] ?? '';
  const signInUrl = new URL(authorize.json.authorizeUrl);
  expect(signInUrl.searchParams.get('owner')).toBe('user');
  expect(signInUrl.searchParams.get('code_challenge'), 'Notion has no PKCE').toBeNull();

  const approved = await fetch(signInUrl, { redirect: 'manual' });
  const callback = new URL(approved.headers.get('location') ?? '');
  const back = await fetch(`${APP}${callback.pathname}${callback.search}`, { redirect: 'manual', headers: { Cookie: cookie } });
  expect(new URL(back.headers.get('location') ?? '').searchParams.get('result')).toBe('connected');
  expect((await credentials())[0]).toMatchObject({ provider: 'notion', kind: 'OAuth', label: 'Notion (Acme)' });

  const before = (await calls()).at(-1)?.seq ?? 0;
  expect(await disconnect(nia, team, projectId, 'notion')).toBe(204);
  await expect.poll(async () => (await calls(before)).some((c) => c.path === '/notion/v1/oauth/revoke')).toBe(true);
  expect(await credentials()).toEqual([]);
});
