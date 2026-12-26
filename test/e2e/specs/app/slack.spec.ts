// Slack (CONTRACTS C38, C41) through the connector stub: compose.e2e.yaml points Sources:Slack at it (the Web API, the
// browser's authorize page, the stub's client and Sources__Slack__SigningSecret=stub-slack-signing-secret) and turns
// hooks on (the Slack app's Events hook is off without them); the stub's ARXTIC_HOOK_BASE is the frontend, so its
// deliveries pass nginx's /api/hooks/. The stub's `slack` provider serves fixtures/slack/: team Acme (T0STUB0001, domain
// acme-stub), channel #launch (C0STUB0001), the bot token xoxb-stub-bot-token; its messages' times follow the real
// clock (the newest an hour before the stub started or was reset), so a 7-day window holds them. The backend's tests in
// Arxtic.Tests/Connectors/Slack/ cover the same behaviour.
//
// Users: sven (Owner of a new team).
//
//   1. Pasting the stub's bot token in the browser connects "Slack (Acme)"; a user token (xoxp-) is refused.
//   2. A channel source fills a Keep current section: mrkdwn became Markdown and display names, no bot or join messages.
//   3. Events: the URL check answers its challenge; a message posted at the stub with `deliver` reaches
//      POST /api/hooks/slack (signed, through nginx), is answered 200 (Slack's success), and brings a check within 10 s
//      of the source being checkable again, and so a run that reads it.
//   4. A replayed event, one signed 10 minutes ago, a wrong signature and another channel bring no check.
//   5. An unchanged channel is NotModified (one history call, limit=1); the bot token never appears in /_calls or an
//      answer.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { APP, CONNECTOR_STUB, RUN } from '../../lib/env.ts';
import { lastStubSeq, pendingSuggestion, stubCalls } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';
import { untilCheckable } from '../../lib/connectors.ts';

test.describe.configure({ mode: 'serial' });

const TOKEN = 'xoxb-stub-bot-token';
const SIGNING_SECRET = 'stub-slack-signing-secret';
const CHANNEL = 'C0STUB0001';

type Call = { seq: number; provider: string; method: string; path: string; query: Record<string, string>; status: number };

const sven = new Api('sven');
let team = '';
let projectId = '';
let sourceId = '';
let docId = '';
let sectionId = '';

const stub = async (path: string, body: unknown) => {
  const res = await fetch(`${CONNECTOR_STUB}${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  expect(res.status, `${path} answered`).toBeLessThan(300);
  return res.status === 204 ? null : res.json();
};
const calls = async (since = 0) => (await (await fetch(`${CONNECTOR_STUB}/_calls?provider=slack&since=${since}`)).json()) as Call[];
const checkJobs = () =>
  psql(`select "Trigger" || ':' || "Status" from "UpdateJobs" where "Kind" = 'CheckSource' and "TargetId" = '${sourceId}' order by "CreatedAtUtc"`)
    .split('\n')
    .filter(Boolean);

test.beforeAll(async () => {
  await sven.provision();
  team = (await sven.createTeam(`Slack ${RUN}`)).slug;
  projectId = (await sven.project(team, 'Slack E2E')).id;
  await stub('/_reset', { provider: 'slack' });
  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.hooks, 'Sources__Hooks__Enabled=true on this stack').toBe(true);
});

test('1. pasting the bot token connects Slack; a user token is refused', async ({ browser }) => {
  const refused = await sven.call('PUT', `/workspaces/${team}/projects/${projectId}/credentials/slack`, { token: 'xoxp-a-user-token' });
  expect(refused.status).toBe(422);
  expect(refused.text).not.toContain('xoxp-a-user-token');

  const { context, page } = await signIn(browser, 'sven');
  await page.goto(`${APP}/w/${team}/projects/${projectId}?tab=sources`);
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-slack').click();
  await page.getByTestId('connect-token-input').fill(TOKEN);
  await page.getByTestId('connect-token-submit').click();
  await expect(page.getByText('Slack (Acme)')).toBeVisible();

  const listed = await sven.call('GET', `/workspaces/${team}/projects/${projectId}/credentials`);
  expect(listed.json).toContainEqual(expect.objectContaining({ provider: 'slack', kind: 'Token', label: 'Slack (Acme)', account: 'acme-stub' }));
  expect(listed.text).not.toContain(TOKEN);
  await context.close();
});

test('2. a channel source fills its section from the channel, as Markdown with display names', async () => {
  sourceId = (
    await sven.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Slack',
      name: '#launch',
      connectionConfig: JSON.stringify({ channel: '#launch' }),
      checkInterval: 'Manual',
    })
  ).id;
  const doc = await sven.post<DocumentDetail>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Team digest ${RUN}`,
    content: { markdown: '# Team digest\n\nDigest goes here.\n' },
  });
  docId = doc.id;
  sectionId = (
    await sven.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      title: 'This week in #launch',
      instruction: 'Summarize the channel.',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythm: { kind: 'OnChange', timezone: 'UTC' },
      inputs: [{ kind: 'Source', sourceId, name: '#launch', enabled: true }],
      placement: {},
    })
  ).id;
  const seq = await lastStubSeq();
  await pendingSuggestion(sven, team, docId, sectionId);

  const prompt = (await stubCalls({ section: sectionId, since: seq })).at(-1)?.prompt ?? '';
  expect(prompt).toContain('**Launch** is *on* for ~~Friday~~ Monday');
  expect(prompt).toContain('[the plan](https://example.org/plan)');
  expect(prompt, 'a mention shows the display name').toContain('tell @Lin Chen in #launch');
  expect(prompt).not.toContain('Deployed build 42');
  expect(prompt).not.toContain('has joined');
  expect(prompt, 'never an email address').not.toContain('@example.org>');
});

