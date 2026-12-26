// Inbound email (CONTRACTS C40) through the connector stub's `mail` provider. compose.e2e.yaml turns it on for the
// stack: Sources__InboundEmail__Format=${INBOUND_EMAIL_FORMAT:-mailgun}, the address template "{token}@in.example.org",
// the secret stub-inbound-email-secret and the Mailgun signing key stub-mailgun-signing-key (fixed strings, not
// secrets); it sets App__SigningSecret, which addresses are kept encrypted with. The stub builds a
// message and posts it, in the format given, to ARXTIC_HOOK_BASE (the frontend's nginx) at /api/hooks/email, as
// Postmark, Mailgun or an MTA would. One format per stack: bring the stack up and run the spec with
// INBOUND_EMAIL_FORMAT=postmark or mime (exported to compose and to the test) to cover the others. `ses` can't be
// stubbed (SNS signs with Amazon's certificate); the backend's InboundEmail* tests cover it.
//
// Users: nora (Owner of a new team), otto (a Viewer there).
//
//   1. The Email connector is on: the catalog entry, an address for a new source (editors see
//      it in the sources list; Viewers don't).
//   2. A message the stub sends to the address passes nginx (200, empty), brings a CheckSource job (Webhook) within
//      15 s of the source being checkable, and the Add new items section reading the source gets one entry for it. Its
//      HTML is stored clean, and a remote image it names (at the stub, which the backend could reach) is never fetched.
//   3. Every drop is the same empty 200 and stores nothing: an unknown address, a sender outside allowedSenders, a
//      repeated Message-ID. A wrong secret or signing key is a 404; with mailgun, a replayed token carries
//      nothing and a stale timestamp is refused.
//   4. Rotating the address: the old one stops at once, the new one works; a Viewer can't rotate it.
//   5. A delivery over Sources:InboundEmail:MaxMessageBytes (10 MiB) is 413 from the API, through nginx's 16m.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { APP, CONNECTOR_STUB, RUN } from '../../lib/env.ts';
import { sections } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';
import { untilCheckable } from '../../lib/connectors.ts';

test.describe.configure({ mode: 'serial' });

const FORMAT = (process.env['INBOUND_EMAIL_FORMAT'] ?? 'mailgun') as 'mailgun' | 'postmark' | 'mime';
/** What the stub signs with, as compose.e2e.yaml sets it: a Mailgun key, else the Basic or bearer secret. */
const DELIVER = FORMAT === 'mailgun' ? { signingKey: 'stub-mailgun-signing-key' } : { secret: 'stub-inbound-email-secret' };
const WRONG = FORMAT === 'mailgun' ? { signingKey: 'not-the-key' } : { secret: 'not-the-secret-0123456789' };

type Source = { id: string; connectorType: string; inboundAddress?: string | null };

const nora = new Api('nora');
const otto = new Api('otto');
let team = '';
let projectId = '';
let sourceId = '';
let address = '';
let docId = '';
let sectionId = '';
const sourcesPath = () => `/workspaces/${team}/projects/${projectId}/sources`;

/** The stub sends a message to Arxtic; answers what Arxtic answered. */
async function send(mail: Record<string, unknown>, deliver: Record<string, unknown> = DELIVER) {
  const res = await fetch(`${CONNECTOR_STUB}/_mail/send`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ from: 'ada@example.org', fromName: 'Ada Lovelace', subject: `Update ${RUN}`, text: 'Revenue grew 12%.',
      format: FORMAT, ...mail, deliver }),
  });
  expect(res.status, 'the stub sent it').toBe(201);
  return (await res.json()) as { messageId: string; delivered: { status: number } };
}

const checkJobs = (id: string) =>
  psql(`select "Trigger" || ':' || "Status" from "UpdateJobs" where "Kind" = 'CheckSource' and "TargetId" = '${id}' order by "CreatedAtUtc"`)
    .split('\n')
    .filter(Boolean);
const storedCount = (id: string) => Number(psql(`select count(*) from inbound_messages where source_id = '${id}'`));

test.beforeAll(async () => {
  await nora.provision();
  await otto.provision();
  team = (await nora.createTeam(`Inbound ${RUN}`)).slug;
  await nora.setMember(team, otto, 'viewer');
  projectId = (await nora.project(team, 'Inbound E2E')).id;
  await fetch(`${CONNECTOR_STUB}/_reset`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"provider":"example"}' });
});

test('the Email connector is on, and a new source gets an address that only editors see', async ({ browser }) => {
  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.connectors.available).toContain('InboundEmail');

  const source = await nora.post<Source>(sourcesPath(), {
    connectorType: 'InboundEmail', name: 'Newsletter', checkInterval: 'Manual',
    connectionConfig: JSON.stringify({ allowedSenders: ['@example.org'], attachments: true }),
  });
  sourceId = source.id;
  address = source.inboundAddress ?? '';
  expect(address).toMatch(/^[a-z2-7]{20}@in\.example\.org$/);
  expect((await otto.get<Source[]>(sourcesPath())).find((s) => s.id === sourceId)?.inboundAddress ?? null).toBeNull();

  const { page } = await signIn(browser, 'nora', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  await expect(page.getByText(address)).toBeVisible();
});

