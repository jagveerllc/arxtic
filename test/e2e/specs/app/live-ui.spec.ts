// Live sections in the web app with the stub model, as real people in one team: the template gallery (in the
// reader's time zone), a change waiting with its card and the Changes panel, accept to Up to date, Keep this current
// from a selection, a structural replace resolved block by block from the cards, a second editor's accept followed
// live and a racing accept handled once, the Review page with Undo and a reason, a Viewer's read-only view, markup in names staying text, the stale
// banner with Suggest an update, and the Sources tab.
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { blockIds, pendingSuggestion, section, sections, type LiveSection } from '../../lib/live.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const EVIL = '<img src=x onerror="window.__xss=1">';
const vera = new Api('vera');
const walt = new Api('walt');
const xena = new Api('xena');
let team = '';
let projectId = '';
let noteId = '';

test.beforeAll(async () => {
  await Promise.all([vera, walt, xena].map((person) => person.provision()));
  team = (await vera.createTeam(`Live UI ${RUN}`)).slug;
  await vera.setMember(team, walt, 'member');
  await vera.setMember(team, xena, 'viewer');
  projectId = (await vera.project(team, 'Live UI E2E')).id;
  noteId = (
    await vera.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.\nTeam costs $30 per month.',
    })
  ).id;
});

const live = (page: Page, id: string) => page.locator(`app-live-section-view[data-section-id="${id}"]`);
/** A pending insertion: inline (an `ins` mark) or a whole inserted block (a structural replace). */
const inserted = (page: Page) => page.locator('.ProseMirror ins[data-suggestion-id], .ProseMirror [data-suggestion-op="insert"]').first();
/** Any pending change left in the document. */
const pendingMarks = (page: Page) =>
  page.locator('.ProseMirror ins[data-suggestion-id], .ProseMirror del[data-suggestion-id], .ProseMirror [data-suggestion-op]');

/**
 * A document whose Keep current section reads the note and holds the stub's pending suggestion. The section wraps a
 * heading (the section's title unless `heading` says otherwise) and the paragraph under it.
 */
async function withSuggestion(
  title: string,
  sectionTitle = 'Pricing',
  heading = sectionTitle
): Promise<{ doc: DocumentDetail; sectionId: string; suggestionId: string }> {
  const doc = await vera.createDocument(team, projectId, title, `## ${heading}\n\nStarter costs $12 a month.\n\nClosing notes.`);
  const ids = await blockIds(vera, team, doc);
  const created = await vera.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: sectionTitle,
    instruction: 'The Starter plan and its monthly price.',
    inputs: [{ kind: 'Source', sourceId: noteId }],
    placement: { wrapBlocks: ids.slice(0, 2) },
  });
  const suggestion = await pendingSuggestion(vera, team, doc.id, created.id);
  return { doc, sectionId: created.id, suggestionId: suggestion.id };
}

async function openChanges(page: Page): Promise<void> {
  if (!(await page.getByTestId('panel-tab-changes').isVisible())) await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-changes').click();
  await expect(page.getByTestId('panel-changes')).toBeVisible();
}

let gallery: DocumentDetail;

test('the template gallery creates a document with its live sections, in the reader’s time zone', async ({ browser }) => {
  const { page } = await signIn(browser, 'vera', { path: `/w/${team}/templates`, context: { timezoneId: 'Europe/Berlin' } });
  const card = page.getByTestId('template-card').filter({ hasText: 'Sales battlecard' });
  await expect(card).toBeVisible();
  await card.getByTestId('use-template').click();
  const dialog = page.getByTestId('template-dialog');
  await expect(dialog).toBeVisible();
  await dialog.getByTestId('template-title').fill(`Gallery ${RUN}`);
  // New sources for the slots (the note isn't a web page or a feed). `.invalid` hosts never resolve.
  await dialog.getByTestId('slot-field-pricingPage-url').fill('https://pricing.example.invalid/');
  await dialog.getByTestId('slot-field-changelogFeed-feedUrl').fill('https://feed.example.invalid/feed.xml');
  await page.screenshot({ path: OUT + 'live-template-dialog.png' });
  const posted = page.waitForRequest((r) => r.url().endsWith(`/workspaces/${team}/documents`) && r.method() === 'POST');
  await dialog.getByTestId('template-create').click();
  const body = JSON.parse((await posted).postData()!) as { content: { templateKey: string; timezone?: string } };
  expect(body.content).toMatchObject({ templateKey: 'battlecard', timezone: 'Europe/Berlin' });
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/, { timeout: 30_000 });
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('app-live-section-view')).toHaveCount(3);
  await expect(page.getByTestId('live-title')).toHaveText(['How we win', 'Pricing', 'What they shipped']);
  await expect(page.getByTestId('live-mode')).toHaveText(['Watch', 'Keep current', 'Add new items']);
  await page.screenshot({ path: OUT + 'live-from-template.png' });

  gallery = await vera.document(team, page.url().split('/d/')[1]!);
  const list = await sections(vera, team, gallery.id);
  expect(list.find((s) => s.rhythm.kind === 'Weekly')?.rhythm.timezone).toBe('Europe/Berlin');

  await page.goto(`${APP}/w/${team}`);
  await expect(page.getByTestId('template-shelf')).toBeVisible();
  await expect(page.getByTestId('needs-review').or(page.getByTestId('needs-review-empty'))).toBeVisible();
});

