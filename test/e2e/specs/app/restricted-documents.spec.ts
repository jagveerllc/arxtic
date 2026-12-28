// Restricted documents (CONTRACTS C16.9) and "Can suggest" (C16.1, C20.3):
// - the owner restricts a document from the share dialog: a Member's open editor closes, and the document is gone for them
//   from the lists, search and their inputs; an Admin still opens it; the Member edits it again once they are added;
// - a guest at Suggest opens the document in Suggesting, writes, and withdraws one suggestion; the owner accepts another;
// - they add a line break, press Enter and make text bold, and all of it is a suggestion too;
// - a direct change written from the guest's console never reaches the document, and their editor stops and says so.
//
// Users: nora (the owner), omar (a Member), petra (an Admin), quin (a guest).
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { editorText, openEditor, settle } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { suggestions } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const nora = new Api('nora');
const omar = new Api('omar');
const petra = new Api('petra');
const quin = new Api('quin');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await Promise.all([nora, omar, petra, quin].map((person) => person.provision()));
  team = (await nora.createTeam(`Restricted ${RUN}`)).slug;
  await nora.setMember(team, omar, 'member');
  await nora.setMember(team, petra, 'admin');
  await Promise.all([omar.sync(), petra.sync()]);
  projectId = (await nora.project(team, 'Restricted E2E')).id;
});

const listed = async (person: Api, id: string) =>
  (await person.get<DocumentDetail[]>(`/workspaces/${team}/documents?projectId=${projectId}`)).some((d) => d.id === id);
const inserted = (page: Page) => page.locator('.ProseMirror ins[data-suggestion-id]');

test('a restricted document is gone for a member until they are added to it', async ({ browser }) => {
  const word = `severance${RUN}`;
  const doc = await nora.createDocument(team, projectId, `Salaries ${RUN}`, `The ${word} plan.`);
  const path = `/workspaces/${team}/documents/${doc.id}`;
  const found = async (person: Api) => (await person.search(team, word)).some((hit) => hit.documentId === doc.id);
  await expect.poll(() => found(omar)).toBe(true);
  const member = await signIn(browser, 'omar');
  await openEditor(member.page, team, doc.id);
  await expect(member.page.locator('.ProseMirror')).toContainText(word);

  const owner = await signIn(browser, 'nora');
  await openEditor(owner.page, team, doc.id);
  await owner.page.getByTestId('share-button').click();
  const dialog = owner.page.getByRole('dialog');
  const audience = dialog.getByTestId('share-audience').getByRole('combobox');
  await expect(audience).toHaveValue('workspace');
  await audience.selectOption('restricted');
  await expect(dialog).toContainText('Only the people and groups added here');
  await expect(owner.page.getByTestId('restricted')).toBeVisible();

  // The member's editor closes, and nothing names the document to them any more.
  await expect(member.page.getByTestId('access-removed')).toBeVisible({ timeout: 10_000 });
  expect((await omar.call('GET', path)).status).toBe(404);
  expect(await listed(omar, doc.id)).toBe(false);
  expect(await found(omar)).toBe(false);
  // An Admin opens it without being added.
  expect(await petra.get<DocumentDetail>(path)).toMatchObject({ access: 'Edit', restricted: true });
  expect(await listed(petra, doc.id)).toBe(true);

  // Added with Can edit, which only a restricted document offers.
  await dialog.getByLabel('Access for the person you add').selectOption('Edit');
  await dialog.getByRole('combobox', { name: 'Name or email' }).fill('Omar');
  await dialog.getByTestId('people-candidate').filter({ hasText: 'Omar' }).click();
  await expect(dialog.getByLabel('Access for Omar E2e')).toHaveValue('Edit');
  await openEditor(member.page, team, doc.id);
  await expect(member.page.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Editing');
  await expect(member.page.getByTestId('restricted')).toBeVisible();
  expect(await listed(omar, doc.id)).toBe(true);

  // Open to everyone again.
  await audience.selectOption('workspace');
  await expect(owner.page.getByTestId('restricted')).toHaveCount(0);
  expect(await nora.get<DocumentDetail>(path)).toMatchObject({ restricted: false });
  await owner.context.close();
  await member.context.close();
});

test('a guest who can suggest writes suggestions, withdraws one and has one accepted', async ({ browser }) => {
  const doc = await nora.createDocument(team, projectId, `Contract ${RUN}`, 'Payment is due in 30 days.');
  await nora.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await quin.userId(), access: 'Suggest' });
  const guest = await signIn(browser, 'quin', { path: `/shared/d/${doc.id}` });
  await settle(guest.page);
  // It opens in Suggesting, and Editing isn't offered.
  const mode = guest.page.getByTestId('mode-switch');
  await expect(mode).toHaveAttribute('aria-label', 'Mode: Suggesting');
  await mode.click();
  await expect(guest.page.getByTestId('mode-viewing')).toBeVisible();
  await expect(guest.page.getByTestId('mode-editing')).toHaveCount(0);
  await guest.page.keyboard.press('Escape');

  const pending = () => suggestions(nora, team, doc.id, 'Pending');
  await guest.page.locator('.ProseMirror p').first().click();
  await guest.page.keyboard.press('End');
  await guest.page.keyboard.type(' By card only.');
  await expect(inserted(guest.page)).toHaveText(' By card only.');
  await expect.poll(async () => (await pending()).filter((s) => s.blocks.length > 0).length, { timeout: 30_000 }).toBe(1);
  if ((await guest.page.locator('app-editor-side-panel').count()) === 0) await guest.page.getByTestId('toggle-panel').click();
  await guest.page.getByTestId('panel-tab-changes').click();
  const mine = guest.page.getByTestId(`change-${(await pending())[0]!.id}`);
  await expect(mine).toContainText('By card only', { timeout: 30_000 });
  await expect(mine.getByTestId('accept')).toHaveCount(0);
  await mine.getByTestId('withdraw').click();
  await expect(inserted(guest.page)).toHaveCount(0);

  // The next one, accepted by the owner, is ordinary text for both.
  await guest.page.locator('.ProseMirror p').first().click();
  await guest.page.keyboard.press('End');
  await guest.page.keyboard.type(' Late fees apply.');
  await expect(inserted(guest.page)).toHaveText(' Late fees apply.');
  await expect.poll(async () => (await pending()).filter((s) => s.blocks.length > 0).length, { timeout: 30_000 }).toBe(1);
  await nora.post(`/workspaces/${team}/suggestions/${(await pending())[0]!.id}/accept`, {});
  await expect(inserted(guest.page)).toHaveCount(0);
  expect(await editorText(guest.page)).toBe('Payment is due in 30 days. Late fees apply.');
  await expect.poll(() => nora.markdown(team, doc.id)).toContain('Payment is due in 30 days. Late fees apply.');
  await guest.context.close();
});

