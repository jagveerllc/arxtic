// Project channels (CONTRACTS C47): a project's live section events posted to the connector stub's `channels` provider,
// which keeps every post. connector-stub is in Outbound:AllowedHosts, so its plain http addresses are allowed.
//
// Users: zoe (Owner of a new team), abe (a Viewer there).
//
//   1. From the project's Settings tab: an address the server refuses is marked at its field; a Slack channel is
//      connected, shows only the end of its address, and its test reaches the stub as Slack's {"text"}.
//   2. Signed posts: a Keep current section's first fill leaves changes waiting, and the worker posts the event, signed
//      with the channel's secret, with the link to the suggestion.
//   3. A Viewer can't read, change or test the channel (403).
import { createHmac } from 'node:crypto';
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { resetStub, stub } from '../../lib/connectors.ts';
import { APP, RUN } from '../../lib/env.ts';
import { pendingSuggestion } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Channel = {
  format: 'slack' | 'teams' | 'signed';
  addressHint: string;
  events: string[];
  enabled: boolean;
  secret: string | null;
  lastPostedAt: string | null;
  lastError: string | null;
};
type Post = {
  seq: number;
  name: string;
  headers: Record<string, string>;
  body: string;
};

/** The example provider's items, as the backend fetches them inside the compose network, with its fixed token. */
const ITEMS = {
  url: 'http://connector-stub:8080/example/api/items',
  headers: { Authorization: 'Bearer stub-example-token' },
};
/** Where the backend posts a channel named `name` (the compose network). */
const inbox = (name: string) => `http://connector-stub:8080/channels/in/${name}`;
const posts = (name: string): Promise<Post[]> => stub(`/_channels/posts?name=${name}`, undefined, 'GET');

const zoe = new Api('zoe');
const abe = new Api('abe');
let team = '';
let projectId = '';
const channelPath = () => `/workspaces/${team}/projects/${projectId}/channel`;

test.beforeAll(async () => {
  await zoe.provision();
  await abe.provision();
  team = (await zoe.createTeam(`Channels ${RUN}`)).slug;
  await zoe.setMember(team, abe, 'viewer');
  await resetStub('channels');
  await resetStub('example');
});

test('connects a Slack channel from the Settings tab and its test post arrives as Slack text', async ({ browser }) => {
  projectId = (await zoe.project(team, 'Channels UI')).id;
  const name = `slack-${RUN}`;

  const { page } = await signIn(browser, 'zoe');
  await page.goto(`${APP}/w/${team}/projects/${projectId}?tab=settings`);
  const card = page.getByTestId('channel-card');
  await expect(card.getByTestId('channel-save')).toHaveText('Connect');

  // Plain http to a host outside the allowlist: the server's words, at the field.
  await card.getByTestId('channel-address').fill('http://hooks.example.com/services/x');
  await card.getByTestId('channel-save').click();
  await expect(card.getByTestId('channel-refused')).toContainText('https://');

  await card.getByTestId('channel-address').fill(inbox(name));
  await card.getByTestId('channel-event-updated').uncheck();
  await card.getByTestId('channel-save').click();
  await expect(card.getByTestId('channel-test')).toBeVisible();
  await expect(card).toContainText(`connector-stub/…${inbox(name).slice(-4)}`);
  await expect(card.getByTestId('channel-address')).toHaveValue('');
  const saved = await zoe.get<Channel>(channelPath());
  expect(saved).toMatchObject({ format: 'slack', enabled: true, secret: null });
  expect([...saved.events].sort()).toEqual(['changes-waiting', 'failing', 'report', 'stale']);
  expect(JSON.stringify(saved)).not.toContain(inbox(name));

  await card.getByTestId('channel-test').click();
  await expect(card.getByTestId('channel-last-posted')).toContainText('Last post');
  const [post] = await posts(name);
  expect(
    Object.keys(post!.headers).filter((h) => h.startsWith('webhook-')),
    'Slack posts carry no signature',
  ).toEqual([]);
  expect(JSON.parse(post!.body).text).toContain('What happens in Channels UI is posted here.');
});

test('a server of one’s own hears that changes wait, signed with the secret, with the link to review them', async () => {
  projectId = (await zoe.project(team, 'Channels signed')).id;
  const name = `signed-${RUN}`;
  const { json: channel } = await zoe.call<Channel>('PUT', channelPath(), {
    format: 'signed',
    address: inbox(name),
    events: ['changes-waiting'],
    enabled: true,
  });
  expect(channel.secret).toMatch(/^whsec_/);

  const feedId = (
    await zoe.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Api',
      name: 'Pricing feed',
      connectionConfig: JSON.stringify(ITEMS),
      checkInterval: 'Manual',
    })
  ).id;
  const doc = await zoe.post<DocumentDetail>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Channelled ${RUN}`,
    content: { markdown: '# Pricing\n\nPrices go here.\n' },
  });
  const section = await zoe.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Pricing',
    instruction: 'Keep the prices current.',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    inputs: [
      {
        kind: 'Source',
        sourceId: feedId,
        name: 'Pricing feed',
        enabled: true,
      },
    ],
    placement: {},
  });
  const suggestion = await pendingSuggestion(zoe, team, doc.id, section.id);

  // The worker sends what is due every few seconds.
  await expect.poll(async () => (await posts(name)).length, { timeout: 60_000 }).toBeGreaterThan(0);
  const [post] = await posts(name);
  const { 'webhook-id': id, 'webhook-timestamp': timestamp, 'webhook-signature': signature } = post!.headers;
  expect(Math.abs(Date.now() / 1000 - Number(timestamp))).toBeLessThan(600);
  const key = Buffer.from(channel.secret!.slice('whsec_'.length), 'base64');
  expect(signature).toBe(`v1,${createHmac('sha256', key).update(`${id}.${timestamp}.${post!.body}`).digest('base64')}`);

  const { type, data } = JSON.parse(post!.body);
  expect(type).toBe('changes-waiting');
  expect(data).toMatchObject({
    text: 'Changes waiting for review in Pricing',
    place: `Channelled ${RUN} · Channels signed`,
    item: {
      workspace: team,
      projectId,
      documentId: doc.id,
      sectionId: section.id,
      suggestionId: suggestion.id,
    },
  });
  expect(data.url).toMatch(/^https?:\/\/[^/]+\/w\//);
  expect(data.url.endsWith(`/w/${team}/d/${doc.id}?panel=changes&suggestion=${suggestion.id}`)).toBe(true);

  const after = await zoe.get<Channel>(channelPath());
  expect(after.lastPostedAt).not.toBeNull();
  expect(after.lastError).toBeNull();
});

test('a Viewer can’t read, change or test the channel', async () => {
  expect((await abe.call('GET', channelPath())).status).toBe(403);
  expect(
    (
      await abe.call('PUT', channelPath(), {
        format: 'slack',
        address: inbox('viewer'),
        events: ['stale'],
      })
    ).status,
  ).toBe(403);
  expect((await abe.call('POST', `${channelPath()}/test`)).status).toBe(403);
  expect((await abe.call('DELETE', channelPath())).status).toBe(403);
  expect(await posts('viewer')).toEqual([]);
});
