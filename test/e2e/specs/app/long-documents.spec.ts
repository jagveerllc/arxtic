// Long documents, a smoke test at the sizes the budgets are measured on: about 21,000 words
// (50 pages) and 86,000 (190 pages), generated as doc-core's long-document fixture is (packages/doc-core/test/
// long-document.ts: pages of a heading, eight paragraphs, a list and a table). Each one is created through the API,
// opens in the editor and saves an edit, a Viewer reads it through the reader document, and search finds its last
// page. The times are recorded as annotations in the report; the bounds are generous, for a loaded machine.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { command } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const VOCABULARY = (
  'pricing plan seats month annual discount team starter scale enterprise support response hours feature release ' +
  'roadmap quarter growth market share competitor brief summary customer review security audit report status update ' +
  'migration database storage region latency budget forecast revenue churn retention onboarding trial upgrade invoice'
).split(' ');

/** A deterministic sentence of `n` words. */
function sentence(seed: number, n: number): string {
  let s = seed >>> 0;
  const words: string[] = [];
  for (let k = 0; k < n; k++) {
    s = (s * 1664525 + 1013904223) >>> 0;
    words.push(VOCABULARY[s % VOCABULARY.length]!);
  }
  const text = words.join(' ');
  return `${text[0]!.toUpperCase()}${text.slice(1)}.`;
}

/** Markdown of `pages` pages, the last one marked with `last` so search can find it. */
function longMarkdown(pages: number, last: string): string {
  let md = '';
  for (let p = 0; p < pages; p++) {
    md += `## Page ${p + 1}\n\n`;
    for (let i = 0; i < 8; i++) md += `${sentence(p * 100 + i, 48 + (i % 5))} **Note ${p}.${i}** here.\n\n`;
    md += `- ${sentence(p, 3)}\n- ${sentence(p + 1, 3)}\n\n`;
    md += `| Plan | Price | Seats |\n| --- | --- | --- |\n| Starter | $${p + 10} | 3 |\n\n`;
  }
  return `${md}The end of the ${last} document.\n`;
}

const kai = new Api('kai');
const lee = new Api('lee');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await Promise.all([kai, lee].map((person) => person.provision()));
  team = (await kai.createTeam(`Long ${RUN}`)).slug;
  await kai.setMember(team, lee, 'viewer');
  projectId = (await kai.project(team, 'Long E2E')).id;
});

for (const [pages, size, bound] of [
  [50, '21k', 30_000],
  [190, '86k', 90_000],
] as const) {
  test(`a ${size}-word document opens, saves an edit, reads for a Viewer, and is searchable`, async ({ browser }) => {
    test.setTimeout(360_000);
    const last = `wombat${size}${RUN}`;
    const markdown = longMarkdown(pages, last);
    expect(markdown.split(/\s+/).filter(Boolean).length).toBeGreaterThan(pages === 50 ? 21_000 : 80_000);
    const doc = await kai.createDocument(team, projectId, `Long ${size} ${RUN}`, markdown);
    const timings: string[] = [];

    const { page } = await signIn(browser, 'kai');
    let started = Date.now();
    await page.goto(`${APP}/w/${team}/d/${doc.id}`);
    await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: bound * 2 });
    await expect(page.locator('.ProseMirror')).toContainText(`The end of the ${last} document.`);
    const opened = Date.now() - started;
    timings.push(`opened in ${opened} ms`);

    // An edit at the very end is stored (the projection is rebuilt from the whole document).
    started = Date.now();
    await command(page, 'focus', 'end');
    await page.keyboard.type(' Smoke edit.');
    await expect.poll(() => storedMarkdown(doc.id), { timeout: 60_000, intervals: [1_000] }).toContain('document. Smoke edit.');
    timings.push(`an edit stored in ${Date.now() - started} ms`);
    await expect(page.getByTestId('save-status')).toHaveText('Saved');

    // A Viewer reads the reader document, built from the whole document.
    const { page: viewer } = await signIn(browser, 'lee');
    started = Date.now();
    await viewer.goto(`${APP}/w/${team}/d/${doc.id}`);
    await expect(viewer.getByTestId('save-status')).toHaveText('View only', { timeout: bound * 2 });
    await expect(viewer.locator('.ProseMirror')).toContainText('document. Smoke edit.', { timeout: bound });
    const read = Date.now() - started;
    timings.push(`the reader view in ${read} ms`);

    // Typing after the Viewer joined reaches them within the reader's wait (2 s) and some slack.
    started = Date.now();
    await page.keyboard.type(' Live.');
    await expect(viewer.locator('.ProseMirror')).toContainText('Smoke edit. Live.', { timeout: 15_000 });
    timings.push(`an edit reached the reader in ${Date.now() - started} ms`);

    const hits = await kai.search(team, last);
    expect(hits.map((h) => h.documentId)).toEqual([doc.id]);

    test.info().annotations.push({ type: `${size} words`, description: timings.join('; ') });
    expect(opened, 'opening').toBeLessThan(bound);
    expect(read, 'the reader view').toBeLessThan(bound);
  });
}
