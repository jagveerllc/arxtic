// Live values in the web app (CONTRACTS C42.8). It needs AI on and the stub model, whose section text ("Updated by the
// stub model, run aa.") is one short text, so a value.
//
// "/value" makes a new live value from a source: a live section of the project's "Live values" document, whose first
// text waits there. Accepting it once fills the value in the document it was made in, open in a browser meanwhile. The
// picker then offers it to another document. When the source changes, the review page says that two other documents
// change with it, and accepting changes both. A Viewer sees the value as text. A person who edits turns one into text,
// which then stays as it is.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { command, openEditor } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { pendingSuggestion, sections, stubMarkdown, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const vera = new Api('vera'); // Owner
const vito = new Api('vito'); // Viewer

// The sweep reads a document once it is ten seconds old, every minute.
const SWEEP = 120_000;

let team = '';
let projectId = '';
let sourceId = '';
let plan: DocumentDetail;
let memo: DocumentDetail;
let home: { id: string };
let price: LiveSection;

test.beforeAll(async ({}, info) => {
  info.setTimeout(180_000);
  await Promise.all([vera, vito].map((person) => person.provision()));
  team = (await vera.createTeam(`Values ${RUN}`)).slug;
  await vera.setMember(team, vito, 'viewer');
  projectId = (await vera.project(team, 'Values E2E')).id;
  sourceId = (
    await vera.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Price list',
      connectionConfig: 'Acme Starter costs $45 per month.',
    })
  ).id;
  plan = await vera.createDocument(team, projectId, `Plan ${RUN}`, 'Starter costs');
  memo = await vera.createDocument(team, projectId, `Memo ${RUN}`, 'The price is');
});

test('"/value" makes a live value, and accepting its first text once fills it in', async ({ browser }) => {
  test.setTimeout(300_000);
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, plan.id);
  await command(page, 'focus', 'end');
  await page.keyboard.type(' /value');
  await expect(page.getByTestId('slash-menu')).toContainText('Live value');
  await page.keyboard.press('Enter');
  await page.getByTestId('new-value-open').click();
  await page.getByTestId(`section-input-source:${sourceId}`).check();
  await page.getByTestId('section-instruction').fill('The monthly price of Starter.');
  await page.getByTestId('section-title').fill('Starter price');
  await page.getByTestId('new-value-create').click();
  await expect(page.getByTestId('new-value')).toHaveCount(0);
  const value = page.locator('.ProseMirror [data-kind="value"]');
  await expect(value).toHaveText('…');

  const documents = await vera.get<{ id: string; title: string }[]>(`/workspaces/${team}/documents?projectId=${projectId}`);
  home = documents.find((d) => d.title === 'Live values')!;
  price = (await sections(vera, team, home.id)).find((s) => s.title === 'Starter price')!;
  const first = await pendingSuggestion(vera, team, home.id, price.id);
  await vera.post(`/workspaces/${team}/suggestions/${first.id}/accept`, {});
  await expect(value).toHaveText(stubMarkdown(1), { timeout: SWEEP });

  // Where it comes from.
  await value.click();
  const card = page.getByTestId('live-value');
  await expect(card).toContainText('it changes here within a minute or two');
  await expect(card.getByTestId('live-value-keep')).toHaveCount(0);
  await card.getByTestId('live-value-source').click();
  await page.waitForURL(`${APP}/w/${team}/d/${home.id}`);
});

test('another document uses it, and one approval changes both', async ({ browser }) => {
  test.setTimeout(300_000);
  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, memo.id);
  await command(page, 'focus', 'end');
  await page.keyboard.type(' /value');
  await expect(page.getByTestId('slash-menu')).toContainText('Live value');
  await page.keyboard.press('Enter');
  const option = page.getByTestId('embed-option');
  await expect(option).toContainText('Starter price in Live values');
  await expect(option).toContainText('Shown in 1 document');
  await option.click();
  const value = page.locator('.ProseMirror [data-kind="value"]');
  await expect(value).toHaveText(stubMarkdown(1));
  // Both documents show it once the memo is stored.
  await expect
    .poll(async () => (await vera.get<{ documents: unknown[] }>(`/workspaces/${team}/sections/${price.id}/embedded-in`)).documents.length, { timeout: 30_000 })
    .toBe(2);

  await vera.put(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}`, { name: 'Price list', connectionConfig: 'Acme Starter costs $49 per month.' });
  await vera.post(`/workspaces/${team}/sections/${price.id}/run`, {});
  const change = await pendingSuggestion(vera, team, home.id, price.id);
  const review = await signIn(browser, 'vera', { path: `/w/${team}/review` });
  const card = review.page.getByTestId(`change-${change.id}`);
  await expect(card.getByTestId('change-also')).toHaveText('2 other documents show this too, and change with it.');
  await card.getByTestId('accept').click();

  await expect(value).toHaveText(stubMarkdown(2), { timeout: SWEEP });
  const text = async () => (await vera.call('GET', `/workspaces/${team}/documents/${plan.id}/export?format=md`)).text;
  await expect.poll(text, { timeout: SWEEP }).toContain(`Starter costs ${stubMarkdown(2)}`);
  // A file that leaves Arxtic has the value as text.
  expect(await text()).not.toContain('arxtic-value');
});

test('a Viewer reads it as text, and an editor can turn it into text by keyboard', async ({ browser }) => {
  const viewer = await signIn(browser, 'vito');
  await openEditor(viewer.page, team, memo.id);
  await viewer.page.locator('.ProseMirror [data-kind="value"]').click();
  await expect(viewer.page.getByTestId('live-value')).toContainText('From Live values');
  await expect(viewer.page.getByTestId('live-value-text')).toHaveCount(0);

  const { page } = await signIn(browser, 'vera');
  await openEditor(page, team, memo.id);
  await command(page, 'focus', 'end');
  await page.keyboard.press('ArrowLeft');
  await page.keyboard.press('Enter');
  await page.getByTestId('live-value-text').click();
  await expect(page.locator('.ProseMirror [data-kind="value"]')).toHaveCount(0);
  await expect(page.locator('.ProseMirror')).toContainText(`The price is ${stubMarkdown(2)}`);
});
