// Source hooks (CONTRACTS C32, C34): a Token-mode hook on a source at the connector stub, through
// the frontend's nginx as a sender would post it. compose.e2e.yaml turns hooks on (Sources__Hooks__Enabled) and
// it sets App__SigningSecret, which hook secrets are encrypted with.
//
// The source is an API source on the stub's `example` provider (its items, with the fixed token stub-example-token);
// `POST /_example/item` adds an item and, with `deliver`, posts the hook. The same rules are covered in the backend's
// HookApiTests.
//
// Users: hana (Owner of a new team), ivo (a Viewer there).
//
//   1. A Token-mode hook: the stub adds an item and posts the hook, a CheckSource job (trigger Webhook) runs within
//      15 s of the source being checkable again (Sources:Hooks:MinSecondsBetweenChecks after its last check), and the Keep current section reading the source gets a new suggestion. The same for a web page source
//      at the stub: the page changes, its hook brings a check, and the next run's prompt has the new text.
//   2. Every refusal is the same 404: a wrong token in the header and the path, an unknown hook, no proof, and
//      the old URL and secret once the hook is rotated (the new ones work).
//   3. A source that no active section reads isn't checked: 200, and no job.
//   4. nginx: /api/hooks/ answers with Cache-Control no-store and no body, and isn't in the frontend's access log.
//   5. A Viewer can't read or make hooks or ask for a check (403); Check now works for an Owner (202).
import { execFileSync } from 'node:child_process';
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { checkJobs, hookIdOf, resetStub, stub, untilCheckable, viaApp, type SourceHook } from '../../lib/connectors.ts';
import { APP, PROJECT, RUN } from '../../lib/env.ts';
import { pendingSuggestion, stubCalls, suggestions } from '../../lib/live.ts';

test.describe.configure({ mode: 'serial' });

/** The example provider's items, as the backend fetches them inside the compose network, with its fixed token. */
const ITEMS = { url: 'http://connector-stub:8080/example/api/items', headers: { Authorization: 'Bearer stub-example-token' } };

const hana = new Api('hana');
const ivo = new Api('ivo');
let team = '';
let projectId = '';
let feedId = '';
let unreadId = '';
const sourcePath = (id: string) => `/workspaces/${team}/projects/${projectId}/sources/${id}`;
const post = (url: string, headers: Record<string, string> = {}, body = '{}') =>
  fetch(viaApp(url), { method: 'POST', headers: { 'Content-Type': 'application/json', ...headers }, body });

/** Adds an item at the stub; with `deliver`, the stub posts the hook to Arxtic through nginx (Token mode). */
const addItem = (title: string, text: string, deliver?: { hookId: string; secret: string }) =>
  stub('/_example/item', { title, text, deliver: deliver && { ...deliver, mode: 'token' } }) as Promise<{ delivered?: { status: number } }>;

/** A project reads an address once, so each source has its own. */
const apiSource = (name: string, query = '') =>
  hana.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
    connectorType: 'Api',
    name,
    connectionConfig: JSON.stringify({ ...ITEMS, url: ITEMS.url + query }),
    checkInterval: 'Manual',
  });

test.beforeAll(async () => {
  await hana.provision();
  await ivo.provision();
  team = (await hana.createTeam(`Hooks ${RUN}`)).slug;
  await hana.setMember(team, ivo, 'viewer');
  projectId = (await hana.project(team, 'Hooks E2E')).id;
  await resetStub('example');
  feedId = (await apiSource('Pricing feed')).id;
  unreadId = (await apiSource('Nobody reads this', '?unread=1')).id;
});

