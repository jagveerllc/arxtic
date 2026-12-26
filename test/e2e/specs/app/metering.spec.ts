// Section runs metered as ai_tokens in Accounts: a run reserves before it is queued and commits what the stub model
// reported (1,000 + 200 tokens per call, C15); a workspace with too little left answers 402 usage-limit before anything is
// queued; Accounts being down answers 503 usage-unavailable; a Viewer is 403.
import { expect, test } from '@playwright/test';
import { accounts } from '../../lib/accounts.ts';
import { Api, type Workspace } from '../../lib/api.ts';
import { RUN } from '../../lib/env.ts';
import { lastStubSeq, stubCalls, type LiveSection } from '../../lib/live.ts';

test.describe.configure({ mode: 'serial' });

type UsageCall = { method: string; path: string; body: Record<string, unknown> };
/** What the app asked of Accounts for the team so far: its reservations and what became of them. */
async function usageCalls(): Promise<UsageCall[]> {
  const calls = (await accounts<UsageCall[]>('GET', '/requests')).filter((c) => c.path.startsWith('/v1/usage/'));
  const first = calls.findIndex((c) => c.body['workspaceId'] === team.externalId);
  return first < 0 ? [] : calls.slice(first);
}
/** What the team has left, in tokens; null is unlimited. */
const setUsage = (usage: number | null) => accounts('PATCH', `/workspaces/${team.externalId}`, { usage });

const mel = new Api('mel'); // Owner
const moe = new Api('moe'); // Viewer
let team: Workspace;
let projectId = '';
let sectionId = '';

test.beforeAll(async () => {
  await Promise.all([mel, moe].map((person) => person.provision()));
  team = await mel.createTeam(`Metered ${RUN}`);
  await mel.setMember(team.slug, moe, 'viewer');
});

test.afterAll(() => accounts('DELETE', '/outage'));

test('a section run reserves ai_tokens for the workspace before it is queued, and commits what the model used', async () => {
  projectId = (await mel.project(team.slug, 'Cloud roadmap')).id;
  const source = await mel.post<{ id: string }>(`/workspaces/${team.slug}/projects/${projectId}/sources`, {
    connectorType: 'Manual',
    name: 'Cloud prices',
    connectionConfig: 'Cloud Starter costs $15 per month.',
  });
  const doc = await mel.createDocument(team.slug, projectId, 'Metered', '# Metered\n\nIntro.');
  const seq = await lastStubSeq();
  const created = await mel.call<LiveSection>('POST', `/workspaces/${team.slug}/documents/${doc.id}/sections`, {
    title: 'Prices',
    instruction: 'The current prices.',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange' },
    inputs: [{ kind: 'Source', sourceId: source.id }],
    placement: {},
  });
  expect(created.status).toBe(201);
  sectionId = created.json.id;
  // The first fill is queued with the section; Update now merges into it or follows it.
  expect((await mel.call('POST', `/workspaces/${team.slug}/sections/${sectionId}/run`)).status).toBe(202);

  let calls: UsageCall[] = [];
  await expect
    .poll(async () => (calls = await usageCalls()).some((c) => c.path.endsWith('/commit')), { timeout: 90_000 })
    .toBe(true);
  const reserve = calls.find((c) => c.path === '/v1/usage/reservations')!;
  expect(reserve.body).toMatchObject({ workspaceId: team.externalId, product: 'arxtic', meter: 'ai_tokens' });
  expect(reserve.body['quantity'] as number).toBeGreaterThan(0);
  expect(reserve.body['idempotencyKey']).toBeTruthy();
  expect(reserve.body['accountSub']).toBeTruthy();

  // The commit is what the stub model reported: 1,000 + 200 tokens for each call the run made.
  expect((await stubCalls({ section: sectionId, since: seq })).length).toBeGreaterThanOrEqual(1);
  const commit = calls.find((c) => c.path.endsWith('/commit'))!;
  expect(commit.body['quantity'] as number).toBeGreaterThan(0);
  expect((commit.body['quantity'] as number) % 1200).toBe(0);
});

test('a workspace with too little left answers 402 usage-limit with the account links, before anything is queued', async () => {
  await idle();
  await setUsage(10);
  const seq = await lastStubSeq();
  const r = await mel.call<{ type: string; links?: Record<string, string> }>('POST', `/workspaces/${team.slug}/sections/${sectionId}/run`);
  expect(r.status).toBe(402);
  expect(r.json.type).toBe('usage-limit');
  expect(r.json.links?.['usage']).toContain('/usage');
  await new Promise((resolve) => setTimeout(resolve, 3000));
  expect(await stubCalls({ section: sectionId, since: seq }), 'no model call').toEqual([]);
  await setUsage(null);
});

/** Waits until the section has no run going, so the next request starts a job of its own. */
async function idle(): Promise<void> {
  await expect
    .poll(async () => (await mel.get<LiveSection>(`/workspaces/${team.slug}/sections/${sectionId}`)).state, { timeout: 90_000 })
    .not.toBe('Running');
  await new Promise((resolve) => setTimeout(resolve, 2000));
}

test('with Accounts down, nothing starts and the answer is 503 usage-unavailable', async () => {
  await idle();
  await accounts('PUT', '/outage', {});
  // With nothing queued for the section (idle above), the reservation comes first, and it can't be made.
  const down = await mel.call<{ type: string }>('POST', `/workspaces/${team.slug}/sections/${sectionId}/run`);
  await accounts('DELETE', '/outage');
  expect([down.status, down.json.type]).toEqual([503, 'usage-unavailable']);
});

test('a Viewer cannot start metered runs', async () => {
  expect((await moe.call('POST', `/workspaces/${team.slug}/sections/${sectionId}/run`)).status).toBe(403);
});