test('a message brings a check within 15 s and an entry in an Add new items section; its HTML is stored clean', async () => {
  const doc = await nora.post<DocumentDetail>(`/workspaces/${team}/documents`, {
    projectId, title: `Inbox digest ${RUN}`, content: { markdown: '# Inbox digest\n\nEntries go here.\n' },
  });
  docId = doc.id;
  sectionId = (
    await nora.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      // No instruction: the built-in format writes each entry (its subject), with no model call.
      title: 'New mail', mode: 'AddItems', changes: 'ApplyAutomatically',
      rhythm: { kind: 'OnChange', timezone: 'UTC' },
      inputs: [{ kind: 'Source', sourceId, name: 'Newsletter', enabled: true }], placement: {},
    })
  ).id;
  // The first fill (no mail yet) is done before the message, so the entry comes from the check the message brings.
  await expect
    .poll(() => psql(`select count(*) from section_runs where section_id = '${sectionId}' and trigger = 'FirstFill' and completed_at is not null`), { timeout: 90_000 })
    .toBe('1');
  await untilCheckable(sourceId);
  const before = checkJobs(sourceId).length;

  const sent = await send({
    to: address, subject: `Pricing update ${RUN}`, text: undefined,
    html: '<p onclick="alert(1)">Prices rise in <b>March</b>.</p><script>alert(2)</script>' +
      '<img src="http://connector-stub:8080/example/pages/pixel?u=1">',
  });
  expect(sent.delivered.status, 'accepted through nginx').toBe(200);

  await expect.poll(() => checkJobs(sourceId).slice(before), { timeout: 15_000 }).toContain('Webhook:Done');
  const body = psql(`select body_markdown from inbound_messages where source_id = '${sourceId}'`);
  expect(body).toBe('Prices rise in **March**.');
  const calls = (await (await fetch(`${CONNECTOR_STUB}/_calls?provider=example`)).json()) as { path: string }[];
  expect(calls.map((c) => c.path), 'the remote image was never fetched').not.toContain('/example/pages/pixel');
  await expect.poll(() => nora.markdown(team, docId), { timeout: 90_000 }).toContain(`Pricing update ${RUN}`);
  expect((await sections(nora, team, docId)).find((s) => s.id === sectionId)?.mode).toBe('AddItems');
});

test('drops are the same empty 200 and ask for nothing; a wrong proof is a 404', async () => {
  const stored = storedCount(sourceId);
  const jobs = checkJobs(sourceId).length;
  const first = await send({ to: address, subject: 'Kept once', messageId: `kept-${RUN}@example.org` });
  expect(first.delivered.status).toBe(200);
  expect(storedCount(sourceId)).toBe(stored + 1);

  for (const mail of [
    { to: `aaaaaaaaaaaaaaaaaaaa@in.example.org` },
    { to: address, from: 'mallory@elsewhere.example.net' },
    { to: address, subject: 'Kept once, again', messageId: `kept-${RUN}@example.org` },
  ]) {
    expect((await send(mail)).delivered.status).toBe(200);
  }
  expect(storedCount(sourceId), 'nothing more was stored').toBe(stored + 1);

  expect((await send({ to: address, subject: 'Forged' }, WRONG)).delivered.status).toBe(404);
  const direct = await fetch(`${APP}/api/hooks/email`, { method: 'POST', headers: { 'Content-Type': 'message/rfc822' }, body: 'From: x@y.org\r\n\r\nhi' });
  expect(direct.status).toBe(404);
  expect(await direct.json()).toMatchObject({ type: 'not-found' });

  if (FORMAT === 'mailgun') {
    const token = `replayed-${RUN}`;
    expect((await send({ to: address, subject: 'First' }, { ...DELIVER, token })).delivered.status).toBe(200);
    expect((await send({ to: address, subject: 'Forged with a used token' }, { ...DELIVER, token })).delivered.status).toBe(200);
    expect(psql(`select count(*) from inbound_messages where source_id = '${sourceId}' and subject = 'Forged with a used token'`)).toBe('0');
    const stale = String(Math.floor(Date.now() / 1000) - 600);
    expect((await send({ to: address, subject: 'Stale' }, { ...DELIVER, timestamp: stale })).delivered.status).toBe(404);
  }
  await expect.poll(() => checkJobs(sourceId).length, { timeout: 15_000 }).toBeGreaterThan(jobs);
});

test('rotating the address stops the old one at once', async () => {
  const rotated = await nora.call<{ inboundAddress: string }>('POST', `${sourcesPath()}/${sourceId}/inbound-address/rotate`);
  expect(rotated.status).toBe(200);
  const next = rotated.json.inboundAddress;
  expect(next).not.toBe(address);
  const stored = storedCount(sourceId);

  expect((await send({ to: address, subject: 'To the old address' })).delivered.status).toBe(200);
  expect(storedCount(sourceId)).toBe(stored);
  expect((await send({ to: next, subject: 'To the new address' })).delivered.status).toBe(200);
  expect(storedCount(sourceId)).toBe(stored + 1);
  expect((await otto.call('POST', `${sourcesPath()}/${sourceId}/inbound-address/rotate`)).status).toBe(403);
  address = next;
});

test('a delivery over 10 MiB is 413 from the API, through nginx', async () => {
  const body = `From: ada@example.org\r\nTo: ${address}\r\nSubject: Big\r\n\r\n${'x'.repeat(10 * 1024 * 1024 + 1)}`;
  const headers: Record<string, string> = { 'Content-Type': FORMAT === 'mime' ? 'message/rfc822' : 'application/x-www-form-urlencoded' };
  const res = await fetch(`${APP}/api/hooks/email`, { method: 'POST', headers, body });
  expect(res.status).toBe(413);
});