test('the Pricing section reads the note: its change waits, the card cites it, the Changes panel accepts it', async ({ browser }) => {
  const pricing = (await sections(vera, team, gallery.id)).find((s) => s.title === 'Pricing')!;
  // Point it at the note; the settings change runs it at its rhythm (On change).
  await vera.put(`/workspaces/${team}/sections/${pricing.id}`, { inputs: [{ kind: 'Source', sourceId: noteId }] });
  const { page: reader } = await signIn(browser, 'xena');
  await openEditor(reader, team, gallery.id);
  await expect(live(reader, pricing.id).getByTestId('live-inputs')).toHaveText('1 source');
  await expect(live(reader, pricing.id).getByTestId('live-new')).toHaveCount(0);
  await reader.goto(`${APP}/w/${team}`);

  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, gallery.id);
  const header = live(page, pricing.id);
  await expect(header.getByTestId('live-inputs')).toHaveText('1 source');
  await expect(header.getByTestId('live-state')).toHaveText('1 change waiting', { timeout: 90_000 });
  await expect(inserted(page)).toBeVisible();
  await page.screenshot({ path: OUT + 'live-waiting.png' });

  await inserted(page).hover();
  const card = page.getByTestId('suggestion-card');
  await expect(card).toBeVisible();
  await expect(card.getByTestId('card-summary')).toContainText('Updated by the stub model');
  await expect(card.getByTestId('citation').first()).toContainText('Acme pricing');
  await expect(card.getByTestId('card-flagged')).toHaveCount(0);
  await page.screenshot({ path: OUT + 'live-card.png' });

  await header.getByTestId('live-show-changes').click();
  await expect(page.getByTestId('panel-changes')).toBeVisible();
  const group = page.getByTestId('change-group').filter({ hasText: 'Pricing' });
  await expect(group).toBeVisible();
  await expect(group.getByTestId('change-flagged')).toHaveCount(0);
  await page.screenshot({ path: OUT + 'live-changes.png' });
  const accepted = page.waitForResponse((r) => /\/suggestions\/[^/]+\/accept$/.test(r.url()));
  await group.getByTestId('accept').first().click();
  expect((await accepted).status()).toBe(200);
  await expect(pendingMarks(page)).toHaveCount(0);
  await expect(header.getByTestId('live-state')).toHaveText('Up to date');
  await expect(page.getByTestId('changes-empty')).toBeVisible();
  // The stub filled the placeholder; the section's heading is still there.
  const body = header.locator('.editor-live-body');
  await expect(body).toContainText('Updated by the stub model');
  await expect(body.locator('h2')).toHaveText('Pricing');
  await expect(body).not.toContainText('Arxtic fills this in');
  await page.screenshot({ path: OUT + 'live-accepted.png' });

  // Who read it before comes back.
  await openEditor(reader, team, gallery.id);
  await expect(live(reader, pricing.id).getByTestId('live-new')).toHaveText('Changed since your last visit');
  await expect(reader.getByTestId('live-new')).toHaveCount(1);
  await reader.screenshot({ path: OUT + 'live-reader.png' });
});

