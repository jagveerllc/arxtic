// The assistant (CONTRACTS C28) with the stub model's assistant_step rule, through the API and the web app, as real
// people in one team:
// - ask through the API: 202 with a run, the stub reads the document then answers citing its first block, the run
//   holds the verified citation, the stream ends with done, and the stub saw exactly two assistant_step calls;
// - ask in the Assistant tab: the steps, the answer and its source, still there after another tab and after the
//   panel is closed and opened again;
// - refine a selection in the tab: a suggestion card, Accept, and the document shows the stub's text;
// - a draft from the home page: a new document whose content waits as one Assistant suggestion;
// - a Viewer gets no Assistant (403 on the route, the read-only message in the tab).
// It needs AI on and the stub model (compose.e2e.yaml), as the live sections specs do.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { blockIds, stubCalls, lastStubSeq } from '../../lib/live.ts';
import { openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Citation = { key: string; quote: string; verified: boolean; blockId: string | null };
type AssistantRun = {
  id: string;
  status: 'Running' | 'Succeeded' | 'Failed' | 'Cancelled';
  answer: string | null;
  citations: Citation[];
  suggestionId: string | null;
  createdDocumentId: string | null;
  stepLog: { tool: string; label: string }[];
};

const ada = new Api('ada');
const ben = new Api('ben');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await Promise.all([ada, ben].map((person) => person.provision()));
  team = (await ada.createTeam(`Assistant ${RUN}`)).slug;
  await ada.setMember(team, ben, 'viewer');
  projectId = (await ada.project(team, 'Assistant E2E')).id;
});

async function finished(slug: string, runId: string): Promise<AssistantRun> {
  const read = () => ada.get<AssistantRun>(`/workspaces/${slug}/assistant/runs/${runId}`);
  await expect.poll(async () => (await read()).status, { timeout: 30_000 }).not.toBe('Running');
  return read();
}

async function openAssistant(page: Page): Promise<void> {
  if (!(await page.getByTestId('panel-tab-assistant').isVisible())) await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-assistant').click();
  await expect(page.getByTestId('assistant-panel')).toBeVisible();
}

test('ask through the API: the stub reads the document, then answers with a verified citation', async () => {
  const doc = await ada.createDocument(team, projectId, 'Asked', 'Starter costs twelve dollars a month.\n\nPro costs more.');
  const since = await lastStubSeq();

  const { runId } = await ada.post<{ runId: string }>(`/workspaces/${team}/documents/${doc.id}/assistant`, {
    mode: 'ask',
    prompt: 'What does Starter cost?',
  });
  const run = await finished(team, runId);

  expect(run.status).toBe('Succeeded');
  expect(run.answer).toBe('Answered by the stub model.');
  expect(run.stepLog.map((s) => s.tool)).toEqual(['read_document']);
  const [first] = await blockIds(ada, team, doc);
  expect(run.citations).toEqual([expect.objectContaining({ key: first, blockId: first, verified: true, quote: 'Starter costs twelve dollars a month.' })]);
  expect(await stubCalls({ schema: 'assistant_step', since })).toHaveLength(2);

  const stream = await ada.call('GET', `/workspaces/${team}/assistant/runs/${runId}/stream`);
  const events = stream.text.split('\n').filter((l) => l.startsWith('event: ')).map((l) => l.slice(7));
  expect(events).toEqual(['step', 'answer', 'done', 'end']);
});

test('ask in the Assistant tab: steps, the answer and its source', async ({ browser }) => {
  const doc = await ada.createDocument(team, projectId, 'Asked in the app', 'Starter costs twelve dollars a month.\n\nPro costs more.');
  const { page } = await signIn(browser, 'ada');
  await openEditor(page, team, doc.id);
  await openAssistant(page);

  await page.getByTestId('assistant-input').fill('What does Starter cost?');
  await page.getByTestId('assistant-send').click();

  await expect(page.getByTestId('assistant-answer')).toHaveText('Answered by the stub model.', { timeout: 30_000 });
  await expect(page.getByTestId('assistant-steps')).toContainText('Reading the document');
  const sources = page.getByTestId('assistant-sources');
  await expect(sources).toContainText('Starter costs twelve dollars a month');
  await expect(sources).not.toContainText('Quote not found');
  // The source shows its block, each time.
  for (let i = 0; i < 2; i++) {
    await sources.getByRole('link', { name: 'This document' }).click();
    await expect.poll(() => page.evaluate(() => window.getSelection()?.anchorNode?.textContent)).toContain('Starter costs');
    await page.locator('.ProseMirror p', { hasText: 'Pro costs more.' }).click();
  }

  // The conversation stays across another tab, and the panel closed and opened again.
  await page.getByTestId('panel-tab-changes').click();
  await expect(page.getByTestId('assistant-panel')).toHaveCount(0);
  await page.getByTestId('panel-tab-assistant').click();
  await expect(page.getByTestId('assistant-answer')).toHaveText('Answered by the stub model.');
  await page.getByTestId('toggle-panel').click();
  await expect(page.getByTestId('assistant-panel')).toHaveCount(0);
  await page.getByTestId('toggle-panel').click();
  await expect(page.getByTestId('assistant-answer')).toHaveText('Answered by the stub model.');
  await expect(sources).toBeVisible();
  await expect(page.getByTestId('assistant-restart')).toBeVisible();
});

