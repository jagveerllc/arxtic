// Real-time collaboration through nginx and the collab service: interleaved typing keeps each caret on its own text;
// when the collab service restarts, offline edits on both sides merge (and a fresh token is fetched for every
// connect); trashing an open document turns everyone read-only.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { caret, command, editorText, openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { startService, stopService } from '../../lib/stack.ts';

const kim = new Api('kim');
const lee = new Api('lee');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await kim.provision();
  await lee.provision();
  team = (await kim.createTeam(`Collaborators ${RUN}`)).slug;
  await kim.setMember(team, lee, 'member');
  projectId = (await kim.project(team, 'Collaboration E2E')).id;
});

const beforeUnloadBlocked = (page: import('@playwright/test').Page) =>
  page.evaluate(() => {
    const event = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(event);
    return event.defaultPrevented;
  });

test('two people typing interleaved in one paragraph: each caret stays on its own text', async ({ browser }) => {
  const doc = await kim.createDocument(team, projectId, 'Interleaved', 'one two three four five');
  const { page: a } = await signIn(browser, 'kim');
  const { page: b } = await signIn(browser, 'lee');
  await openEditor(a, team, doc.id);
  await openEditor(b, team, doc.id);
  await command(a, 'setTextSelection', 1 + 'one two three'.length);
  await a.locator('.ProseMirror').focus();
  await command(b, 'setTextSelection', 1);
  await b.locator('.ProseMirror').focus();
  for (let i = 0; i < 8; i++) {
    await a.keyboard.type('a');
    await b.keyboard.type('b');
  }
  const expected = 'bbbbbbbbone two threeaaaaaaaa four five';
  await expect.poll(() => editorText(a)).toBe(expected);
  await expect.poll(() => editorText(b)).toBe(expected);
  expect(await caret(a)).toBe(`${'bbbbbbbbone two threeaaaaaaaa'.length}/${expected.length}`);
  expect(await caret(b)).toBe(`8/${expected.length}`);
});

test('the collab service restarts: offline edits on both sides merge, unload warns, and every connect gets a fresh token', async ({ browser }) => {
  const doc = await kim.createDocument(team, projectId, 'Offline', 'Base line.');
  const { context, page: a } = await signIn(browser, 'kim');
  const { page: b } = await signIn(browser, 'lee');
  const tokens: string[] = [];
  await context.route('**/collab-token', async (route) => {
    const response = await route.fetch();
    if (response.ok()) tokens.push(((await response.json()) as { token: string }).token);
    await route.fulfill({ response });
  });
  await openEditor(a, team, doc.id);
  await openEditor(b, team, doc.id);
  const before = tokens.length;

  stopService('collab');
  try {
    await expect(a.getByTestId('save-status')).toHaveText(/Offline/, { timeout: 30_000 });
    await expect(b.getByTestId('save-status')).toHaveText(/Offline/, { timeout: 30_000 });
    await command(a, 'focus', 'end');
    await a.keyboard.type(' From A offline.');
    await command(b, 'setTextSelection', 1);
    await b.locator('.ProseMirror').focus();
    await b.keyboard.type('B offline: ');
    await expect(a.getByTestId('save-status')).toHaveText('Offline · changes kept on this device');
    expect(await beforeUnloadBlocked(a), 'leaving with unsynced changes asks first').toBe(true);
  } finally {
    await startService('collab');
  }

  const merged = 'B offline: Base line. From A offline.';
  await expect(a.getByTestId('save-status')).toHaveText('Saved', { timeout: 60_000 });
  await expect(b.getByTestId('save-status')).toHaveText('Saved', { timeout: 60_000 });
  await expect.poll(() => editorText(a)).toBe(merged);
  await expect.poll(() => editorText(b)).toBe(merged);
  expect(await beforeUnloadBlocked(a)).toBe(false);
  expect(tokens.length).toBeGreaterThan(before);
  expect(new Set(tokens).size, 'no token is reused').toBe(tokens.length);

  // A third person opening it later gets the merged text from the server.
  await expect.poll(() => kim.markdown(team, doc.id), { timeout: 20_000 }).toContain(merged);
  const { page: c } = await signIn(browser, 'lee');
  await openEditor(c, team, doc.id);
  await expect.poll(() => editorText(c)).toBe(merged);
});

test('a tab closed offline loses nothing: the edits wait on the device until the document opens there again', async ({ browser }) => {
  const doc = await kim.createDocument(team, projectId, 'Closed offline', 'Base line.');
  const { context, page } = await signIn(browser, 'kim');
  await openEditor(page, team, doc.id);
  stopService('collab');
  try {
    await expect(page.getByTestId('save-status')).toHaveText(/Offline/, { timeout: 30_000 });
    await command(page, 'focus', 'end');
    await page.keyboard.type(' Written offline.');
    await expect(page.getByTestId('save-status')).toHaveText('Offline · changes kept on this device');
    await page.close();
  } finally {
    await startService('collab');
  }

  const again = await context.newPage();
  await openEditor(again, team, doc.id);
  await expect(again.getByText('Added the changes you made on this device while offline.')).toBeVisible();
  await expect.poll(() => editorText(again)).toBe('Base line. Written offline.');
  await expect(again.getByTestId('save-status')).toHaveText('Saved');
  await expect.poll(() => kim.markdown(team, doc.id), { timeout: 20_000 }).toContain('Written offline.');
  const left = await again.evaluate(() => Object.keys(localStorage).filter((key) => key.includes('.draft.')));
  expect(left, 'nothing stays on the device').toEqual([]);
});

test('trashing an open document turns everyone read-only; restoring it lets them edit again', async ({ browser }) => {
  const doc = await kim.createDocument(team, projectId, 'Binned', 'Working on it.');
  const { page } = await signIn(browser, 'lee');
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('save-status')).toHaveText('Saved');

  await kim.ok('DELETE', `/workspaces/${team}/documents/${doc.id}`);
  await expect(page.getByTestId('save-status')).toHaveText('View only', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'false');

  await kim.post(`/workspaces/${team}/documents/${doc.id}/restore-from-trash`);
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('save-status')).toHaveText('Saved');
  await expect(page.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'true');
  await command(page, 'focus', 'end');
  await page.keyboard.type(' Back.');
  await expect.poll(() => editorText(page)).toBe('Working on it. Back.');
  await expect.poll(() => kim.markdown(team, doc.id)).toContain('Working on it. Back.');
});
