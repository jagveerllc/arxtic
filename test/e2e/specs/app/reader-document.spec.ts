// No pending canary in a Viewer's browser (CONTRACTS C17, C18, C18.5's leak checklist), the reader document's live
// updates and its presence:
// - A Viewer's token names `view:<id>`, and the Viewer's whole Y.Doc (binary and decoded) never holds the text of a
//   pending AI suggestion, a suggestion mark or attribute, or a comment mark, while the owner's does.
// - An accepted change reaches the Viewer within ReaderMaxWaitMs (2 s) plus slack.
// - Presence: the owner sees the Viewer as viewing, with no caret; the Viewer sees the owner, also without a caret.
// - A Member demoted to Viewer while connected moves to the reader document (C17: the SPA rebuilds its session when
//   the new token's documentName differs) and still sees the document, without the pending change.
import { expect, test, type Page } from '@playwright/test';
// `editorOf()` is the page's editor (lib/editor.ts EDITOR_PROBE, which the suite installs in every context; its
// global type is declared there).
import { Api } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import { blockIds, pendingSuggestion, stubMarkdown, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const olga = new Api('olga');
const pete = new Api('pete');
const quin = new Api('quin');
let team = '';
let projectId = '';
let noteId = '';

test.beforeAll(async () => {
  await Promise.all([olga, pete, quin].map((person) => person.provision()));
  team = (await olga.createTeam(`Readers ${RUN}`)).slug;
  await olga.setMember(team, pete, 'viewer');
  await olga.setMember(team, quin, 'member');
  projectId = (await olga.project(team, 'Reader E2E')).id;
  noteId = (
    await olga.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.',
    })
  ).id;
});

/**
 * What the page's Y.Doc holds, item by item as it is stored (every client's structs: text, format and attribute
 * names and values, element names), and as XML. Deleted text that Yjs garbage-collected is gone from both.
 */
const yState = (page: Page) =>
  page.evaluate(() => {
    const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    const ydoc = collab.options.document;
    const parts: string[] = [];
    for (const structs of ydoc.store.clients.values()) {
      for (const s of structs as { parentSub?: string; content?: Record<string, unknown> }[]) {
        if (s.parentSub) parts.push(s.parentSub);
        const c = s.content;
        if (!c) continue;
        for (const key of ['str', 'key']) if (typeof c[key] === 'string') parts.push(c[key] as string);
        for (const key of ['value', 'arr']) if (c[key] !== undefined) parts.push(JSON.stringify(c[key]));
        const type = c['type'] as { nodeName?: string } | undefined;
        if (type?.nodeName) parts.push(type.nodeName);
      }
    }
    return { items: parts.join(''), xml: ydoc.getXmlFragment('default').toString() as string };
  });

async function withPendingSuggestion(title: string) {
  const doc = await olga.createDocument(team, projectId, title, '## Pricing\n\nStarter costs $12 a month.\n\nClosing notes.');
  const ids = await blockIds(olga, team, doc);
  const created = await olga.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Pricing',
    instruction: 'The Starter plan and its monthly price.',
    inputs: [{ kind: 'Source', sourceId: noteId }],
    placement: { wrapBlocks: ids.slice(0, 2) },
  });
  const suggestion = await pendingSuggestion(olga, team, doc.id, created.id);
  return { doc, sectionId: created.id, suggestion };
}

test('a Viewer reads the reader document: no pending text, suggestion marks or comment marks reach the browser', async ({ browser }) => {
  const { doc, suggestion } = await withPendingSuggestion(`Canary ${RUN}`);
  const token = await pete.post<{ documentName: string }>(`/workspaces/${team}/documents/${doc.id}/collab-token`);
  expect(token.documentName).toBe(`view:${doc.id}`);

  const { page: viewer } = await signIn(browser, 'pete');
  const { page: owner } = await signIn(browser, 'olga');
  await openEditor(owner, team, doc.id);
  await openEditor(viewer, team, doc.id);
  // The pending stub text is in the owner's document, and nowhere in the Viewer's.
  // The stub's words ("Updated by the stub model, run aa."): Yjs keeps them as separate items, in no document order,
  // so each distinctive word is looked for on its own. The document never has them otherwise.
  const canary = ['Updated', 'stub'];
  await expect.poll(async () => (await yState(owner)).items).toContain('Updated');
  expect((await yState(owner)).items).toContain('stub');
  const seen = await yState(viewer);
  for (const leak of [...canary, 'suggestionInsert', 'suggestionDelete', 'suggestion', 'comment', suggestion.id]) {
    expect(seen.items, leak).not.toContain(leak);
    expect(seen.xml, leak).not.toContain(leak);
  }
  await expect(viewer.locator('.ProseMirror')).toContainText('Starter costs $12 a month.');
  await expect(viewer.locator('.ProseMirror ins, .ProseMirror del, .ProseMirror [data-suggestion-op]')).toHaveCount(0);

  // Accepted, it reaches the Viewer within the reader's maximum wait (2 s) and some slack.
  const accepted = Date.now();
  await olga.post(`/workspaces/${team}/suggestions/${suggestion.id}/accept`);
  await expect(viewer.locator('.ProseMirror')).toContainText(stubMarkdown(1).replace(/\.$/, ''), { timeout: 5000 });
  expect(Date.now() - accepted).toBeLessThan(5000);
});

test('presence crosses between the document and its reader document, without carets', async ({ browser }) => {
  const doc = await olga.createDocument(team, projectId, `Presence ${RUN}`, 'Shared text.');
  const { page: viewer } = await signIn(browser, 'pete');
  const { page: owner } = await signIn(browser, 'olga');
  await openEditor(viewer, team, doc.id);
  await openEditor(owner, team, doc.id);
  await owner.locator('.ProseMirror p').first().click();
  await owner.keyboard.press('End');
  await expect(owner.getByTestId('presence')).toContainText('Pete E2e, viewing');
  await expect(viewer.getByTestId('presence')).toContainText('Olga');
  await owner.waitForTimeout(1500);
  for (const page of [owner, viewer]) {
    await expect(page.locator('.collaboration-carets__caret:not([hidden])')).toHaveCount(0);
    await expect(page.locator('.collaboration-carets__selection')).toHaveCount(0);
  }
  // Typing reaches the Viewer through the reader document.
  await owner.keyboard.type(' Live for readers.');
  await expect(viewer.locator('.ProseMirror')).toContainText('Shared text. Live for readers.', { timeout: 5000 });
});

// C17: a session whose new token names another document is rebuilt with a fresh Y.Doc.
test('a Member demoted to Viewer while connected moves to the reader document, without the pending change', async ({ browser }) => {
  const { doc } = await withPendingSuggestion(`Demoted ${RUN}`);
  const { page } = await signIn(browser, 'quin');
  await openEditor(page, team, doc.id);
  // A pending replace shows as interleaved deleted and inserted words, so the inserted ones are looked for.
  await expect(page.locator('.ProseMirror ins[data-suggestion-id]').first()).toBeVisible();
  await expect(page.locator('.ProseMirror ins[data-suggestion-id]')).toContainText(['Updated']);
  await olga.setMember(team, quin, 'viewer');
  await expect(page.getByTestId('save-status')).toHaveText('View only', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror ins, .ProseMirror del')).toHaveCount(0);
  await expect(page.locator('.ProseMirror')).toContainText('Starter costs $12 a month.');
  expect((await yState(page)).items).not.toContain('Updated');
  await olga.setMember(team, quin, 'member');
});
