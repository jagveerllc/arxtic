// Comments, suggesting mode and print in the editor (CONTRACTS C19, C20, C24.4):
// - A Commenter (a Viewer raised to Comment by a share) comments on a selection; the editor sees the highlight live,
//   then the thread in the Comments tab; a reply with a mention, resolve (the highlight goes) and reopen.
// - A document-level comment, and the deep link ?panel=comments&thread=.
// - Reactions (picked with the keyboard, counted per person) and a thread assigned to a Commenter (C19.8), who is told
//   (CommentAssigned), opens it from the notification and resolves it.
// - Suggesting mode: what one editor types arrives at the other as a suggestion (an <ins> under the person's
//   suggestion), shown in the Changes panel as theirs; the other accepts it; the author can withdraw their own.
// - A Viewer's reader document holds no person's pending text.
// - Print media hides the app and pending insertions, and prints deletions and comments as plain text.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { openEditor, settle } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const tess = new Api('tess');
const umar = new Api('umar');
const vic = new Api('vic');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await Promise.all([tess, umar, vic].map((person) => person.provision()));
  team = (await tess.createTeam(`Editor comments ${RUN}`)).slug;
  await tess.setMember(team, umar, 'viewer');
  await tess.setMember(team, vic, 'member');
  projectId = (await tess.project(team, 'Comments E2E')).id;
});

/** Selects the text `text` in the page's editor (a read-only one too). */
async function select(page: Page, text: string): Promise<void> {
  await page.evaluate((needle) => {
    const editor = editorOf();
    let from = -1;
    editor.state.doc.descendants((node: { isText: boolean; text?: string }, pos: number) => {
      if (from === -1 && node.isText && node.text!.includes(needle)) from = pos + node.text!.indexOf(needle);
    });
    editor.commands.setTextSelection({ from, to: from + needle.length });
    // A read-only view isn't focused: put the DOM selection there too, as a mouse would.
    const { node: startNode, offset: startOffset } = editor.view.domAtPos(from);
    const { node: endNode, offset: endOffset } = editor.view.domAtPos(from + needle.length);
    const range = document.createRange();
    range.setStart(startNode, startOffset);
    range.setEnd(endNode, endOffset);
    getSelection()!.removeAllRanges();
    getSelection()!.addRange(range);
  }, text);
}

async function openComments(page: Page): Promise<void> {
  if ((await page.getByTestId('panel-comments').count()) === 0) {
    if ((await page.locator('app-editor-side-panel').count()) === 0) await page.getByTestId('toggle-panel').click();
    await page.getByTestId('panel-tab-comments').click();
  }
  await expect(page.getByTestId('panel-comments')).toBeVisible();
}

