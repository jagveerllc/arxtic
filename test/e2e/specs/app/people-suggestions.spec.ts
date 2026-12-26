// A person's pending suggestion holds a live section's run (CONTRACTS C20.5 rule 3, C25.2): people's
// words win. A run whose edits all meet a block holding someone else's pending suggestion ends Skipped ("Waiting for 1
// suggestion in this section to be reviewed.") in the run history and the job stream, keeps its change without a due
// time, and fails nothing; once the suggestion is resolved, the section is due again, and the next run calls the
// model.
//
// The person's suggestion is made as the editor's suggesting mode makes one: its ID registered through
// POST person-suggestion, then pending-insertion marks with that ID written into the document from the person's own
// browser, which the collab service's mark policy (C20.3) keeps for that user.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import {
  blockIds,
  expectStubEdit,
  jobEvents,
  lastStubSeq,
  pendingSuggestion,
  section,
  sectionState,
  stubCalls,
  suggestions,
  type LiveSection,
  type SectionRun,
} from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const WAITING = 'Waiting for 1 suggestion in this section to be reviewed.';

const owen = new Api('owen');
let team = '';
let projectId = '';
let sourceId = '';

test.beforeAll(async () => {
  await owen.provision();
  team = (await owen.createTeam(`Waiting ${RUN}`)).slug;
  projectId = (await owen.project(team, 'Waiting E2E')).id;
  sourceId = (
    await owen.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.',
    })
  ).id;
});

/** Writes `text` at the end of a block as a pending insertion of `suggestionId`, from the page's own Y.Doc. */
const suggestInsert = (page: Page, block: string, suggestionId: string, text: string) =>
  page.evaluate(
    ([block, suggestionId, text]) => {
      type YNode = { getAttribute?: (name: string) => unknown; toArray?: () => YNode[]; get?: (i: number) => YText };
      type YText = { length: number; insert: (index: number, text: string, attributes: object) => void };
      const collab = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaboration');
      const ydoc = collab.options.document;
      const find = (node: YNode): YNode | null => {
        for (const child of node.toArray?.() ?? []) {
          if (child.getAttribute?.('id') === block) return child;
          const found = find(child);
          if (found) return found;
        }
        return null;
      };
      const text_ = find(ydoc.getXmlFragment('default'))!.get!(0);
      text_.insert(text_.length, text, { suggestionInsert: { suggestionId } });
    },
    [block, suggestionId, text] as const
  );

test("a run that meets a person's suggestion waits, Skipped, and runs again once it's resolved", async ({ browser }) => {
  const doc = await owen.createDocument(team, projectId, `Waiting ${RUN}`, '## Pricing\n\nStarter costs $12 a month.');
  const ids = await blockIds(owen, team, doc);
  const paragraph = ids[1]!;
  // A weekly rhythm, so only Update now runs it here.
  const created = await owen.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Pricing',
    instruction: 'The Starter plan and its monthly price.',
    inputs: [{ kind: 'Source', sourceId }],
    placement: { wrapBlocks: ids },
    rhythm: { kind: 'Weekly', time: '09:00', weekday: 'Monday', timezone: 'UTC' },
  });
  // Its first fill replaces the paragraph (keeping its ID); accepted, the section is up to date.
  const first = await pendingSuggestion(owen, team, doc.id, created.id);
  expect(first.edits[0]).toMatchObject({ op: 'replace', block: paragraph });
  await owen.post(`/workspaces/${team}/suggestions/${first.id}/accept`, {});
  await sectionState(owen, team, created.id, 'UpToDate');

  // Owen suggests words at the end of that paragraph.
  const { suggestionId } = await owen.post<{ suggestionId: string }>(`/workspaces/${team}/documents/${doc.id}/person-suggestion`);
  const { page } = await signIn(browser, 'owen');
  await openEditor(page, team, doc.id);
  await suggestInsert(page, paragraph, suggestionId, ' Billed yearly.');
  await expect(page.locator(`.ProseMirror ins[data-suggestion-id="${suggestionId}"]`)).toHaveText(' Billed yearly.');
  // The collab service kept the marks (the ID is Owen's), and the API lists the suggestion on that block.
  await expect
    .poll(async () => (await suggestions(owen, team, doc.id, 'Pending')).find((s) => s.id === suggestionId)?.blocks, { timeout: 30_000 })
    .toEqual([paragraph]);
  await page.waitForTimeout(1_500);
  await expect(page.locator(`.ProseMirror ins[data-suggestion-id="${suggestionId}"]`)).toHaveText(' Billed yearly.');

  // The source changes, and Update now: the model is asked, but its edit meets Owen's words, so the run waits.
  await owen.put(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}`, {
    name: 'Acme pricing',
    connectionConfig: 'Acme Starter now costs $18 per month.',
  });
  const since = await lastStubSeq();
  const { jobId } = await owen.post<{ jobId: string }>(`/workspaces/${team}/sections/${created.id}/run`);
  const events = await jobEvents(owen, jobId);
  expect(events.at(-1)).toMatchObject({ event: 'skipped', data: { message: WAITING } });
  const [run] = await owen.get<SectionRun[]>(`/workspaces/${team}/sections/${created.id}/runs`);
  expect(run).toMatchObject({ trigger: 'Manual', status: 'Skipped', error: WAITING });
  expect(await stubCalls({ section: created.id, since })).toHaveLength(1);
  // It keeps its change, with no due time (it isn't retried at the rhythm), and isn't failing.
  expect(psql(`select inputs_changed_at is not null, due_at is null from live_sections where id = '${created.id}'`)).toBe('t|t');
  expect((await section(owen, team, created.id)).state).not.toBe('Failing');
  expect((await suggestions(owen, team, doc.id, 'Pending')).map((s) => s.id)).toEqual([suggestionId]);
  await expect(page.locator(`.ProseMirror ins[data-suggestion-id="${suggestionId}"]`)).toHaveText(' Billed yearly.');

  // Accepted, the section is due again (at its weekly slot), and the next run calls the model with the held change.
  await owen.post(`/workspaces/${team}/suggestions/${suggestionId}/accept`, {});
  await expect.poll(() => psql(`select due_at is not null from live_sections where id = '${created.id}'`), { timeout: 30_000 }).toBe('t');
  const again = await lastStubSeq();
  await owen.post(`/workspaces/${team}/sections/${created.id}/run`);
  const next = await pendingSuggestion(owen, team, doc.id, created.id);
  expectStubEdit(next.edits[0]!, 'Acme Starter now costs $18 per month.');
  expect(await stubCalls({ section: created.id, since: again })).toHaveLength(1);
  const [latest] = await owen.get<SectionRun[]>(`/workspaces/${team}/sections/${created.id}/runs`);
  expect(latest).toMatchObject({ trigger: 'Manual', status: 'Succeeded' });
});
