// Transclusion in the web app (CONTRACTS C42.7). It needs AI on and the stub model (a template's first fill), and
// compose.e2e.yaml's `Embeds__PollSeconds=10` for the live check to be quick (it reads the interval from the API and
// waits that plus 2 s).
//
// Document A ("Pricing", the battlecard template) has a Pricing section whose first fill waits as the stub
// model's pending suggestion, and a canary comment. B embeds it. In the browser:
// - an editor sees "Live · Pricing · from <A>" with the reader view, Open and Copy here; none of the leak checklist
//   (the pending suggestion's text, the comment, the canary) is in the DOM or in any request;
// - an accept in A reaches B's open editor within Embeds:PollSeconds + 2 s;
// - a Viewer sees it without Copy here; a guest with a share on B only sees "You can't see this section.";
// - "/embed" in the slash menu picks a section; Copy here turns it into ordinary text;
// - "Show in another document" on A's section header opens the chosen document with the section at its end;
// - B's public page says "This section isn't public." until A is published too;
// - print shows the embedded content without its buttons.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { openEditor, settle } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { pendingSuggestion, sections, type LiveSection, type Suggestion } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const ursa = new Api('ursa'); // Owner
const vito = new Api('vito'); // Viewer
const gabe = new Api('gabe'); // a guest on B only

const canary = `EMBUICANARY${RUN}`;
const pendingText = 'Updated by the stub model';
let team = '';
let projectId = '';
let a: { id: string };
let b: DocumentDetail;
let pricing: LiveSection;
let pending: Suggestion;

test.beforeAll(async ({}, info) => {
  // Users, a template document and the stub model's first fill: minutes on a busy machine.
  info.setTimeout(360_000);
  await Promise.all([ursa, vito, gabe].map((person) => person.provision()));
  team = (await ursa.createTeam(`Embeds UI ${RUN}`)).slug;
  await ursa.setMember(team, vito, 'viewer');
  projectId = (await ursa.project(team, 'Embeds UI E2E')).id;
  const sourceId = (
    await ursa.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.',
    })
  ).id;
  a = await ursa.post<{ id: string }>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Pricing ${RUN}`,
    content: { templateKey: 'battlecard', inputs: { pricingPage: { sourceId }, changelogFeed: { sourceId } } },
  });
  pricing = (await sections(ursa, team, a.id)).find((s) => s.title === 'Pricing')!;
  pending = await pendingSuggestion(ursa, team, a.id, pricing.id);
  await ursa.post(`/workspaces/${team}/documents/${a.id}/comments`, { anchor: null, body: `Not for B ${canary}` });
  b = await ursa.createDocument(team, projectId, `Brief ${RUN}`, `## Brief\n\nOur notes.\n\n<!-- arxtic:embed ${pricing.id} -->\n\nAfter the embed.`);
  await ursa.post(`/workspaces/${team}/documents/${b.id}/shares`, { userId: await gabe.userId(), access: 'View' });
});

test('an editor sees the section read-only, with nothing of the leak checklist; an accept arrives within PollSeconds + 2 s', async ({ browser }) => {
  const { page } = await signIn(browser, 'ursa');
  const urls: string[] = [];
  page.on('request', (r) => urls.push(r.url()));
  await openEditor(page, team, b.id);
  const embed = page.getByTestId('section-embed');
  await expect(embed.getByTestId('embed-content')).toBeVisible({ timeout: 45_000 });
  await expect(embed.getByTestId('embed-title')).toHaveText('Pricing');
  await expect(embed.getByTestId('embed-source')).toHaveText(`from Pricing ${RUN}`);
  await expect(embed.getByTestId('embed-open')).toBeVisible();
  await expect(embed.getByTestId('embed-copy-here')).toBeVisible();
  const dom = await page.content();
  for (const leak of [pendingText, canary, pending.id]) {
    expect(dom, leak).not.toContain(leak);
    expect(urls.filter((u) => u.includes(leak))).toEqual([]);
  }
  // The embed isn't part of B's text: Find and the document's own content never hold it.
  const stored = await ursa.call('GET', `/workspaces/${team}/documents/${b.id}/export?format=md`);
  expect(stored.text).not.toContain('arxtic:embed');

  const poll = (await ursa.get<{ pollSeconds: number }>(`/workspaces/${team}/documents/${b.id}/embeds/${pricing.id}`)).pollSeconds;
  await ursa.post(`/workspaces/${team}/suggestions/${pending.id}/accept`, {});
  await expect(embed.getByTestId('embed-content')).toContainText(pendingText, { timeout: (poll + 2) * 1000 });

  // Print shows what's rendered, without the buttons.
  await page.emulateMedia({ media: 'print' });
  await expect(embed.getByTestId('embed-content')).toBeVisible();
  await expect(embed.getByTestId('embed-copy-here')).toBeHidden();
  await page.emulateMedia({ media: 'screen' });

  await embed.getByTestId('embed-open').click();
  await page.waitForURL(`${APP}/w/${team}/d/${a.id}`);
});

