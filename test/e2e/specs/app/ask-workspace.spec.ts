// Ask your workspace and the command palette (CONTRACTS C49), with the stub model's workspace_answer rule, through the
// API, MCP and the web app, as real people in one team:
// - ask through the API: 202 with a run, the stub answers citing the passage that mentions the question's words, the
//   citation names its document and block and verifies, the question is in the person's recent questions, and a
//   question nothing matches is answered "couldn't find" without a model call;
// - a Viewer can't ask (403), and the MCP tool find_passages gives an agent the same passages without a model;
// - Ctrl+K on home opens the palette; a question there goes first to "Ask your workspace", Enter asks it on the Ask
//   page, the answer and its source show (again after a reload, without asking), and the source opens the document at
//   the cited block (?block=), scrolled into view with the caret in it;
// - the palette finds a document by its title and opens it, runs an action, and "?" lists the keyboard shortcuts;
// - the search page offers to ask what was searched.
// It needs AI on and the stub model (compose.e2e.yaml), as the assistant's spec does.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { lastStubSeq, stubCalls } from '../../lib/live.ts';
import { settle } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Citation = { key: string; quote: string; verified: boolean; label: string | null; documentId: string | null; blockId: string | null };
type AssistantRun = {
  id: string;
  mode: string;
  status: 'Running' | 'Succeeded' | 'Failed' | 'Cancelled';
  answer: string | null;
  citations: Citation[];
  projectId: string | null;
  stepLog: { tool: string; label: string }[];
};
type RecentQuestion = { runId: string; question: string; projectId: string | null; status: string };

const STUB_ANSWER = 'Answered from the workspace by the stub model.';
// A paragraph only the cited document has, far enough down its long text that opening the citation has to scroll. No
// heading above it: the stub cites the first passage block in the prompt, and a heading would come first.
const POLICY = 'Annual plans have a refund window of thirty days from the renewal date.';
const FILLER = Array.from({ length: 40 }, (_, i) => `Filler paragraph ${i + 1} says nothing that matters here.`).join('\n\n');

const ida = new Api('ida');
const max = new Api('max');
let team = '';
let projectId = '';
let policyId = '';

test.beforeAll(async () => {
  await Promise.all([ida, max].map((person) => person.provision()));
  team = (await ida.createTeam(`Ask ${RUN}`)).slug;
  await ida.setMember(team, max, 'viewer');
  projectId = (await ida.project(team, 'Ask E2E')).id;
  policyId = (await ida.createDocument(team, projectId, `Billing handbook ${RUN}`, `${FILLER}\n\n${POLICY}\n\nMonthly plans renew every month.`)).id;
  await ida.createDocument(team, projectId, `Office notes ${RUN}`, 'The office kettle is descaled on Fridays.');
  // The documents are searchable once their projections are written (the collab service, with their state).
  await expect.poll(async () => (await ida.search(team, 'refund')).map((h) => h.documentId), {
    timeout: 30_000,
  }).toContain(policyId);
});

async function finished(runId: string): Promise<AssistantRun> {
  const read = () => ida.get<AssistantRun>(`/workspaces/${team}/assistant/runs/${runId}`);
  await expect.poll(async () => (await read()).status, { timeout: 30_000 }).not.toBe('Running');
  return read();
}

/** Presses Ctrl+K (the tests run on Linux, so it isn't ⌘K) until the palette shows. */
async function openPalette(page: Page): Promise<void> {
  await expect(async () => {
    await page.keyboard.press('Control+K');
    await expect(page.getByTestId('command-palette')).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 15_000 });
  await expect(page.getByTestId('palette-input')).toBeFocused();
}

test('ask through the API: an answer citing the passage that answers it, and nothing found without a model', async () => {
  const since = await lastStubSeq();
  const { runId } = await ida.post<{ runId: string }>(`/workspaces/${team}/ask`, { question: 'What is the refund window for annual plans?' });
  const run = await finished(runId);

  expect(run.status).toBe('Succeeded');
  expect(run.mode).toBe('workspace');
  expect(run.answer).toBe(STUB_ANSWER);
  expect(run.stepLog.map((s) => s.tool)).toEqual(['search', 'read_document']);
  expect(run.citations).toEqual([expect.objectContaining({ verified: true, quote: POLICY, documentId: policyId, label: `Billing handbook ${RUN}` })]);
  expect(run.citations[0]!.blockId).toMatch(/^[0-9a-f-]{36}$/);
  const calls = await stubCalls({ schema: 'workspace_answer', since });
  expect(calls).toHaveLength(1);
  // The passages, not the whole long document: the filler around the policy stays out of the prompt.
  expect(calls[0]!.prompt).toContain(POLICY);
  expect(calls[0]!.prompt).not.toContain('Filler paragraph 5 ');

  const recent = await ida.get<RecentQuestion[]>(`/workspaces/${team}/ask/recent`);
  expect(recent[0]).toEqual(expect.objectContaining({ runId, question: 'What is the refund window for annual plans?', status: 'Succeeded' }));

  const nothing = await finished((await ida.post<{ runId: string }>(`/workspaces/${team}/ask`, { question: 'Who maintains the zeppelin hangar?' })).runId);
  expect(nothing.status).toBe('Succeeded');
  expect(nothing.answer).toMatch(/^I couldn't find anything about that in this workspace's documents/);
  expect(nothing.citations).toEqual([]);
  expect(await stubCalls({ schema: 'workspace_answer', since })).toHaveLength(1);
});