test('Keep this current from a selection wraps the blocks; its first fill is accepted from the card', async ({ browser }) => {
  const doc = await vera.createDocument(team, projectId, `Selection ${RUN}`, '# Acme\n\nAn intro we wrote.\n\n## Pricing\n\nStarter costs $12 a month.\n\nClosing notes.');
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, doc.id);
  const paragraph = page.locator('.ProseMirror p', { hasText: 'Starter costs' });
  await page.locator('.ProseMirror h2', { hasText: 'Pricing' }).click();
  await page.keyboard.press('Home');
  const box = (await paragraph.boundingBox())!;
  await page.keyboard.down('Shift');
  await page.mouse.click(box.x + box.width - 2, box.y + box.height / 2);
  await page.keyboard.up('Shift');
  await page.getByTestId('keep-current').click();
  const dialog = page.getByTestId('keep-current-dialog');
  await expect(dialog).toBeVisible();
  await expect(page.getByTestId('section-title')).toHaveValue('Pricing');
  await expect(page.getByTestId('keep-current-create')).toBeDisabled();
  await page.getByTestId(`section-input-source:${noteId}`).check();
  await page.getByTestId('section-instruction').fill('The Starter plan and its monthly price.');
  const created = page.waitForResponse((r) => r.url().endsWith(`/documents/${doc.id}/sections`) && r.request().method() === 'POST');
  await page.getByTestId('keep-current-create').click();
  const response = await created;
  expect(response.status()).toBe(201);
  expect(JSON.parse(response.request().postData()!)).toMatchObject({ placement: { clientInserted: true }, mode: 'KeepCurrent' });
  // The new section's id from the API: the browser may already have dropped the response body.
  const [{ id }] = (await sections(vera, team, doc.id)) as [LiveSection];
  const header = live(page, id);
  await expect(header.getByTestId('live-title')).toHaveText('Pricing');
  await expect(header.locator('.editor-live-body')).toContainText('Starter costs $12 a month.');

  // The heading is the section's title, so the stub rewrites the paragraph under it: one inline change, accepted from
  // its card.
  await expect(header.getByTestId('live-state')).toHaveText('1 change waiting', { timeout: 90_000 });
  await expect(page.locator('.ProseMirror ins[data-suggestion-id]').first()).toBeVisible();
  await expect(page.locator('.ProseMirror [data-suggestion-op]')).toHaveCount(0);
  await inserted(page).hover();
  await page.getByTestId('suggestion-card').getByTestId('card-accept').click();
  await expect(header.getByTestId('live-state')).toHaveText('Up to date');
  await expect(pendingMarks(page)).toHaveCount(0);
  await expect(header.locator('.editor-live-body h2')).toHaveText('Pricing');
  await expect(header.locator('.editor-live-body')).toContainText('Updated by the stub model');
  await expect(header.locator('.editor-live-body')).not.toContainText('Starter costs $12 a month.');
  await expect.poll(async () => (await section(vera, team, id)).pendingSuggestionIds).toEqual([]);
  expect((await vera.get<{ status: string }[]>(`/workspaces/${team}/documents/${doc.id}/suggestions`)).map((s) => s.status)).toEqual(['Accepted']);
});

test('a structural replace is resolved block by block from the cards: one block accepted, the other rejected', async ({ browser }) => {
  // The section is titled "Plans" but its heading reads "Plan list", so the heading is content: the stub replaces it
  // with a paragraph, a change held by two blocks (the heading's removal and the new paragraph), each with its card.
  const { doc, sectionId, suggestionId } = await withSuggestion(`Structural ${RUN}`, 'Plans', 'Plan list');
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, doc.id);
  const header = live(page, sectionId);
  await expect(header.getByTestId('live-state')).toHaveText('1 change waiting');
  const added = page.locator('.ProseMirror [data-suggestion-op="insert"]');
  const removed = page.locator('.ProseMirror [data-suggestion-op="delete"]');
  await expect(added).toHaveCount(1);
  await expect(removed).toHaveCount(1);
  await expect(removed).toHaveText('Plan list');

  await added.hover();
  const card = page.getByTestId('suggestion-card');
  await expect(card.getByTestId('citation').first()).toContainText('Acme pricing');
  await card.getByTestId('card-accept').click();
  await expect(added).toHaveCount(0);
  await expect(header.getByTestId('live-state')).toHaveText('1 change waiting');
  expect((await vera.get<{ id: string; status: string }[]>(`/workspaces/${team}/documents/${doc.id}/suggestions`)).find((s) => s.id === suggestionId)?.status).toBe(
    'Pending'
  );

  await removed.hover();
  await card.getByTestId('card-reject').click();
  await expect(pendingMarks(page)).toHaveCount(0);
  await expect(header.getByTestId('live-state')).toHaveText('Kept as written');
  // The new paragraph went in, and rejecting the removal kept the heading.
  const body = header.locator('.editor-live-body');
  await expect(body.locator('h2')).toHaveText('Plan list');
  await expect(body).toContainText('Updated by the stub model');
  await expect
    .poll(async () => (await vera.get<{ id: string; status: string }[]>(`/workspaces/${team}/documents/${doc.id}/suggestions`)).find((s) => s.id === suggestionId)?.status)
    .toBe('PartiallyAccepted');
});

