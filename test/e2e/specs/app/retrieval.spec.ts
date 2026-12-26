// Retrieval (CONTRACTS C43) with the stub model's embeddings (C43.7), as one person:
// - a ~300 KB Manual source whose pricing paragraph sits in the middle. The section's first fill finds the source not
//   embedded yet: it runs on excerpts (a source_excerpts call) and queues the embedding, which the worker sends to the
//   stub in batches of at most 64 (schema "embeddings" in /_calls);
// - the instruction changes (unchanged inputs would finish with no model call) and Update now runs on retrieved
//   passages: the block_patch prompt holds the pricing paragraph, with [...] lines between passages and the "excerpts"
//   note, and no new source_excerpts call; one query embedding (the section's title, instruction and text);
// - a short source never reaches retrieval: no query embedding for it;
// - the search page shows a document that says most of what was searched, once the worker has embedded it (30 seconds
//   after it was written). The worker embeds the other documents here too, so calls are told apart by their text.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { signIn } from '../../lib/session.ts';
import { blockIds, pendingSuggestion, stubCalls, lastStubSeq, type LiveSection } from '../../lib/live.ts';
import { RUN } from '../../lib/env.ts';

test.describe.configure({ mode: 'serial' });

const ANSWER = 'Acme pricing: the Starter plan is fifteen dollars per month for up to three seats.';
const remy = new Api('remy');
let team = '';
let projectId = '';

/** About 300 KB of handbook notes, the pricing paragraph in the middle. New text in every run: the worker keeps excerpts. */
function handbook(): string {
  const notes = [`The handbook of ${RUN}.`];
  for (let i = 1; notes.join('\n\n').length < 300_000; i++) {
    notes.push(`Note ${i}: our office in town ${i} hosts gardening and chess workshops on weekends, and the team meets on Fridays.`);
    if (i === 1500) notes.push(ANSWER);
  }
  return notes.join('\n\n');
}

test.beforeAll(async () => {
  await remy.provision();
  team = (await remy.createTeam(`Retrieval ${RUN}`)).slug;
  projectId = (await remy.project(team, 'Retrieval E2E')).id;
});

async function source(name: string, text: string): Promise<string> {
  return (await remy.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, { connectorType: 'Manual', name, connectionConfig: text })).id;
}

async function pricingSection(sourceId: string): Promise<{ documentId: string; section: LiveSection }> {
  const doc = await remy.createDocument(team, projectId, `Pricing ${RUN}`, '## Pricing\n\n_Arxtic fills this in._');
  const ids = await blockIds(remy, team, doc);
  const section = await remy.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Pricing',
    instruction: 'What the Starter plan costs per month, and its seats.',
    inputs: [{ kind: 'Source', sourceId }],
    placement: { wrapBlocks: ids },
  });
  return { documentId: doc.id, section };
}

/** Waits until the worker has sent every batch: embeddings calls stop arriving for a few seconds. */
async function embedded(since: number): Promise<number> {
  let last = -1;
  await expect
    .poll(
      async () => {
        const inputs = (await stubCalls({ schema: 'embeddings', since })).reduce((sum, c) => sum + (c.n ?? 0), 0);
        const settled = inputs > 0 && inputs === last;
        last = inputs;
        return settled;
      },
      { timeout: 60_000, intervals: [3_000] },
    )
    .toBe(true);
  return last;
}

async function queriesAbout(words: string, since: number) {
  return (await stubCalls({ schema: 'embeddings', since })).filter((c) => c.n === 1 && c.prompt.includes(words));
}

test('a long source runs on excerpts first, then on retrieved passages once embedded', async () => {
  const before = await lastStubSeq();
  const sourceId = await source('Acme handbook', handbook());
  const { documentId, section } = await pricingSection(sourceId);

  // The first fill: not embedded yet, so excerpts, and the embedding is queued.
  await pendingSuggestion(remy, team, documentId, section.id);
  expect(await stubCalls({ schema: 'source_excerpts', since: before })).toHaveLength(1);
  const chunks = await embedded(before);
  expect(chunks).toBeGreaterThan(64); // more than one batch
  const batches = await stubCalls({ schema: 'embeddings', since: before });
  expect(batches.every((c) => (c.n ?? 0) <= 64)).toBe(true);

  // A new instruction (the same inputs would end with no model call), then Update now: the passages closest to the
  // section, verbatim.
  const run = await lastStubSeq();
  await remy.put(`/workspaces/${team}/sections/${section.id}`, { instruction: 'What the Starter plan costs per month, and how many seats it includes.' });
  await remy.post(`/workspaces/${team}/sections/${section.id}/run`, {});
  await expect.poll(async () => (await stubCalls({ section: section.id, since: run })).length, { timeout: 60_000 }).toBe(1);
  const [patch] = await stubCalls({ section: section.id, since: run });
  expect(patch!.prompt).toContain(ANSWER);
  expect(patch!.prompt).toContain('\n[...]\n');
  expect(patch!.prompt).toContain('long, so the text below is excerpts');
  expect(patch!.prompt.length).toBeLessThan(60_000);
  expect(await stubCalls({ schema: 'source_excerpts', since: run })).toHaveLength(0);
  // One query embedding for the run (the section's title, instruction and text).
  expect(await queriesAbout('how many seats it includes', run)).toHaveLength(1);
});

test('a short source fits its budget: no query embedding', async () => {
  const before = await lastStubSeq();
  const { documentId, section } = await pricingSection(await source('Acme prices', `${ANSWER}\n\nThe Pro plan costs more.`));

  await pendingSuggestion(remy, team, documentId, section.id);

  expect(await queriesAbout('What the Starter plan costs', before)).toHaveLength(0);
  expect(await stubCalls({ schema: 'source_excerpts', since: before })).toHaveLength(0);
});

test('search shows a document that says it in other words', async ({ browser }) => {
  const title = `Contract ${RUN}`;
  await remy.createDocument(team, projectId, title, 'Customers may cancel within thirty days.');
  const { page } = await signIn(browser, 'remy', { path: `/w/${team}/search?q=${encodeURIComponent('may customers cancel within thirty days please')}` });
  const related = page.getByTestId('search-related');

  await expect(async () => {
    await page.reload();
    await expect(related.getByRole('link')).toHaveText([title], { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [5_000] });

  await expect(related.getByTestId('search-snippet')).toHaveText('Customers may cancel within thirty days.');
  await expect(page.getByTestId('search-results')).toHaveCount(0);
  await related.getByRole('link').click();
  await expect(page.locator('.ProseMirror')).toContainText('Customers may cancel');
});
