// Templates (CONTRACTS C44, C14): the six connector templates against the connector stub. compose.e2e.yaml sets every
// connector up (the stub's base URLs and clients, Sources__Outbound__AllowedHosts__0=connector-stub, inbound email in
// ${INBOUND_EMAIL_FORMAT:-mailgun}), and it sets App__SigningSecret, which credentials and inbound
// addresses are encrypted with; so every built-in template is available. Stub data: GitHub octo-org/hello-world (private;
// read with the stub's fine-grained token github_pat_stub_fine_grained, release v1.0.0), Slack #launch (C0STUB0001,
// bot token xoxb-stub-bot-token), Jira's site http://connector-stub:8080/jira (stub@example.org, stub-jira-token),
// Linear (lin_api_stub), a Google Doc this spec puts in the google state, and the `mail` provider. The backend's
// ConnectorTemplatesTests and TemplatesApiTests, and the SPA's templates and home page tests, cover the same rules.
//
// Users: tara (Owner of a new team).
//
//   1. The gallery lists the built-in templates; on this stack each new one is available (`requires`, `available`) and its
//      card's Use template is enabled. Each slot of a new template has a hint.
//   2. A new source that reads through an account the project lacks is 400 and leaves nothing: team-digest in a
//      project without Slack.
//   3. In the browser: Team digest in that project offers Connect Slack in place of the channel field; pasting the
//      stub's bot token there connects it, the field appears, and Create opens the new document with its three
//      sections.
//   4. Each new template, created through the API in projects with their accounts (two teams: the stack allows 12 live
//      sections per workspace), against the stubbed sources: its
//      sources are made with the template's settings, and every section has its first fill (Keep current and Add new
//      items: a pending suggestion; Watch: up to date); none is failing.
//   5. Inbox digest: the new Email source has an address; a message the stub sends to it becomes an entry in Latest
//      messages.
//
// Not here: the gallery's disabled card ("Needs inbound email set up on this server"), since this stack sets every
// connector up; the SPA's and backend's tests cover it. Two templates in one project name their sources alike (the Jira
// and Linear sprint statuses both make "Open issues" and "Done issues"), so the checks below find sources by connector.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { pickInDrive, resetStub, stub } from '../../lib/connectors.ts';
import { APP, RUN } from '../../lib/env.ts';
import { sections, suggestions, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const SITE = 'http://connector-stub:8080/jira';
const GITHUB_TOKEN = 'github_pat_stub_fine_grained';
const POLICY_DOC = '1docPolicy0123456789';
const FORMAT = (process.env['INBOUND_EMAIL_FORMAT'] ?? 'mailgun') as 'mailgun' | 'postmark' | 'mime';
const DELIVER = FORMAT === 'mailgun' ? { signingKey: 'stub-mailgun-signing-key' } : { secret: 'stub-inbound-email-secret' };
const NEW = ['release-notes', 'policy-page', 'team-digest', 'sprint-status-jira', 'sprint-status-linear', 'inbox-digest'];

type TemplateSummary = {
  key: string;
  name: string;
  requires: string[];
  available: boolean;
  sections: { ref: string; title: string; mode: string }[];
  inputs: { slot: string; label: string; connector: string; fields: string[]; hint: string | null }[];
};
type Source = { id: string; name: string; connectorType: string; connectionConfig: string | null; inboundAddress?: string | null };

const tara = new Api('tara');
let team = '';
/** Slack and Google connected. */
let projectId = '';
/** No accounts, until test 3 connects Slack in the browser. */
let bareProjectId = '';
/**
 * A second team for the sprint statuses and the inbox (Jira and Linear connected): the e2e stack allows 12 live sections
 * per workspace, and the six templates and test 3's Team digest make 18.
 */
let team2 = '';
let project2 = '';
const docs: Record<string, string> = {};
const SECOND = ['sprint-status-jira', 'sprint-status-linear', 'inbox-digest'];
/** Where a template's document is made: its workspace and project. */
const placeOf = (key: string) => (SECOND.includes(key) ? { slug: team2, project: project2 } : { slug: team, project: projectId });

const sourcesOf = (project: string, slug = team) => tara.get<Source[]>(`/workspaces/${slug}/projects/${project}/sources`);
const create = (key: string, inputs: Record<string, unknown>, project = projectId, slug = team) =>
  tara.call<DocumentDetail>('POST', `/workspaces/${slug}/documents`, {
    projectId: project,
    title: `${key} ${RUN}`,
    content: { templateKey: key, timezone: 'UTC', inputs },
  });

/**
 * Waits until every section of the document has had its first fill: Keep current and Add new items hold a pending
 * suggestion (the stub model's, or the built-in entries), Watch is up to date or waits for the suggestion in a section
 * it reads. None may be failing on the way.
 */
async function firstFills(slug: string, documentId: string, skip: string[] = [], timeout = 180_000): Promise<LiveSection[]> {
  let latest: LiveSection[] = [];
  await expect
    .poll(
      async () => {
        latest = await sections(tara, slug, documentId);
        const failing = latest.filter((s) => s.state === 'Failing').map((s) => s.title);
        if (failing.length) return `failing: ${failing.join(', ')}`;
        const waiting = latest
          .filter((s) => !skip.includes(s.title))
          .filter((s) => (s.mode === 'Watch' ? !['UpToDate', 'WaitingOnInput'].includes(s.state) : s.pendingSuggestionIds.length === 0))
          .map((s) => s.title);
        return waiting.length ? `waiting: ${waiting.join(', ')}` : 'filled';
      },
      { timeout, intervals: [1000, 2000, 5000] }
    )
    .toBe('filled');
  return latest;
}

test.beforeAll(async () => {
  await tara.provision();
  team = (await tara.createTeam(`Templates ${RUN}`)).slug;
  projectId = (await tara.project(team, 'Templates E2E')).id;
  bareProjectId = (await tara.project(team, 'No accounts')).id;
  team2 = (await tara.createTeam(`Templates 2 ${RUN}`)).slug;
  project2 = (await tara.project(team2, 'Templates E2E 2')).id;

  const config = await (await fetch(`${APP}/api/config`)).json();
  expect(config.settings.connectors.available).toEqual(
    expect.arrayContaining(['GitHub', 'GoogleDrive', 'Slack', 'Jira', 'Linear', 'InboundEmail'])
  );

  for (const provider of ['slack', 'jira', 'linear', 'google', 'mail']) await resetStub(provider);
  const google = await stub('/_state/google', undefined, 'GET');
  google.files = [
    ...(google.files ?? []),
    {
      id: POLICY_DOC,
      name: 'Travel policy',
      mimeType: 'application/vnd.google-apps.document',
      version: '1',
      parents: [],
      content: '# Travel policy\n\nBook flights at least two weeks ahead.\n\nHotels: up to the city rate.',
    },
  ];
  await stub('/_state/google', google, 'PUT');

  const put = (provider: string, body: unknown, slug = team, project = projectId) =>
    tara.ok('PUT', `/workspaces/${slug}/projects/${project}/credentials/${provider}`, body);
  await put('slack', { token: 'xoxb-stub-bot-token' });
  await put('jira', { token: 'stub-jira-token', metadata: { site: SITE, flavor: 'cloud', email: 'stub@example.org' } }, team2, project2);
  await put('linear', { token: 'lin_api_stub' }, team2, project2);
  expect((await pickInDrive(tara, projectId, [POLICY_DOC])).landed.searchParams.get('result')).toBe('connected');
});

test('1. the gallery lists every template; the new ones are available here, each slot with a hint', async ({ browser }) => {
  const list = await tara.get<TemplateSummary[]>(`/workspaces/${team}/templates`);
  expect(list.map((t) => t.key).sort()).toEqual(
    [
      'battlecard', 'help-article', 'inbox-digest', 'investor-update', 'policy-page', 'project-status', 'release-notes',
      'repository-guide', 'research-digest', 'runbook', 'sprint-status-jira', 'sprint-status-linear', 'team-digest',
      'topic-tracker', 'vendor-register', 'web-page',
    ]
  );
  const requires = Object.fromEntries(list.map((t) => [t.key, t.requires]));
  expect(requires).toMatchObject({
    'release-notes': ['GitHub'],
    'policy-page': ['GoogleDrive'],
    'team-digest': ['Slack'],
    'sprint-status-jira': ['Jira'],
    'sprint-status-linear': ['Linear'],
    'inbox-digest': ['InboundEmail'],
  });
  expect(list.filter((t) => !t.available).map((t) => t.key), 'every connector is set up on this stack').toEqual([]);
  for (const template of list.filter((t) => NEW.includes(t.key))) {
    expect(template.inputs.every((i) => !!i.hint), `${template.key}'s slots have hints`).toBe(true);
  }

  const { page } = await signIn(browser, 'tara', { path: `/w/${team}/templates` });
  for (const name of ['Release notes', 'Policy page', 'Team digest', 'Sprint status (Jira)', 'Sprint status (Linear)', 'Inbox digest']) {
    const card = page.getByTestId('template-card').filter({ has: page.getByTestId('template-name').getByText(name, { exact: true }) });
    await expect(card.getByTestId('use-template')).toBeEnabled();
    await expect(card.getByTestId('template-unavailable')).toHaveCount(0);
  }
});

test("2. a new source that reads through an account the project lacks is 400, and nothing is made", async () => {
  const before = (await sourcesOf(bareProjectId)).length;
  const refused = await create('team-digest', { channel: { config: { channel: '#launch' } } }, bareProjectId);
  expect(refused.status).toBe(400);
  expect(refused.text).toContain('connect Slack in its sources first');
  expect(await sourcesOf(bareProjectId)).toHaveLength(before);
});

test('3. Team digest in the browser: Connect Slack in place of the channel, then create', async ({ browser }) => {
  const { page } = await signIn(browser, 'tara', { path: `/w/${team}/templates` });
  const card = page.getByTestId('template-card').filter({ has: page.getByTestId('template-name').getByText('Team digest', { exact: true }) });
  await card.getByTestId('use-template').click();
  const dialog = page.getByTestId('template-dialog');
  await dialog.getByTestId('template-project').selectOption(bareProjectId);

  await expect(dialog.getByTestId('slot-needs-account-channel')).toContainText('Connect Slack first');
  await expect(dialog.getByTestId('slot-field-channel-channel')).toHaveCount(0);
  await dialog.getByTestId('slot-connect-channel').click();
  const connect = page.getByTestId('connect-account-dialog');
  await connect.getByTestId('connect-token-input').fill('xoxb-stub-bot-token');
  await connect.getByTestId('connect-token-submit').click();
  await expect(connect).toBeHidden();

  await expect(dialog.getByTestId('slot-hint-channel')).toContainText('Invite the project');
  await dialog.getByTestId('slot-field-channel-channel').fill('#launch');
  await dialog.getByTestId('template-title').fill(`Team digest ${RUN}`);
  await dialog.getByTestId('template-create').click();
  await page.waitForURL(/\/d\/[0-9a-f-]{36}/);
  const documentId = /\/d\/([0-9a-f-]{36})/.exec(page.url())![1];
  // The list is ordered by creation, and a template's sections are made together: compare them as a set.
  expect((await sections(tara, team, documentId)).map((s) => [s.title, s.mode]).sort()).toEqual([
    ['Decisions', 'KeepCurrent'],
    ['Open questions', 'Watch'],
    ['This week', 'AddItems'],
  ]);
  const [channel] = (await sourcesOf(bareProjectId)).filter((s) => s.connectorType === 'Slack');
  expect(JSON.parse(channel.connectionConfig ?? '{}')).toEqual({ channel: '#launch' });
});

test('4. each new template against the stubbed sources: its sources, and every section filled', async () => {
  const inputs: Record<string, Record<string, unknown>> = {
    // The stub's repository is private: the template's owner and repo, plus the stub's token (a source setting).
    'release-notes': {
      commits: { config: { owner: 'octo-org', repo: 'hello-world', token: GITHUB_TOKEN } },
      releases: { config: { owner: 'octo-org', repo: 'hello-world', token: GITHUB_TOKEN } },
    },
    'policy-page': { policyDocument: { config: { file: POLICY_DOC, name: 'Travel policy' } } },
    'team-digest': { channel: { config: { channel: '#launch' } } },
    'sprint-status-jira': {
      // The stub's JQL knows project, status, key and labels (not statusCategory or sprint): ENG-1 is Done, ENG-2 and
      // ENG-3 aren't. Linear's fixture has ENG-10 Done and ENG-11, ENG-12 in Todo and In Progress.
      openIssues: { config: { jql: 'project = ENG AND status != Done ORDER BY updated DESC' } },
      doneIssues: { config: { jql: 'project = ENG AND status = Done ORDER BY updated DESC' } },
    },
    'sprint-status-linear': { openIssues: { config: { team: 'ENG' } }, doneIssues: { config: { team: 'ENG' } } },
    'inbox-digest': { inbox: { config: {} } },
  };
  for (const key of NEW) {
    const created = await create(key, inputs[key], placeOf(key).project, placeOf(key).slug);
    expect(created.status, `${key}: ${created.text}`).toBe(201);
    docs[key] = created.json.id;
  }

  const sources = [...(await sourcesOf(projectId)), ...(await sourcesOf(project2, team2))];
  const config = (name: string) => JSON.parse(sources.find((s) => s.name === name)?.connectionConfig ?? '{}');
  expect(config('Commits')).toMatchObject({ mode: 'commits', owner: 'octo-org', repo: 'hello-world' });
  expect(config('Releases')).toMatchObject({ mode: 'releases' });
  expect(sources.filter((s) => s.connectorType === 'Linear').map((s) => JSON.parse(s.connectionConfig ?? '{}').states)).toEqual(
    expect.arrayContaining([['Todo', 'In Progress', 'In Review'], ['Done']])
  );
  expect(sources.find((s) => s.connectorType === 'InboundEmail')?.inboundAddress).toBeTruthy();

  for (const key of NEW) {
    // The inbox has no mail yet, so Latest messages has nothing to add (test 5 sends some).
    const filled = await firstFills(placeOf(key).slug, docs[key], key === 'inbox-digest' ? ['Latest messages', 'Summary'] : []);
    expect(filled.length, key).toBeGreaterThan(1);
  }
  // Each Done this week holds the one done issue, as a built-in entry.
  for (const key of ['sprint-status-jira', 'sprint-status-linear']) {
    const done = (await sections(tara, team2, docs[key])).find((s) => s.title === 'Done this week')!;
    const summaries = (await suggestions(tara, team2, docs[key], 'Pending')).filter((s) => s.sectionId === done.id).map((s) => s.summary);
    expect(summaries, key).toContainEqual(expect.stringContaining(key.endsWith('jira') ? 'ENG-1 ' : 'ENG-10 '));
  }
  // Released: the stub's one release (titled by its name), as the built-in entry.
  const released = (await suggestions(tara, team, docs['release-notes'], 'Pending')).map((s) => s.summary);
  expect(released).toContainEqual(expect.stringContaining('v1.0.0'));
});

test('5. Inbox digest: a message sent to the new address becomes an entry in Latest messages', async () => {
  const inbox = (await sourcesOf(project2, team2)).find((s) => s.connectorType === 'InboundEmail')!;
  const sent = await stub('/_mail/send', {
    to: inbox.inboundAddress,
    from: 'ada@example.org',
    subject: `Board meeting moved ${RUN}`,
    text: 'The board meeting moves to Thursday at 10:00.',
    format: FORMAT,
    deliver: DELIVER,
  });
  expect(sent.delivered.status).toBe(200);

  const latest = (await sections(tara, team2, docs['inbox-digest'])).find((s) => s.title === 'Latest messages')!;
  await expect
    .poll(async () => (await suggestions(tara, team2, docs['inbox-digest'], 'Pending')).filter((s) => s.sectionId === latest.id).map((s) => s.summary), {
      timeout: 120_000,
      intervals: [1000, 2000, 5000],
    })
    .toContainEqual(expect.stringContaining(`Board meeting moved ${RUN}`));
});
