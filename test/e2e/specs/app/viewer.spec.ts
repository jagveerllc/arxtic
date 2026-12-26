// Viewer limits with real accounts: a Viewer in a team reads the live document but can't change it through the page,
// the console, the Y.Doc or the API; editors never see a Viewer's caret; and someone demoted or removed while
// connected loses edit access at once (CONTRACTS C6, C7 revocation, C12 access).
import { expect, test, type Page } from '@playwright/test';
import { Api, fileForm } from '../../lib/api.ts';
import { PNG, editorText, openEditor } from '../../lib/editor.ts';
import { OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

const gus = new Api('gus');
const hal = new Api('hal');
const ida = new Api('ida');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await Promise.all([gus, hal, ida].map((person) => person.provision()));
  team = (await gus.createTeam(`Viewers ${RUN}`)).slug;
  await gus.setMember(team, hal, 'viewer');
  projectId = (await gus.project(team, 'Viewer E2E')).id;
});

const claims = (token: string) => JSON.parse(Buffer.from(token.split('.')[1]!, 'base64url').toString()) as Record<string, unknown>;

test('a Viewer reads the live document: no tools, no title field, no import, no naming or restoring versions', async ({ browser }) => {
  const doc = await gus.createDocument(team, projectId, `Read me ${RUN}`, 'Read me.\n\n| a | b |\n| - | - |\n| 1 | 2 |');
  const { page: viewer } = await signIn(browser, 'hal');
  const { page: owner } = await signIn(browser, 'gus');
  await openEditor(viewer, team, doc.id);
  await openEditor(owner, team, doc.id);

  await expect(viewer.getByTestId('view-only')).toBeVisible();
  await expect(viewer.getByTestId('save-status')).toHaveText('View only');
  await expect(viewer.getByTestId('editor-toolbar')).toHaveCount(0);
  await expect(viewer.locator('textarea#document-title')).toHaveCount(0);
  await expect(viewer.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'false');
  await viewer.getByTestId('more-menu').click();
  await expect(viewer.getByTestId('copy-document-link')).toBeFocused();
  await expect(viewer.getByTestId('export-markdown')).toBeVisible();
  await expect(viewer.getByTestId('import-markdown')).toHaveCount(0);
  await viewer.keyboard.press('Escape');
  await expect(viewer.getByTestId('export-markdown')).toHaveCount(0);
  await viewer.getByTestId('toggle-panel').click();
  await viewer.getByTestId('panel-tab-history').click();
  await expect(viewer.getByTestId('name-version')).toHaveCount(0);
  await viewer.getByTestId('version-1').click();
  await expect(viewer.getByTestId('restore-version')).toHaveCount(0);

  // Live: the owner's edit reaches the Viewer.
  await owner.locator('.ProseMirror p').first().click();
  await owner.keyboard.press('End');
  await owner.keyboard.type(' Updated live.');
  await expect.poll(() => editorText(viewer)).toContain('Read me. Updated live.');

  // Typing does nothing.
  await viewer.locator('.ProseMirror p').first().click();
  await viewer.keyboard.type('vandalism');
  expect(await editorText(viewer)).not.toContain('vandalism');
  await viewer.screenshot({ path: OUT + 'viewer-editor.png' });
});

