// The collab service's mark policy (CONTRACTS C20.3): suggestion and comment marks an editor's browser writes into the
// Y.Doc without the right are stripped within a moment, the text kept; a registered thread's marks (anchored by the
// comments route) aren't.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { editorText, openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

const rae = new Api('rae');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await rae.provision();
  team = (await rae.createTeam(`Marks ${RUN}`)).slug;
  projectId = (await rae.project(team, 'Marks E2E')).id;
});

/** The ProseMirror marks of `name` in the page's editor, with their attrs. */
const marksIn = (page: import('@playwright/test').Page, name: string) =>
  page.evaluate((mark) => {
    const out: unknown[] = [];
    editorOf().state.doc.descendants((n: { isText: boolean; marks: { type: { name: string }; attrs: unknown }[] }) => {
      if (n.isText) for (const m of n.marks) if (m.type.name === mark) out.push(m.attrs);
      return true;
    });
    return out;
  }, name);

test('a suggestion mark or a comment mark written from the console is stripped, the text kept', async ({ browser }) => {
  const doc = await rae.createDocument(team, projectId, `Forged ${RUN}`, 'Plain words here.');
  const { page } = await signIn(browser, 'rae');
  await openEditor(page, team, doc.id);
  await page.evaluate(() => {
    const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    const ydoc = collab.options.document;
    const text = ydoc.getXmlFragment('default').get(0).get(0);
    ydoc.transact(() => {
      // An ID nobody registered, as a pending insertion (readers wouldn't see the words) and as a comment.
      text.format(0, 5, { suggestionInsert: { suggestionId: '11111111-2222-4333-8444-555555555555' } });
      text.format(6, 5, { 'comment--AbCdEf12': { threadId: '66666666-7777-4888-8999-000000000000' } });
    });
  });
  await expect.poll(() => marksIn(page, 'suggestionInsert'), { timeout: 5000 }).toEqual([]);
  await expect.poll(() => marksIn(page, 'comment'), { timeout: 5000 }).toEqual([]);
  expect(await editorText(page)).toBe('Plain words here.');
  await expect.poll(() => storedMarkdown(doc.id)).toContain('Plain words here.');
  const suggestions = await rae.get<unknown[]>(`/workspaces/${team}/documents/${doc.id}/suggestions?status=Pending`);
  expect(suggestions).toEqual([]);
});

test("a thread's own marks, anchored by the comments route, are kept when the editor writes them back", async ({ browser }) => {
  const doc = await rae.createDocument(team, projectId, `Thread ${RUN}`, 'Commented words here.');
  const { page } = await signIn(browser, 'rae');
  await openEditor(page, team, doc.id);
  const blocks = await page.evaluate(() => [editorOf().state.doc.child(0).attrs.id as string]);
  await rae.post(`/workspaces/${team}/documents/${doc.id}/comments`, {
    anchor: { start: { block: blocks[0], offset: 0 }, end: { block: blocks[0], offset: 9 }, quote: 'Commented' },
    body: 'A note.',
  });
  await expect.poll(() => marksIn(page, 'comment')).toHaveLength(1);
  // Typing inside the comment keeps it, and no repair happens.
  await page.locator('.ProseMirror p').first().click();
  await page.keyboard.press('Home');
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowRight');
  await page.keyboard.type('xx');
  await page.waitForTimeout(1500);
  await expect.poll(() => marksIn(page, 'comment')).toHaveLength(1);
});