test("a Commenter's comment appears live for an editor; a reply with a mention; resolve and reopen", async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Live comment ${RUN}`, 'Starter costs $12 a month.\n\nTeam costs $40.');
  await tess.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await umar.userId(), access: 'Comment' });
  const { page: commenter } = await signIn(browser, 'umar');
  const { page: editor } = await signIn(browser, 'tess');
  await openEditor(editor, team, doc.id);
  await openEditor(commenter, team, doc.id);
  await expect(commenter.getByTestId('comment-only')).toHaveText('Can comment');

  await select(commenter, '$12 a month');
  await commenter.keyboard.press('Control+Alt+KeyM');
  await expect(commenter.getByTestId('comment-draft')).toContainText('$12 a month');
  await commenter.getByTestId('comment-draft').getByTestId('comment-input').fill('Is this per seat?');
  await commenter.getByTestId('comment-draft').getByTestId('comment-send').click();
  await expect(commenter.getByTestId('comment-thread')).toContainText('Is this per seat?');
  await expect(commenter.locator('.editor-comment')).toHaveText('$12 a month');

  // The editor sees the highlight through Yjs, and the thread once the list is read.
  await expect(editor.locator('.ProseMirror .editor-comment')).toHaveText('$12 a month', { timeout: 10_000 });
  await editor.locator('.ProseMirror .editor-comment').click();
  await expect(editor.getByTestId('panel-comments')).toBeVisible();
  const thread = editor.getByTestId('comment-thread');
  await expect(thread).toContainText('Is this per seat?');
  await expect(thread).toContainText('Umar');

  // A reply with a mention, picked from the menu with the keyboard.
  await thread.getByTestId('comment-reply').click();
  const reply = thread.getByTestId('comment-input');
  await reply.pressSequentially('Yes, ask @Um');
  await expect(editor.getByTestId('comment-mentions')).toContainText('Umar');
  await reply.press('Enter');
  await reply.pressSequentially('for the list.');
  await reply.press('Control+Enter');
  await expect(thread.getByTestId('comment-mention')).toHaveText('@Umar E2e');

  // Resolve: the highlight goes, for both; Reopen brings it back.
  await thread.getByTestId('comment-resolve').click();
  await expect(editor.locator('.ProseMirror .editor-comment')).toHaveCount(0);
  await editor.getByTestId('comments-filter-Resolved').click();
  await editor.getByTestId('comment-reopen').click();
  await expect(editor.locator('.ProseMirror .editor-comment')).toHaveCount(1);
});

test('a comment on the whole document, and the deep link to a thread', async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Doc comment ${RUN}`, 'Short note.');
  const { page } = await signIn(browser, 'tess');
  await openEditor(page, team, doc.id);
  await openComments(page);
  await page.getByTestId('comment-new').click();
  await expect(page.getByTestId('comment-draft')).toContainText('On the whole document');
  await page.getByTestId('comment-draft').getByTestId('comment-input').fill('Needs a title.');
  await page.getByTestId('comment-draft').getByTestId('comment-input').press('Control+Enter');
  await expect(page.getByTestId('comment-thread')).toContainText('Needs a title.');
  const { items: threads } = await tess.get<{ items: { id: string }[] }>(`/workspaces/${team}/documents/${doc.id}/comments`);
  await page.goto(`${APP}/w/${team}/d/${doc.id}?panel=comments&thread=${threads[0]!.id}`);
  await settle(page);
  await expect(page.locator(`[data-thread-id="${threads[0]!.id}"]`)).toHaveClass(/is-active/);
});