test('a Viewer is refused by the API: tokens are view-only, and every change is 403', async () => {
  const doc = await gus.createDocument(team, projectId, `API ${RUN}`, 'Server side.');
  const token = await hal.post<{ token: string; documentName: string }>(`/workspaces/${team}/documents/${doc.id}/collab-token`);
  expect(claims(token.token)).toMatchObject({ acc: 'view', doc: doc.id, aud: 'arxtic-collab', iss: 'arxtic-api' });
  expect(token.documentName).toBe(`view:${doc.id}`);
  const ownerToken = await gus.post<{ token: string }>(`/workspaces/${team}/documents/${doc.id}/collab-token`);
  expect(claims(ownerToken.token)['acc']).toBe('edit');
  const lifetime = (claims(ownerToken.token)['exp'] as number) - (claims(ownerToken.token)['iat'] as number);
  expect(lifetime).toBeLessThanOrEqual(900);

  const [version] = await hal.versions(team, doc.id);
  for (const [method, path, body] of [
    ['PUT', `/workspaces/${team}/documents/${doc.id}`, { title: 'hacked' }],
    ['POST', `/workspaces/${team}/documents/${doc.id}/versions`, { name: 'x' }],
    ['POST', `/workspaces/${team}/documents/${doc.id}/versions/${version!.id}/restore`, undefined],
    ['DELETE', `/workspaces/${team}/documents/${doc.id}`, undefined],
    ['POST', `/workspaces/${team}/documents`, { projectId, title: 'Mine' }],
    ['POST', `/workspaces/${team}/files`, fileForm({ name: 'x.png', type: 'image/png', body: PNG }, { documentId: doc.id })],
    ['POST', `/workspaces/${team}/documents/import`, fileForm({ name: 'x.md', type: 'text/markdown', body: '# x' }, { projectId })],
  ] as const) {
    const r = await hal.call(method, path, body);
    expect(r.status, `${method} ${path}`).toBe(403);
  }
  // Reading is fine.
  expect((await hal.call('GET', `/workspaces/${team}/documents/${doc.id}/export?format=md`)).text).toContain('Server side.');
  expect((await hal.document(team, doc.id)).title).toBe(`API ${RUN}`);
});

test('a Viewer’s console writes change nothing, and editors never see a Viewer’s caret', async ({ browser }) => {
  const doc = await gus.createDocument(team, projectId, `Console ${RUN}`, 'Original text.');
  const { page: viewer } = await signIn(browser, 'hal');
  await openEditor(viewer, team, doc.id);
  await viewer.evaluate(() => {
    const editor = editorOf();
    editor.commands.insertContentAt(1, 'CMD ');
    editor.view.dispatch(editor.state.tr.insertText('TR ', 1));
    const collab = editor.extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    collab.options.document.getXmlFragment('default').get(0).get(0).insert(0, 'YJS ');
  });
  const local = await editorText(viewer);
  expect(local).not.toContain('CMD');
  expect(local).not.toContain('TR ');
  await viewer.waitForTimeout(3000);
  const stored = storedMarkdown(doc.id);
  for (const marker of ['YJS', 'CMD', 'TR ']) expect(stored).not.toContain(marker);
  expect(await gus.markdown(team, doc.id)).not.toContain('YJS');

  // An editor opens it while the Viewer is connected: the Viewer is in presence, marked viewing, with no caret.
  const { page: owner } = await signIn(browser, 'gus');
  await openEditor(owner, team, doc.id);
  await viewer.locator('.ProseMirror').click();
  await viewer.keyboard.press('End');
  await expect(owner.locator('.editor-avatar.is-viewer')).toHaveCount(1);
  await expect(owner.getByTestId('presence')).toContainText('Hal E2e, viewing');
  await owner.waitForTimeout(1500);
  await expect(owner.locator('.collaboration-carets__caret:not([hidden])')).toHaveCount(0);
  await expect(owner.locator('.collaboration-carets__selection')).toHaveCount(0);
});

test('demoted to Viewer while connected, a Member loses edit access at once; removed, they lose the document', async ({ browser }) => {
  await gus.setMember(team, ida, 'member');
  const doc = await gus.createDocument(team, projectId, `Revoked ${RUN}`, 'Shared text.');
  const { page } = await signIn(browser, 'ida');
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('save-status')).toHaveText('Saved');
  const typeAtEnd = async (p: Page, text: string) => {
    await p.locator('.ProseMirror p').first().click();
    await p.keyboard.press('End');
    await p.keyboard.type(text);
  };
  await typeAtEnd(page, ' Ida edits.');
  await expect.poll(() => gus.markdown(team, doc.id)).toContain('Ida edits.');

  await gus.setMember(team, ida, 'viewer');
  await expect(page.getByTestId('save-status')).toHaveText('View only', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'false');
  await page.evaluate(() => {
    const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    collab.options.document.getXmlFragment('default').get(0).get(0).insert(0, 'LATE ');
  });
  await page.waitForTimeout(3000);
  expect(await gus.markdown(team, doc.id)).not.toContain('LATE');

  await gus.removeMember(team, ida);
  await expect(page.getByTestId('connection-denied').or(page.getByText(/not found|no longer have access/i)).first()).toBeVisible({
    timeout: 30_000,
  });
  expect((await ida.call('POST', `/workspaces/${team}/documents/${doc.id}/collab-token`)).status).toBe(404);
});