test('3. a message event reaches the app hook and brings a check, then a suggestion', async () => {
  const verified = await stub('/_slack/verify', { secret: SIGNING_SECRET });
  expect(verified.status).toBe(200);
  expect(JSON.parse(verified.body)).toEqual({ challenge: verified.challenge });

  const jobs = checkJobs().length;
  const seq = await lastStubSeq();
  const message = await stub('/_slack/message', { channel: CHANNEL, user: 'U0ADA00001', text: 'The launch moves to *Tuesday*.', deliver: { secret: SIGNING_SECRET } });
  expect(message.delivered.status, 'Slack asks for a 200 for each event received').toBe(200);

  await expect.poll(() => checkJobs().slice(jobs), { timeout: 10_000 }).toContainEqual(expect.stringMatching(/^Webhook:/));
  await expect.poll(async () => (await stubCalls({ section: sectionId, since: seq })).length, { timeout: 60_000 }).toBeGreaterThan(0);
  expect((await stubCalls({ section: sectionId, since: seq })).at(-1)?.prompt).toContain('The launch moves to **Tuesday**.');
});

test('4. a replay, a stale signature and another channel bring no check', async () => {
  // Once the last check is done and the source may be checked at once, any request that slipped through would show as
  // a new job (rather than merge into a queued one).
  await expect.poll(() => checkJobs().filter((j) => /:(Queued|Running)$/.test(j)), { timeout: 60_000 }).toEqual([]);
  await untilCheckable(sourceId);
  const jobs = checkJobs().length;

  const replay = await stub('/_slack/event', { deliver: { secret: SIGNING_SECRET } });
  expect(replay.delivered.status, 'a replay is accepted').toBe(200);
  const stale = await stub('/_slack/event', { eventId: 'Ev0STALE001', deliver: { secret: SIGNING_SECRET, timestamp: Math.floor(Date.now() / 1000) - 600 } });
  expect(stale.delivered.status, 'and a stale one refused').toBe(404);
  const wrong = await stub('/_slack/event', { eventId: 'Ev0WRONG001', deliver: { secret: 'not-the-secret' } });
  expect(wrong.delivered.status).toBe(404);
  const elsewhere = await stub('/_slack/message', { channel: 'G0STUB0002', user: 'U0ADA00001', text: 'Elsewhere.', deliver: { secret: SIGNING_SECRET } });
  expect(elsewhere.delivered.status).toBe(200);

  await new Promise((resolve) => setTimeout(resolve, 5_000));
  expect(checkJobs().slice(jobs), 'nothing asked for a check').toEqual([]);
});

test('5. an unchanged channel is NotModified, and the token never shows', async () => {
  const before = (await calls()).at(-1)?.seq ?? 0;

  await sven.post(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}/check`);

  await expect.poll(async () => (await calls(before)).length, { timeout: 20_000 }).toBeGreaterThan(0);
  await new Promise((resolve) => setTimeout(resolve, 3_000));
  const history = (await calls(before)).filter((c) => c.path === '/slack/api/conversations.history');
  expect(history, 'only the newest message is read').toHaveLength(1);
  expect(history[0]?.query['limit']).toBe('1');
  expect(JSON.stringify(await calls()), 'the call log shows a hash, never the token').not.toContain(TOKEN);
});