test('another editor accepts first: the open panel follows live, and a racing Accept is handled once', async ({ browser }) => {
  const { doc, suggestionId } = await withSuggestion(`Race ${RUN}`);
  const { page: a } = await signIn(browser, 'vera');
  const { page: b } = await signIn(browser, 'walt');
  for (const p of [a, b]) {
    await openEditor(p, team, doc.id);
    await openChanges(p);
    await expect(p.getByTestId(`change-${suggestionId}`)).toBeVisible();
  }
  await b.getByTestId(`change-${suggestionId}`).getByTestId('accept').click();
  await expect(a.getByTestId(`change-${suggestionId}`)).toHaveCount(0);
  await expect(pendingMarks(a)).toHaveCount(0);
  await expect(a.getByTestId('live-state').first()).toHaveText('Up to date');

  // Someone else's accept reaches the server just before the first editor's own request.
  const other = await withSuggestion(`Race two ${RUN}`);
  await openEditor(a, team, other.doc.id);
  await openChanges(a);
  await expect(a.getByTestId(`change-${other.suggestionId}`)).toBeVisible();
  const statuses: number[] = [];
  a.on('response', (r) => {
    if (/\/suggestions\/[^/]+\/accept$/.test(r.url())) statuses.push(r.status());
  });
  await a.route('**/suggestions/*/accept', async (route) => {
    await walt.post(`/workspaces/${team}/suggestions/${other.suggestionId}/accept`, {});
    await route.continue();
  });
  const before = (await a.evaluate(() => (window as unknown as { __toasts: string[] }).__toasts)).length;
  await a.getByTestId(`change-${other.suggestionId}`).getByTestId('accept').click();
  await expect(a.getByTestId(`change-${other.suggestionId}`)).toHaveCount(0);
  await expect.poll(() => statuses).toEqual([409]);
  await a.waitForTimeout(1000);
  const toasts = (await a.evaluate(() => (window as unknown as { __toasts: string[] }).__toasts)).slice(before);
  expect(toasts.length, `one notice at most for the lost race: ${JSON.stringify(toasts)}`).toBeLessThanOrEqual(1);
  expect((await vera.get<{ status: string }[]>(`/workspaces/${team}/documents/${other.doc.id}/suggestions`)).map((s) => s.status)).toEqual(['Accepted']);
});