test('a token hook brings a check, and the section reading the source gets a suggestion from the new text', async () => {
  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.hooks).toBe(true);

  const doc = await hana.post<DocumentDetail>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Hooked ${RUN}`,
    content: { markdown: '# Pricing\n\nPrices go here.\n' },
  });
  const created = await hana.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Pricing',
    instruction: 'Keep the prices current.',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    inputs: [{ kind: 'Source', sourceId: feedId, name: 'Pricing feed', enabled: true }],
    placement: {},
  });
  // The first fill reads the items as they are; wait for it before adding one.
  const first = await pendingSuggestion(hana, team, doc.id, created.id);

  const put = await hana.call<SourceHook>('PUT', `${sourcePath(feedId)}/hook`, { mode: 'Token', enabled: true });
  expect(put.status).toBe(201);
  const hook = put.json;
  expect(hook).toMatchObject({ mode: 'Token', enabled: true, instructions: 'header' });
  expect(hook.secret).toMatch(/^[A-Za-z0-9_-]{43}$/);
  expect(hook.url).toMatch(/\/api\/hooks\/s\/[A-Za-z0-9_-]{22}$/);
  expect(hook.urlWithToken).toBe(`${hook.url}/${hook.secret}`);
  const listed = await hana.get<{ id: string; hook: { mode: string; enabled: boolean } | null }[]>(`/workspaces/${team}/projects/${projectId}/sources`);
  expect(listed.find((s) => s.id === feedId)?.hook).toMatchObject({ mode: 'Token', enabled: true });
  // The list never carries the URL or the secret.
  expect(JSON.stringify(listed)).not.toContain(hook.secret!);

  await untilCheckable(feedId);
  const before = checkJobs(feedId).length;
  const added = await addItem('Starter is now $19', 'Starter costs $19 per month.', { hookId: hookIdOf(hook), secret: hook.secret! });
  expect(added.delivered?.status, 'nginx and the API accepted the hook').toBe(200);
  await expect.poll(() => checkJobs(feedId).slice(before), { timeout: 15_000 }).toContain('Webhook:Done');

  // A new suggestion, from the run the check brought (it supersedes the first fill's).
  await expect
    .poll(async () => (await suggestions(hana, team, doc.id, 'Pending')).find((x) => x.sectionId === created.id)?.id, { timeout: 90_000 })
    .not.toBe(first.id);
});

test('a web page source: the page changes, its hook brings a check, and the next run reads the new text', async () => {
  await stub('/_example/page', { name: `hooked${RUN}`, html: '<html><body><main><h1>Plans</h1><p>Starter costs $10 per month.</p></main></body></html>' });
  const pageId = (
    await hana.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'WebPage',
      name: 'Plans page',
      connectionConfig: JSON.stringify({ url: `http://connector-stub:8080/example/pages/hooked${RUN}` }),
      checkInterval: 'Manual',
    })
  ).id;
  const doc = await hana.createDocument(team, projectId, `Plans ${RUN}`, '# Plans\n\nPlans go here.\n');
  const created = await hana.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Plans',
    instruction: 'Keep the plans current.',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    inputs: [{ kind: 'Source', sourceId: pageId, name: 'Plans page', enabled: true }],
    placement: {},
  });
  const first = await pendingSuggestion(hana, team, doc.id, created.id);
  expect((await stubCalls({ section: created.id })).at(-1)?.prompt).toContain('Starter costs $10 per month.');

  const hook = (await hana.call<SourceHook>('PUT', `${sourcePath(pageId)}/hook`, { mode: 'Token', enabled: true })).json;
  await stub('/_example/page', { name: `hooked${RUN}`, html: '<html><body><main><h1>Plans</h1><p>Starter costs $12 per month.</p></main></body></html>' });
  await untilCheckable(pageId);
  const before = checkJobs(pageId).length;
  const res = await post(hook.url, { Authorization: `Bearer ${hook.secret}` });
  expect(res.status).toBe(200);
  await expect.poll(() => checkJobs(pageId).slice(before), { timeout: 15_000 }).toContain('Webhook:Done');
  await expect
    .poll(async () => (await suggestions(hana, team, doc.id, 'Pending')).find((x) => x.sectionId === created.id)?.id, { timeout: 90_000 })
    .not.toBe(first.id);
  expect((await stubCalls({ section: created.id })).at(-1)?.prompt).toContain('Starter costs $12 per month.');
});