test("a Viewer can't ask; an agent finds the same passages with find_passages", async () => {
  const refused = await max.call('POST', `/workspaces/${team}/ask`, { question: 'What is the refund window?' });
  expect(refused.status).toBe(403);

  const { secret: token } = await ida.post<{ secret: string }>(`/workspaces/${team}/api-keys`, { name: `Ask agent ${RUN}`, scopes: ['read'] });
  const call = await fetch(`${APP}/mcp`, {
    method: 'POST',
    headers: {
      Authorization: `Bearer ${token}`,
      'Content-Type': 'application/json',
      Accept: 'application/json, text/event-stream',
      'MCP-Protocol-Version': '2025-06-18',
    },
    body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'find_passages', arguments: { question: 'refund window for annual plans' } } }),
  });
  expect(call.status).toBe(200);
  const text = await call.text();
  const json = call.headers.get('content-type')?.startsWith('text/event-stream')
    ? text.split('\n').filter((l) => l.startsWith('data:')).map((l) => l.slice(5).trim()).join('')
    : text;
  const result = JSON.parse(json).result as { isError?: boolean; structuredContent: { documents: { documentId: string; passages: { markdown: string }[] }[] } };
  expect(result.isError ?? false).toBe(false);
  const [first] = result.structuredContent.documents;
  expect(first?.documentId).toBe(policyId);
  expect(first?.passages.map((p) => p.markdown)).toContain(POLICY);
});

test('Ctrl+K: a question asked from the palette, answered on the Ask page, and its source opened at the cited block', async ({ browser }) => {
  const { page } = await signIn(browser, 'ida', { path: `/w/${team}` });
  await openPalette(page);
  // Empty: the actions and pages are there; Ask is one of them.
  await expect(page.getByTestId('palette-option').and(page.locator(`[data-key="page:/w/${team}/ask"]`))).toBeVisible();

  await page.getByTestId('palette-input').fill('What is the refund window for annual plans?');
  const options = page.getByTestId('palette-option');
  await expect(options.first()).toHaveAttribute('data-key', 'ask');
  await expect(options.first()).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByTestId('palette-input')).toHaveAttribute('aria-activedescendant', /palette-option-/);
  await page.keyboard.press('Enter');

  await expect(page.getByTestId('command-palette')).toHaveCount(0);
  await page.waitForURL(/\/ask\?run=[0-9a-f-]{36}$/);
  const turn = page.getByRole('article', { name: 'What is the refund window for annual plans?' });
  await expect(turn.getByTestId('assistant-answer')).toHaveText(STUB_ANSWER, { timeout: 30_000 });
  const sources = turn.getByTestId('assistant-sources');
  await expect(sources).toContainText(POLICY);
  await expect(sources).not.toContainText('Quote not found');

  // Reloading the answer's address shows it again without asking anything.
  const since = await lastStubSeq();
  await page.reload();
  await expect(page.getByTestId('assistant-answer')).toHaveText(STUB_ANSWER);
  expect(await stubCalls({ schema: 'workspace_answer', since })).toHaveLength(0);

  await sources.getByRole('link').click();
  await page.waitForURL(new RegExp(`/d/${policyId}`));
  await settle(page);
  const cited = page.locator('.ProseMirror p', { hasText: POLICY });
  await expect(cited).toBeInViewport();
  await expect
    .poll(() => page.evaluate(() => window.getSelection()?.anchorNode?.parentElement?.closest('p')?.textContent ?? ''))
    .toBe(POLICY);
});

test('the palette finds a document by its title, runs an action, and ? lists the shortcuts', async ({ browser }) => {
  const { page } = await signIn(browser, 'ida', { path: `/w/${team}` });
  await openPalette(page);
  await page.getByTestId('palette-input').fill('office notes');
  const office = page.getByTestId('palette-option').filter({ hasText: `Office notes ${RUN}` });
  await expect(office.first()).toHaveAttribute('data-key', /^document:/);
  await office.first().click();
  await page.waitForURL(/\/d\/[0-9a-f-]{36}$/);
  await settle(page);

  // Inside the document's text Ctrl+K stays the editor's link shortcut; elsewhere on the page it opens the palette.
  await page.goto(`${APP}/w/${team}`);
  await openPalette(page);
  await page.getByTestId('palette-input').fill('shortcuts');
  await expect(page.getByTestId('palette-option').first()).toHaveAttribute('data-key', 'shortcuts');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('shortcuts-dialog')).toBeVisible();
  await expect(page.getByTestId('shortcuts-dialog')).toContainText('Search and commands');
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('shortcuts-dialog')).toHaveCount(0);

  // "?" outside a text field opens the same list; Escape closes the palette too.
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
  await page.keyboard.press('?');
  await expect(page.getByTestId('shortcuts-dialog')).toBeVisible();
  await page.getByTestId('shortcuts-dialog').getByRole('button', { name: 'Close' }).click();
  await openPalette(page);
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('command-palette')).toHaveCount(0);
});

test('the search page offers to ask what was searched', async ({ browser }) => {
  const { page } = await signIn(browser, 'ida', { path: `/w/${team}/search?q=${encodeURIComponent('refund window')}` });
  await expect(page.getByTestId('search-ask')).toBeVisible();
  await page.getByTestId('search-ask-link').click();
  await page.waitForURL(/\/ask\?run=[0-9a-f-]{36}$/);
  await expect(page.getByRole('article', { name: 'refund window' })).toBeVisible();
  await expect(page.getByTestId('assistant-answer')).toHaveText(STUB_ANSWER, { timeout: 30_000 });
});