test('the Review page decides changes across documents, takes one back, and hears why another was rejected', async ({ browser }) => {
  const first = await withSuggestion(`Review one ${RUN}`);
  const second = await withSuggestion(`Review two ${RUN}`);
  const { page } = await signIn(browser, 'vera', { path: `/w/${team}` });
  const total = async () => (await vera.get<{ total: number }>(`/workspaces/${team}/review?limit=0`)).total;
  const before = await total();
  await expect(page.getByTestId('nav-review-count')).toContainText(String(before));
  await page.getByTestId('nav-review').click();
  const item = (id: string) => page.locator(`[data-review="${id}"]`);
  const one = item(first.suggestionId);
  await expect(one.locator('ins').first()).toHaveText('Updated');
  await expect(one.getByTestId('citation').first()).toContainText('Acme pricing');
  await page.screenshot({ path: OUT + 'review-page.png', fullPage: true });

  // From the keyboard: accept, then take it back.
  await one.focus();
  await page.keyboard.press('a');
  await expect(one.getByTestId('review-decided')).toContainText('Accepted');
  await expect(page.getByTestId('nav-review-count')).toContainText(String(before - 1));
  await page.keyboard.press('u');
  await expect(one.getByTestId('accept')).toBeVisible();
  await expect.poll(total).toBe(before);
  expect((await vera.document(team, first.doc.id)).changesWaiting).toBe(1);

  const two = item(second.suggestionId);
  await two.getByTestId('reject').click();
  await two.getByTestId('reason-SourceWrong').click();
  await expect(two.getByTestId('reason-SourceWrong')).toHaveAttribute('aria-pressed', 'true');
  await page.screenshot({ path: OUT + 'review-page-decided.png', fullPage: true });
  const rejected = await vera.get<{ id: string; status: string; rejectReason: string }[]>(`/workspaces/${team}/documents/${second.doc.id}/suggestions`);
  expect(rejected[0]).toMatchObject({ status: 'Rejected', rejectReason: 'SourceWrong' });

  // In the editor the toast has Undo: the change waits again, in the text and in the panel.
  await openEditor(page, team, first.doc.id);
  await openChanges(page);
  await page.getByTestId(`change-${first.suggestionId}`).getByTestId('reject').click();
  await expect(pendingMarks(page)).toHaveCount(0);
  await page.getByTestId('toast-undo').click();
  await expect(inserted(page)).toBeVisible();
  await expect(page.getByTestId(`change-${first.suggestionId}`)).toBeVisible();
});

/** Its change keeps waiting, for the last test too: the workspace has room for 12 live sections. */
let waiting: Awaited<ReturnType<typeof withSuggestion>>;

test('a Viewer sees the pending change in its state, but no controls, no card and no suggestions requests', async ({ browser }) => {
  waiting = await withSuggestion(`Waiting ${RUN}`);
  const { doc } = waiting;
  const { context, page } = await signIn(browser, 'xena');
  const requested: string[] = [];
  context.on('request', (r) => {
    if (/\/suggestions/.test(r.url())) requested.push(`${r.method()} ${r.url()}`);
  });
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('save-status')).toHaveText('View only');
  const header = page.locator('app-live-section-view').first();
  await expect(header.getByTestId('live-state')).toHaveText('1 change waiting');
  await expect(header.getByTestId('live-show-changes')).toHaveCount(0);
  await expect(header.getByTestId('live-update-now')).toHaveCount(0);
  await expect(header.getByTestId('live-settings')).toHaveCount(0);
  // The reader view (C18): no pending change reaches a Viewer's browser at all; the text it would replace is plain,
  // and no card opens.
  await expect(page.locator('.ProseMirror ins[data-suggestion-id], .ProseMirror del[data-suggestion-id], .ProseMirror [data-suggestion-op]')).toHaveCount(0);
  const old = page.locator('.ProseMirror p', { hasText: 'Starter costs $12 a month.' });
  await expect(old).toBeVisible();
  await old.hover();
  await page.waitForTimeout(500);
  await expect(page.getByTestId('suggestion-card')).toHaveCount(0);
  await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-changes').click();
  await expect(page.getByTestId('changes-viewer')).toBeVisible();
  await expect(page.getByTestId('accept')).toHaveCount(0);
  expect(requested).toEqual([]);
  await page.locator('.ProseMirror p', { hasText: 'Closing notes.' }).click({ clickCount: 3 });
  await expect(page.getByTestId('keep-current')).toHaveCount(0);

  // They can ask for a review, and whoever made the document hears about it.
  await header.getByTestId('live-ask-review').click();
  await expect(header.getByTestId('live-ask-review')).toHaveText('Review asked for');
  await expect
    .poll(async () =>
      (await vera.get<{ items: { kind: string; documentId: string }[] }>('/notifications?unread=true')).items.filter(
        (n) => n.kind === 'ReviewRequested' && n.documentId === doc.id
      ).length
    )
    .toBe(1);
});

