// Firefox and WebKit: the editor and the public page in the browsers other than Chromium, on the
// same stack (`npm run test:browsers`). The full scenarios run in Chromium; this checks that the parts that
// lean on the browser work: sign-in, the collab connection, typing and saving, a second person's live edit, and the
// public page's anonymous render and refresh.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { command, openEditor } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const bea = new Api('bea');
const cal = new Api('cal');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await Promise.all([bea, cal].map((person) => person.provision()));
  team = (await bea.createTeam(`Browsers ${test.info().project.name} ${RUN}`)).slug;
  await bea.setMember(team, cal, 'member');
  projectId = (await bea.project(team, 'Browsers E2E')).id;
});

test('the editor: typing saves, survives a reload, and reaches another editor live', async ({ browser }) => {
  const doc = await bea.createDocument(team, projectId, `Smoke ${RUN}`, '## Notes\n\nFirst words.');
  const { page } = await signIn(browser, 'bea');
  const { page: other } = await signIn(browser, 'cal');
  await openEditor(page, team, doc.id);
  await openEditor(other, team, doc.id);
  await command(page, 'focus', 'end');
  await page.keyboard.type(' Typed here.');
  await expect(other.locator('.ProseMirror')).toContainText('First words. Typed here.', { timeout: 10_000 });
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 30_000 }).toContain('First words. Typed here.');
  await expect(page.getByTestId('save-status')).toHaveText('Saved');
  await page.reload();
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror')).toContainText('First words. Typed here.');
});

test('the public page renders signed out, and follows an edit', async ({ browser }) => {
  const doc = await bea.createDocument(team, projectId, `Public smoke ${RUN}`, '## Plans\n\nStarter costs $12 a month.');
  const { url } = await bea.put<{ url: string }>(`/workspaces/${team}/documents/${doc.id}/public-page`, { showCitations: false });
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  const reader = await context.newPage();
  const elsewhere: string[] = [];
  reader.on('request', (r) => {
    if (!r.url().startsWith(APP) && !r.url().startsWith('data:')) elsewhere.push(r.url());
  });
  await reader.goto(url);
  await expect(reader.getByTestId('public-title')).toHaveText(`Public smoke ${RUN}`);
  await expect(reader.getByTestId('public-content')).toContainText('Starter costs $12 a month.');

  const { page } = await signIn(browser, 'bea');
  await openEditor(page, team, doc.id);
  await command(page, 'focus', 'end');
  await page.keyboard.type(' Billed yearly.');
  // The page polls every 30 s and follows the stored state (the save debounce, 10 s at most).
  await expect(reader.getByTestId('public-content')).toContainText('Billed yearly.', { timeout: 45_000 });
  expect(elsewhere).toEqual([]);
  await context.close();
  expect((await bea.call('DELETE', `/workspaces/${team}/documents/${doc.id}/public-page`)).status).toBe(204);
});