test('reactions, and a thread assigned to a Commenter, who is told and resolves it', async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Assigned ${RUN}`, 'Pricing note.');
  await tess.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await umar.userId(), access: 'Comment' });
  const { page } = await signIn(browser, 'tess');
  await openEditor(page, team, doc.id);
  await openComments(page);
  await page.getByTestId('comment-new').click();
  await page.getByTestId('comment-draft').getByTestId('comment-input').fill('Can you check the prices?');
  await page.getByTestId('comment-draft').getByTestId('comment-input').press('Control+Enter');
  const thread = page.getByTestId('comment-thread');
  await expect(thread).toContainText('Can you check the prices?');

  // A reaction picked with the keyboard: the picker opens on its first reaction, the arrow keys move.
  await thread.getByTestId('comment-react').click();
  await expect(page.getByTestId('comment-react-thumbs-up')).toBeFocused();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('Enter');
  const chip = thread.getByTestId('comment-reaction');
  await expect(chip).toHaveAttribute('aria-pressed', 'true');
  await expect(chip).toHaveAccessibleName('1 Heart');

  // Assigned to Umar from the picker, by name.
  await thread.getByTestId('comment-assign').click();
  await page.getByTestId('comment-assign-input').pressSequentially('Um');
  await expect(page.getByTestId('comment-assign-people')).toContainText('Umar');
  await page.getByTestId('comment-assign-input').press('Enter');
  await expect(thread.getByTestId('comment-assignee')).toHaveText(/Assigned to\s+Umar E2e/);

  // Umar is told, opens the thread from the notification, adds his heart and resolves it (the assignee may).
  type Note = { kind: string; text: string; url: string };
  const assigned = async () =>
    (await umar.get<{ items: Note[] }>('/notifications?unread=true')).items.filter((n) => n.kind === 'CommentAssigned' && n.text.endsWith(RUN));
  await expect
    .poll(async () => (await assigned()).map((n) => n.text))
    .toEqual([`Tess E2e assigned you a comment in Assigned ${RUN}`]);
  const note = (await assigned())[0]!;
  const { page: assignee } = await signIn(browser, 'umar');
  await assignee.goto(`${APP}${note.url}`);
  await settle(assignee);
  const theirs = assignee.getByTestId('comment-thread');
  await expect(theirs.getByTestId('comment-assignee')).toHaveText(/Assigned to\s+you\s+by Tess E2e/);
  await theirs.getByTestId('comment-reaction').click();
  await expect(theirs.getByTestId('comment-reaction')).toHaveAccessibleName('2 Heart');
  await expect(theirs.getByTestId('comment-reaction')).toHaveAttribute('aria-pressed', 'true');
  await theirs.getByTestId('comment-resolve').click();
  await expect(assignee.getByTestId('comment-thread')).toHaveCount(0);
  await assignee.getByTestId('comments-filter-Resolved').click();
  await expect(assignee.getByTestId('comment-thread')).toContainText('Resolved by Umar E2e');
});

test('text typed in Suggesting mode reaches the other editor as a suggestion, which they accept', async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Suggesting ${RUN}`, 'Starter costs $12 a month.');
  const { page: author } = await signIn(browser, 'vic');
  const { page: reviewer } = await signIn(browser, 'tess');
  await openEditor(author, team, doc.id);
  await openEditor(reviewer, team, doc.id);

  await author.getByTestId('mode-switch').click();
  await author.getByTestId('mode-suggesting').click();
  await expect(author.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  await author.locator('.ProseMirror p').first().click();
  await author.keyboard.press('End');
  await author.keyboard.type(' Billed yearly.');
  await expect(author.locator('.ProseMirror ins[data-suggestion-id]')).toHaveText(' Billed yearly.');

  await expect(reviewer.locator('.ProseMirror ins[data-suggestion-id]')).toHaveText(' Billed yearly.', { timeout: 10_000 });
  // The collab service kept the marks (C20.3): they're in what it stored.
  await expect.poll(() => tess.markdown(team, doc.id)).not.toContain('Billed yearly');
  if ((await reviewer.locator('app-editor-side-panel').count()) === 0) await reviewer.getByTestId('toggle-panel').click();
  await reviewer.getByTestId('panel-tab-changes').click();
  const card = reviewer.getByTestId('change-group');
  await expect(card).toContainText('Vic');
  await card.getByTestId('accept').click();
  await expect(reviewer.locator('.ProseMirror ins[data-suggestion-id]')).toHaveCount(0);
  await expect(reviewer.locator('.ProseMirror')).toContainText('Starter costs $12 a month. Billed yearly.');
  await expect.poll(() => tess.markdown(team, doc.id)).toContain('Billed yearly.');

  // The author's next suggestion, withdrawn by them. (Typed once the accept has reached them; typed before, it would
  // still end up in a new suggestion, moments later, while a card for the accepted one would be stale.)
  await expect(author.locator('.ProseMirror ins[data-suggestion-id]')).toHaveCount(0);
  await author.keyboard.type(' Or monthly.');
  await expect(author.locator('.ProseMirror ins[data-suggestion-id]')).toHaveText(' Or monthly.');
  if ((await author.locator('app-editor-side-panel').count()) === 0) await author.getByTestId('toggle-panel').click();
  await author.getByTestId('panel-tab-changes').click();
  // The new suggestion's card (the accepted one isn't pending): the API lists it a few seconds after collab saved it.
  type Pending = { id: string; author: { kind: string } };
  const pending = () => vic.get<Pending[]>(`/workspaces/${team}/documents/${doc.id}/suggestions?status=Pending`);
  await expect.poll(async () => (await pending()).length, { timeout: 30_000 }).toBe(1);
  const next = (await pending())[0]!;
  const mine = author.getByTestId(`change-${next.id}`);
  await expect(mine).toContainText('Or monthly', { timeout: 30_000 });
  await expect(author.getByTestId('change-group')).toContainText('(you)');
  await mine.getByTestId('withdraw').click();
  await expect(author.getByRole('status').filter({ hasText: 'Withdrawn' })).toBeVisible();
  await expect(author.locator('.ProseMirror')).not.toContainText('Or monthly');
});