test('every refusal is the same 404, the old URL and secret included once rotated', async () => {
  const hook = await hana.get<SourceHook>(`${sourcePath(feedId)}/hook`);
  const unknown = hook.url.replace(/[A-Za-z0-9_-]{22}$/, 'AAAAAAAAAAAAAAAAAAAAAA');
  const refusals = [
    await post(hook.url, { Authorization: 'Bearer wrong' }),
    await post(hook.url, { 'X-Arxtic-Hook-Token': `${hook.secret}x` }),
    await post(`${hook.url}/wrong`),
    await post(unknown, { Authorization: `Bearer ${hook.secret}` }),
    await post(hook.url),
  ];
  expect(refusals.map((r) => r.status)).toEqual(refusals.map(() => 404));
  const answers = await Promise.all(refusals.map(async (r) => ({ ...(await r.json()), traceId: null })));
  expect(answers[0]).toMatchObject({ type: 'not-found' });
  for (const answer of answers) expect(answer).toEqual(answers[0]);

  const rotated = await hana.post<SourceHook>(`${sourcePath(feedId)}/hook/rotate`);
  expect(rotated.url).not.toBe(hook.url);
  expect(rotated.secret).not.toBe(hook.secret);
  expect((await post(hook.urlWithToken!)).status).toBe(404);
  expect((await post(rotated.url, { 'X-Arxtic-Hook-Token': hook.secret! })).status).toBe(404);
  expect((await post(rotated.urlWithToken!)).status).toBe(200);
});

test('a source that no section reads is not checked', async () => {
  const hook = (await hana.call<SourceHook>('PUT', `${sourcePath(unreadId)}/hook`, { mode: 'Token', enabled: true })).json;
  const res = await post(hook.url, { 'X-Arxtic-Hook-Token': hook.secret! });

  expect(res.status).toBe(200);
  await new Promise((r) => setTimeout(r, 3000));
  expect(checkJobs(unreadId)).toEqual([]);
});

test('nginx: an empty no-store answer, and nothing in the access log', async () => {
  const hook = await hana.get<SourceHook>(`${sourcePath(feedId)}/hook`);
  // A request nginx does log, without its query, so the log below is known to be on.
  expect((await fetch(`${APP}/hooks-probe-${RUN}?code=hidden`)).status).toBe(200);
  const res = await post(hook.url, { 'X-Arxtic-Hook-Token': hook.secret! });

  expect(res.status).toBe(200);
  expect(await res.text()).toBe('');
  expect(res.headers.get('cache-control')).toContain('no-store');
  // The API answers a path in any case, so the log keeps none of them.
  expect((await post(hook.url.replace('/api/hooks/', '/api/Hooks/'), { 'X-Arxtic-Hook-Token': hook.secret! })).status).toBe(200);
  const logs = execFileSync('docker', ['logs', '--since', '2m', `${PROJECT}-frontend-1`], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
  expect(logs).toContain(`GET /hooks-probe-${RUN}?... HTTP/1.1`);
  expect(logs.toLowerCase()).not.toContain('/api/hooks/');
  expect(logs).not.toContain(hook.secret!);
});

test('a Viewer cannot see or make hooks; Check now works for a member', async () => {
  expect((await ivo.call('GET', `${sourcePath(feedId)}/hook`)).status).toBe(403);
  expect((await ivo.call('PUT', `${sourcePath(unreadId)}/hook`, { mode: 'Token' })).status).toBe(403);
  expect((await ivo.call('POST', `${sourcePath(feedId)}/check`)).status).toBe(403);

  const check = await hana.call<{ outcome: string; jobId: string }>('POST', `${sourcePath(unreadId)}/check`);
  expect(check.status).toBe(202);
  expect(check.json.outcome).toMatch(/^(Queued|Merged)$/);
  await expect.poll(() => checkJobs(unreadId), { timeout: 15_000 }).toContain('Manual:Done');
});