test('refine a selection: a suggestion card, Accept, and the document changes', async ({ browser }) => {
  const doc = await ada.createDocument(team, projectId, 'Refined', 'Keep this line.\n\nRewrite this rather long and wordy line, please.');
  const { page } = await signIn(browser, 'ada');
  await openEditor(page, team, doc.id);
  await openAssistant(page);
  await page.getByTestId('assistant-mode-refine').click();
  await page.locator('.ProseMirror p', { hasText: 'Rewrite this' }).click({ clickCount: 3 });
  await expect(page.getByTestId('assistant-selection')).toHaveText(/1 block selected/);

  await page.getByTestId('assistant-input').fill('Shorter');
  await page.getByTestId('assistant-send').click();
  await expect(page.getByTestId('assistant-suggestion')).toBeVisible({ timeout: 30_000 });
  await page.getByTestId('assistant-accept').click();

  await expect(page.getByTestId('assistant-decided')).toHaveText('Accepted.');
  await expect(page.locator('.ProseMirror')).toContainText('Refined by the stub model.');
  await expect(page.locator('.ProseMirror')).toContainText('Keep this line.');
  await expect(page.locator('.ProseMirror')).not.toContainText('Rewrite this rather long');
});

test('check the document: what the sources contradict, and its corrections as a suggestion to accept', async ({ browser }) => {
  const doc = await ada.createDocument(team, projectId, 'Checked', 'Starter costs twelve dollars a month.\n\nPro costs more.');
  const { page } = await signIn(browser, 'ada');
  await openEditor(page, team, doc.id);
  await openAssistant(page);
  await page.getByTestId('assistant-mode-check').click();

  // The request in the box checks the whole document.
  await page.getByTestId('assistant-send').click();
  await expect(page.getByTestId('assistant-answer')).toHaveText('Checked by the stub model.', { timeout: 30_000 });
  await expect(page.getByTestId('assistant-turn')).toContainText('Check the whole document against its sources.');
  await expect(page.getByTestId('assistant-suggestion')).toBeVisible();
  await page.getByTestId('assistant-accept').click();

  await expect(page.getByTestId('assistant-decided')).toHaveText('Accepted.');
  await expect(page.locator('.ProseMirror')).toContainText('Corrected by the stub model.');
  await expect(page.locator('.ProseMirror')).toContainText('Pro costs more.');
});

test('a draft from the home page: a new document whose content waits as one Assistant suggestion', async ({ browser }) => {
  const { page } = await signIn(browser, 'ada', { path: `/w/${team}` });
  await page.getByTestId('assistant-draft').click();
  await page.getByTestId('draft-prompt').fill('A short note on our plans');
  await page.getByTestId('draft-submit').click();

  await page.waitForURL(/\/d\/[0-9a-f-]{36}\?/, { timeout: 30_000 });
  const documentId = /\/d\/([0-9a-f-]{36})/.exec(page.url())![1]!;
  const suggestions = await ada.get<{ author: { kind: string; name: string }; status: string }[]>(
    `/workspaces/${team}/documents/${documentId}/suggestions?status=Pending`
  );
  expect(suggestions).toEqual([expect.objectContaining({ status: 'Pending', author: expect.objectContaining({ kind: 'Assistant', name: 'Arxtic for Ada E2e' }) })]);
  const created = await ada.get<{ title: string }>(`/workspaces/${team}/documents/${documentId}`);
  expect(created.title).toBe('Stub draft');
  await expect(page.locator('.ProseMirror')).toContainText('Drafted by the stub model.');
});

test('a Viewer has no assistant', async ({ browser }) => {
  const doc = await ada.createDocument(team, projectId, 'Viewed', 'Only to read.');
  const refused = await ben.call('POST', `/workspaces/${team}/documents/${doc.id}/assistant`, { mode: 'ask', prompt: 'Hi' });
  expect(refused.status).toBe(403);

  const { page } = await signIn(browser, 'ben');
  await openEditor(page, team, doc.id);
  if (!(await page.getByTestId('panel-tab-assistant').isVisible())) await page.getByTestId('toggle-panel').click();
  // The tab may be there (the plan has ai), but it only says the assistant works on documents you can edit.
  if (await page.getByTestId('panel-tab-assistant').isVisible()) {
    await page.getByTestId('panel-tab-assistant').click();
    await expect(page.getByTestId('assistant-read-only')).toBeVisible();
  }
});
