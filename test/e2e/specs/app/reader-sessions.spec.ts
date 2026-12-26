// The editor's reader sessions, signed images and the drag handle (CONTRACTS C17, C18, C22):
// - A Viewer's reader session (view:) never reuses its Y.Doc: after the collab service restarts, the page reconnects
//   on a fresh one, shows the document once (no duplicated text from a rebuilt reader document merging with the old
//   copy), and never shows the spinner again.
// - A Viewer raised to Comment by a share reconnects to the full document at their next reconnect, without a reload:
//   the pending change appears, and the page stops reading the accepted view.
// - (A Member demoted to Viewer while connected moving to the reader document is in reader-document.spec.ts.)
// - Images come from signed URLs, for the Viewer too.
// - The drag handle follows its block when the side panel opens.
import { expect, test, type Page } from '@playwright/test';
import { Api, fileForm } from '../../lib/api.ts';
import { PNG, openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import { blockIds, pendingSuggestion, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { startService, stopService } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const rhea = new Api('rhea');
const sol = new Api('sol');
let team = '';
let projectId = '';
let noteId = '';

test.beforeAll(async () => {
  await Promise.all([rhea, sol].map((person) => person.provision()));
  team = (await rhea.createTeam(`Reader sessions ${RUN}`)).slug;
  await rhea.setMember(team, sol, 'viewer');
  projectId = (await rhea.project(team, 'Reader sessions E2E')).id;
  noteId = (
    await rhea.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.',
    })
  ).id;
});

/** The page's collab session: its document name, and whether its Y.Doc is the one it started with. */
const sessionOf = (page: Page) =>
  page.evaluate(() => {
    const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    const provider = collab.options.provider as { configuration: { name: string } };
    const ydoc = collab.options.document as { guid: string };
    return { name: provider.configuration.name, ydoc: ydoc.guid };
  });

test('a reader reconnects on a fresh Y.Doc after the collab service restarts, with the text once', async ({ browser }) => {
  const doc = await rhea.createDocument(team, projectId, `Fresh ${RUN}`, 'One paragraph, once.');
  const { page } = await signIn(browser, 'sol');
  await openEditor(page, team, doc.id);
  const before = await sessionOf(page);
  expect(before.name).toBe(`view:${doc.id}`);

  stopService('collab');
  await startService('collab');
  await expect.poll(async () => (await sessionOf(page)).ydoc, { timeout: 60_000 }).not.toBe(before.ydoc);
  await expect(page.getByTestId('save-status')).toHaveText('View only', { timeout: 30_000 });
  await expect(page.getByTestId('editor-loading')).toHaveCount(0);
  const text = await page.locator('.ProseMirror').innerText();
  expect(text.split('One paragraph, once.').length - 1).toBe(1);
});

test('a Viewer raised to Comment by a share reaches the full document at the next reconnect, without a reload', async ({ browser }) => {
  const doc = await rhea.createDocument(team, projectId, `Raised ${RUN}`, '## Pricing\n\nStarter costs $12 a month.');
  const ids = await blockIds(rhea, team, doc);
  const created = await rhea.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Pricing',
    instruction: 'The Starter plan and its monthly price.',
    inputs: [{ kind: 'Source', sourceId: noteId }],
    placement: { wrapBlocks: ids },
  });
  await pendingSuggestion(rhea, team, doc.id, created.id);
  const { page } = await signIn(browser, 'sol');
  await openEditor(page, team, doc.id);
  // The reader view: no pending change (its words would show as <ins>, interleaved with the <del> ones).
  await expect(page.locator('.ProseMirror ins, .ProseMirror del')).toHaveCount(0);
  const marker = await page.evaluate(() => ((window as unknown as { __sameTab: number }).__sameTab = Date.now()));

  await rhea.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await sol.userId(), access: 'Comment' });
  // A raised level applies at the next reconnect (C16.7): restart the collab service rather than wait 15 minutes.
  stopService('collab');
  await startService('collab');
  await expect.poll(async () => (await sessionOf(page)).name, { timeout: 60_000 }).toBe(`doc:${doc.id}`);
  await expect(page.locator('.ProseMirror ins[data-suggestion-id]').first()).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('.ProseMirror ins[data-suggestion-id]')).toContainText(['Updated']);
  await expect(page.locator('[data-testid="editor"]')).not.toHaveClass(/is-accepted-view/);
  // The same page: no reload happened.
  expect(await page.evaluate(() => (window as unknown as { __sameTab: number }).__sameTab)).toBe(marker);
});

test('images come from signed URLs, for the Viewer too', async ({ browser }) => {
  const doc = await rhea.createDocument(team, projectId, `Images ${RUN}`, 'Before the image.');
  const file = await rhea.post<{ id: string }>(
    `/workspaces/${team}/files`,
    fileForm({ name: 'dot.png', type: 'image/png', body: PNG }, { documentId: doc.id })
  );
  const { page } = await signIn(browser, 'rhea');
  await openEditor(page, team, doc.id);
  await page.evaluate((fileId) => editorOf().chain().focus('end').insertContent({ type: 'image', attrs: { fileId } }).run(), file.id);
  const img = page.getByTestId('image-img');
  await expect(img).toBeVisible();
  const src = (await img.getAttribute('src')) ?? '';
  expect(src).toMatch(/^\/api\/files\/[0-9a-f-]{36}\?exp=\d+&sig=/);
  expect(await img.evaluate((el: HTMLImageElement) => el.naturalWidth)).toBe(16);
  // The Viewer's reader document shows it too, from their own signed URL.
  const { page: viewer } = await signIn(browser, 'sol');
  await openEditor(viewer, team, doc.id);
  await expect(viewer.getByTestId('image-img')).toBeVisible();
  expect(await viewer.getByTestId('image-img').evaluate((el: HTMLImageElement) => el.naturalWidth)).toBe(16);
});

test('the drag handle follows its block when the side panel opens', async ({ browser }) => {
  const doc = await rhea.createDocument(team, projectId, `Handle ${RUN}`, 'First block.\n\nSecond block.');
  const { page } = await signIn(browser, 'rhea');
  await page.evaluate(() => localStorage.removeItem('arxtic.editorPanels'));
  await openEditor(page, team, doc.id);
  const block = page.locator('.ProseMirror > p').nth(1);
  await block.hover();
  const handle = page.locator('.editor-drag-handle');
  await expect(handle).toBeVisible();
  const gap = async () => {
    const [h, b] = await Promise.all([handle.boundingBox(), block.boundingBox()]);
    return Math.round(b!.x - h!.x);
  };
  const before = await gap();
  const blockBefore = (await block.boundingBox())!.x;
  // The pointer stays on the block while the layout moves under it (as when "1 change waiting" in a live section's
  // header opens the panel): a click that doesn't move the pointer.
  await page.getByTestId('toggle-panel').evaluate((button: HTMLElement) => button.click());
  await expect.poll(async () => (await block.boundingBox())!.x).not.toBe(blockBefore);
  await expect(handle).toBeVisible();
  await expect.poll(gap).toBe(before);
});