test("a Viewer's reader document holds none of a person's pending text", async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Person canary ${RUN}`, 'Plain text.');
  const { page: author } = await signIn(browser, 'vic');
  await openEditor(author, team, doc.id);
  await author.getByTestId('mode-switch').click();
  await author.getByTestId('mode-suggesting').click();
  await expect(author.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  await author.locator('.ProseMirror p').first().click();
  await author.keyboard.press('End');
  await author.keyboard.type(' PERSON-CANARY');
  await expect(author.locator('.ProseMirror ins[data-suggestion-id]')).toContainText('PERSON-CANARY');
  const { page: viewer } = await signIn(browser, 'umar');
  await openEditor(viewer, team, doc.id);
  const state = await viewer.evaluate(() => {
    const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    const ydoc = collab.options.document;
    return ydoc.getXmlFragment('default').toString() as string;
  });
  expect(state).not.toContain('PERSON-CANARY');
  expect(state).not.toContain('suggestion');
});

test('print media hides the app and pending insertions, and prints the accepted text', async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Print ${RUN}`, 'Starter costs $12 a month.');
  const { page: author } = await signIn(browser, 'vic');
  await openEditor(author, team, doc.id);
  await author.getByTestId('mode-switch').click();
  await author.getByTestId('mode-suggesting').click();
  await expect(author.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  await author.locator('.ProseMirror p').first().click();
  await author.keyboard.press('End');
  await author.keyboard.type(' PENDING-PRINT');
  // "Starter" deleted, as a suggestion (Home doesn't move the caret in a macOS browser, so by command).
  await author.evaluate(() => editorOf().commands.deleteRange({ from: 1, to: 8 }));
  await author.emulateMedia({ media: 'print' });
  await expect(author.locator('.editor-header')).toBeHidden();
  await expect(author.locator('aside')).toBeHidden();
  await expect(author.locator('.ProseMirror ins[data-suggestion-id]')).toBeHidden();
  const del = author.locator('.ProseMirror del[data-suggestion-id]');
  await expect(del).toBeVisible();
  expect(await del.evaluate((el) => getComputedStyle(el).textDecorationLine)).toBe('none');
  await author.screenshot({ path: `${OUT}editor-4-print.png`, fullPage: true });
});

// While Suggesting is being switched on (POST person-suggestion in flight), the editor takes no changes, so nothing the
// person types then goes in as a direct edit.
test('keystrokes while Suggesting is being switched on become a suggestion, not a direct edit', async ({ browser }) => {
  const doc = await tess.createDocument(team, projectId, `Switching ${RUN}`, 'Starter costs $12 a month.');
  const { page: author } = await signIn(browser, 'vic');
  await openEditor(author, team, doc.id);
  // The person-suggestion request takes two seconds, as on a slow network or a busy server.
  await author.route('**/person-suggestion', async (route) => {
    await new Promise((r) => setTimeout(r, 2_000));
    await route.continue();
  });
  await author.locator('.ProseMirror p').first().click();
  await author.keyboard.press('End');
  await author.getByTestId('mode-switch').click();
  await author.getByTestId('mode-suggesting').click();
  // The person chose Suggesting and goes on typing before the switch has finished.
  await author.locator('.ProseMirror p').first().click();
  await author.keyboard.press('End');
  await author.keyboard.type(' SWITCHING-WORDS');
  await expect(author.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  // Either the words wait as the person's suggestion, or the editor refused them; never a direct edit. The stored
  // projection's Markdown is the accepted text (it is stored within the save debounce, 10 s at most).
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 20_000 }).toContain('Starter costs');
  await author.waitForTimeout(11_000);
  const typed = await author.locator('.ProseMirror p').first().innerHTML();
  expect(storedMarkdown(doc.id), `the editor shows: ${typed}`).not.toContain('SWITCHING-WORDS');
});