test('a Viewer sees it without Copy here; a guest on B only sees that they can’t see it', async ({ browser }) => {
  const viewer = await signIn(browser, 'vito');
  await openEditor(viewer.page, team, b.id);
  const shown = viewer.page.getByTestId('section-embed');
  await expect(shown.getByTestId('embed-content')).toContainText(pendingText, { timeout: 30_000 });
  await expect(shown.getByTestId('embed-copy-here')).toHaveCount(0);

  const guest = await signIn(browser, 'gabe', { path: `/shared/d/${b.id}` });
  await settle(guest.page);
  const hidden = guest.page.getByTestId('section-embed');
  await expect(hidden.getByTestId('embed-placeholder')).toHaveText(/You can't see this section\./, { timeout: 45_000 });
  await expect(hidden.getByTestId('embed-remove')).toHaveCount(0);
  const dom = await guest.page.content();
  for (const leak of [pendingText, `Pricing ${RUN}`, canary, a.id]) expect(dom, leak).not.toContain(leak);
});

test('"/embed" picks a section, and Copy here turns it into ordinary text', async ({ browser }) => {
  const c = await ursa.createDocument(team, projectId, `Memo ${RUN}`, 'Intro line.');
  const { page } = await signIn(browser, 'ursa');
  await openEditor(page, team, c.id);
  await page.locator('.ProseMirror p').last().click();
  await page.keyboard.press('End');
  await page.keyboard.press('Enter');
  await page.keyboard.type('/embed');
  await expect(page.getByTestId('slash-menu')).toContainText('Embed a live section');
  await page.keyboard.press('Enter');
  const picker = page.getByTestId('embed-picker');
  await expect(picker).toBeVisible();
  await picker.getByTestId('embed-picker-search').fill('Pricing');
  // The template's document has three sections; this one is titled Pricing.
  await picker
    .getByTestId('embed-option')
    .filter({ hasText: `in Pricing ${RUN}` })
    .filter({ has: page.locator('.embed-option-title', { hasText: /^Pricing$/ }) })
    .click();
  const embed = page.getByTestId('section-embed');
  // A new embed: B's stored projection lists it after the save debounce; it shows as loading until then.
  await expect(embed.getByTestId('embed-content')).toContainText(pendingText, { timeout: 45_000 });

  await embed.getByTestId('embed-copy-here').click();
  await expect(page.getByTestId('section-embed')).toHaveCount(0);
  await expect(page.locator('.ProseMirror')).toContainText(pendingText);
});

test('"Show in another document" opens the chosen document with the section at its end', async ({ browser }) => {
  const target = await ursa.createDocument(team, projectId, `Board ${RUN}`, 'Board notes.');
  const { page } = await signIn(browser, 'ursa');
  await openEditor(page, team, a.id);
  const section = page.getByTestId('live-section').filter({ has: page.getByTestId('live-title').filter({ hasText: /^Pricing$/ }) });
  await section.getByTestId('live-show-elsewhere').click();
  const dialog = page.getByTestId('embed-elsewhere');
  await dialog.getByTestId('embed-elsewhere-search').fill(`Board ${RUN}`);
  await dialog.getByTestId('embed-elsewhere-option').first().click();
  await page.waitForURL((url) => url.pathname === `/w/${team}/d/${target.id}`);
  await settle(page);
  await expect(page.getByTestId('section-embed').getByTestId('embed-content')).toContainText(pendingText, { timeout: 45_000 });
  expect(new URL(page.url()).searchParams.has('embed')).toBe(false);
});

test('B’s public page says the section isn’t public until A is published too', async ({ browser }) => {
  const token = (await ursa.put<{ url: string }>(`/workspaces/${team}/documents/${b.id}/public-page`, {})).url.split('/p/')[1]!;
  const context = await browser.newContext();
  const page = await context.newPage();
  await page.goto(`${APP}/p/${token}`);
  await expect(page.getByTestId('public-embed-missing')).toHaveText("This section isn't public.");
  expect(await page.content()).not.toContain(pendingText);

  await ursa.put(`/workspaces/${team}/documents/${a.id}/public-page`, {});
  await page.reload();
  await expect(page.getByTestId('public-embed')).toContainText(pendingText);
  for (const leak of [canary, a.id, team, 'ursa@example.com']) expect(await page.content(), leak).not.toContain(leak);
  await context.close();
});