test('a guest who can suggest changes structure and format as suggestions', async ({ browser }) => {
  const doc = await nora.createDocument(team, projectId, `Annex ${RUN}`, 'Payment is due in 30 days.');
  await nora.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await quin.userId(), access: 'Suggest' });
  const guest = await signIn(browser, 'quin', { path: `/shared/d/${doc.id}` });
  await settle(guest.page);
  await expect(guest.page.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  const owner = await signIn(browser, 'nora');
  await openEditor(owner.page, team, doc.id);
  const both = [guest.page, owner.page];
  const accepted = await nora.markdown(team, doc.id);

  await guest.page.locator('.ProseMirror p').click();
  await guest.page.keyboard.press('End');
  await guest.page.keyboard.type(' By card.');
  await guest.page.keyboard.press('Shift+Enter');
  await guest.page.keyboard.type('Or cash.');
  for (const page of both) await expect(inserted(page).last()).toHaveText('Or cash.');
  await guest.page.keyboard.press('Enter');
  await guest.page.keyboard.type('Late fees apply.');
  const added = (page: Page) => page.locator('.ProseMirror > p[data-suggestion-op="insert"]').last();
  for (const page of both) await expect(added(page)).toContainText('Late fees apply.');
  await guest.page.keyboard.press('Shift+Home');
  await expect(guest.page.getByRole('button', { name: 'Bold' })).toHaveCount(2);
  await guest.page.getByRole('button', { name: 'Bold' }).first().click();
  for (const page of both) await expect(added(page).locator('strong')).toContainText('Late fees apply.');

  await expect.poll(() => suggestions(nora, team, doc.id, 'Pending')).toHaveLength(1);
  expect(await nora.markdown(team, doc.id)).toBe(accepted);
  await expect(guest.page.getByText("your last change wasn't a suggestion")).toHaveCount(0);
  await owner.context.close();
  await guest.context.close();
});

test('a direct change by someone who can only suggest is refused, and their editor says so', async ({ browser }) => {
  const doc = await nora.createDocument(team, projectId, `Clause ${RUN}`, 'Payment is due in 30 days.');
  await nora.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await quin.userId(), access: 'Suggest' });
  const guest = await signIn(browser, 'quin', { path: `/shared/d/${doc.id}` });
  await settle(guest.page);
  await expect(guest.page.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  await guest.page.evaluate(() => {
    const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
    const text = collab.options.document.getXmlFragment('default').get(0).get(0);
    text.delete(18, 2);
    text.insert(18, '90');
  });
  await expect(guest.page.getByText("your last change wasn't a suggestion")).toBeVisible({ timeout: 10_000 });
  const owner = await signIn(browser, 'nora');
  await openEditor(owner.page, team, doc.id);
  expect(await editorText(owner.page)).toBe('Payment is due in 30 days.');
  // Reloading starts again from what the document says.
  await guest.page.goto(`${APP}/shared/d/${doc.id}`);
  await settle(guest.page);
  expect(await editorText(guest.page)).toBe('Payment is due in 30 days.');
  await owner.context.close();
  await guest.context.close();
});