test('markup in a source name and a section title stays text, in the card and in notifications', async ({ browser }) => {
  const evilSource = await vera.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
    connectorType: 'Manual',
    name: `Price list ${EVIL}`,
    connectionConfig: 'Starter plan costs $15 per month.',
  });
  const doc = await vera.createDocument(team, projectId, `Markup ${RUN}`, `Starter costs $12 a month.\n\nClosing notes.`);
  const ids = await blockIds(vera, team, doc);
  const created = await vera.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: `Pricing ${EVIL}`,
    instruction: 'The Starter plan.',
    inputs: [{ kind: 'Source', sourceId: evilSource.id }],
    placement: { wrapBlocks: [ids[0]] },
  });
  await pendingSuggestion(vera, team, doc.id, created.id);
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, doc.id);
  await expect(live(page, created.id).getByTestId('live-title')).toHaveText(`Pricing ${EVIL}`);
  await inserted(page).hover();
  await expect(page.getByTestId('suggestion-card').getByTestId('citation').first()).toContainText(`Price list ${EVIL}`);
  await page.goto(`${APP}/notifications`);
  await expect(page.getByTestId('notification').filter({ hasText: `Pricing ${EVIL}` }).first()).toBeVisible();
  await expect(page.locator('img[src="x"]')).toHaveCount(0);
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss)).toBeUndefined();
});

test('a Watch section goes stale when its source changes; Suggest an update makes a suggestion', async ({ browser }) => {
  const watched = await vera.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
    connectorType: 'Manual',
    name: 'Competitor notes',
    connectionConfig: 'Their Starter plan costs $15 per month.',
  });
  const doc = await vera.createDocument(team, projectId, `Stale ${RUN}`, 'How we compare: cheaper.\n\nEnd.');
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p', { hasText: 'How we compare' }).click({ clickCount: 3 });
  await page.getByTestId('keep-current').click();
  await page.getByTestId(`section-input-source:${watched.id}`).check();
  await page.getByTestId('section-more-options').click();
  await page.getByTestId('section-mode-Watch').click();
  const created = page.waitForResponse((r) => r.url().endsWith(`/documents/${doc.id}/sections`) && r.request().method() === 'POST');
  await page.getByTestId('keep-current-create').click();
  const response = await created;
  expect(response.status()).toBe(201);
  // The new section's id from the API: the browser may already have dropped the response body.
  const [{ id }] = (await sections(vera, team, doc.id)) as [LiveSection];
  const header = live(page, id);
  await expect(header.getByTestId('live-mode')).toHaveText('Watch');
  await expect(header.getByTestId('live-state')).toHaveText('Up to date');
  // The first fill records what it watches; then the source changes.
  await expect.poll(async () => (await vera.get<{ status: string }[]>(`/workspaces/${team}/sections/${id}/runs`)).length, { timeout: 30_000 }).toBeGreaterThan(0);
  await vera.put(`/workspaces/${team}/projects/${projectId}/sources/${watched.id}`, {
    name: 'Competitor notes',
    connectionConfig: 'Their Starter plan now costs $18 per month.',
  });
  await expect.poll(async () => (await section(vera, team, id)).state, { timeout: 90_000 }).toBe('Stale');
  await expect(header.getByTestId('live-stale')).toBeVisible({ timeout: 30_000 });
  await expect(header.getByTestId('live-stale')).toContainText('Competitor notes');
  await page.screenshot({ path: OUT + 'live-stale.png' });
  await header.getByTestId('live-suggest-update').click();
  await expect(header.getByTestId('live-state')).toHaveText('1 change waiting', { timeout: 60_000 });
});

test('the Sources tab lists what the live sections read, how fresh it is, and reveals a section reading it', async ({ browser }) => {
  const { doc, sectionId } = waiting;
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, doc.id);
  if (!(await page.getByTestId('panel-tab-sources').isVisible())) await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-sources').click();

  await expect(page.getByTestId('sources-summary')).toHaveText('1 live section, 1 source. 1 change waiting.');
  const line = page.getByTestId('source-line');
  await expect(line).toHaveCount(1);
  await expect(line.locator('h3')).toHaveText('Acme pricing');
  await expect(line.getByTestId('source-next')).toHaveText('When edited');
  // A note is read when it's edited: there's nothing to check.
  await expect(line.getByTestId('source-check')).toHaveCount(0);
  await expect(line.getByTestId('source-reader')).toHaveText('Pricing');
  await line.getByTestId('source-reader').click();
  await expect(live(page, sectionId)).toHaveClass(/is-highlighted/);
});
