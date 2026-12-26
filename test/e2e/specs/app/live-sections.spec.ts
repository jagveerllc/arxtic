// Live sections with the stub model (CONTRACTS C8, C11, C12, C14, C15), through the API:
// - a template document fills its Keep current section: a suggestion citing the source, with a notification;
// - accepting it applies it with BeforeAi and AfterAi versions, and the section is Up to date;
// - the Watch section on it turns stale on that first change, with no model call;
// - Update now after a source change suggests from the new text, and a newer run supersedes a pending one;
// - per-block accept and reject end PartiallyAccepted;
// - Viewers can't run or resolve, and get no notifications;
// - Apply automatically applies the stub's Ok edit directly (or, for a LargeDeletion, suggests it), and Add new items
//   writes the seeded entries.
// The same journey through the web app is in live-ui.spec.ts.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { RUN } from '../../lib/env.ts';
import { psql } from '../../lib/stack.ts';
import {
  blockIds,
  expectStubEdit,
  lastStubSeq,
  pendingSuggestion,
  section,
  sectionState,
  sections,
  seedItems,
  stubCalls,
  stubItem,
  stubMarkdown,
  suggestions,
  type LiveSection,
  type SectionRun,
  type Suggestion,
} from '../../lib/live.ts';

test.describe.configure({ mode: 'serial' });

type Notification = { id: string; kind: string; documentId: string; text: string; readAt: string | null; url: string };

const notices = async (person: Api, query = '') => (await person.get<{ items: Notification[] }>(`/notifications${query}`)).items;

const olga = new Api('olga');
const pia = new Api('pia');
let team = '';
let projectId = '';
let sourceId = '';
const PRICES = 'Acme Starter costs $15 per month.\nTeam costs $30 per month, billed monthly.';
const sourcePath = () => `/workspaces/${team}/projects/${projectId}/sources/${sourceId}`;
const setPrices = (text: string) => olga.put(sourcePath(), { name: 'Acme pricing', connectionConfig: text });
const runs = (slug: string, id: string) => olga.get<SectionRun[]>(`/workspaces/${slug}/sections/${id}/runs`);
/** A section's part of the exported Markdown: from its `<!-- live:id -->` marker to the next `<!-- /live -->`. */
const sectionMarkdown = (markdown: string, id: string) => {
  const start = markdown.indexOf(`<!-- live:${id} -->`);
  expect(start, `section ${id} is in the document`).toBeGreaterThanOrEqual(0);
  return markdown.slice(start, markdown.indexOf('<!-- /live -->', start));
};

test.beforeAll(async () => {
  await olga.provision();
  await pia.provision();
  team = (await olga.createTeam(`Live ${RUN}`)).slug;
  await olga.setMember(team, pia, 'viewer');
  projectId = (await olga.project(team, 'Live E2E')).id;
  sourceId = (
    await olga.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: PRICES,
    })
  ).id;
});

test.describe('a template document', () => {
  let doc: DocumentDetail;
  let pricing: LiveSection;
  let shipped: LiveSection;
  let win: LiveSection;
  let first: Suggestion;
  let since = 0;

  test('fills its Keep current section with the stub model: a suggestion citing the source, and a notification', async () => {
    const templates = await olga.get<{ key: string }[]>(`/workspaces/${team}/templates`);
    expect(templates.map((t) => t.key)).toEqual(expect.arrayContaining(['battlecard', 'project-status', 'research-digest', 'topic-tracker']));

    since = await lastStubSeq();
    doc = await olga.post<DocumentDetail>(`/workspaces/${team}/documents`, {
      projectId,
      title: `Competitor ${RUN}`,
      content: { templateKey: 'battlecard', inputs: { pricingPage: { sourceId }, changelogFeed: { sourceId } } },
    });
    expect(doc.templateKey).toBe('battlecard');
    const list = await sections(olga, team, doc.id);
    expect(list.map((s) => s.title).sort()).toEqual(['How we win', 'Pricing', 'What they shipped']);
    pricing = list.find((s) => s.title === 'Pricing')!;
    shipped = list.find((s) => s.title === 'What they shipped')!;
    win = list.find((s) => s.title === 'How we win')!;
    expect(win.mode).toBe('Watch');
    expect(win.inputs).toEqual([pricing, shipped].map(({ id }) => expect.objectContaining({ kind: 'Section', sectionId: id })));

    first = await pendingSuggestion(olga, team, doc.id, pricing.id);
    expect(first.author).toMatchObject({ kind: 'Section', name: 'Pricing' });
    expect(first.edits).toHaveLength(1);
    expectStubEdit(first.edits[0]!, 'Acme Starter costs $15 per month.');
    // The section is [title heading, placeholder]: the stub fills the placeholder in place, one block.
    expect(first.blocks).toHaveLength(1);

    const calls = await stubCalls({ section: pricing.id, schema: 'block_patch', since });
    expect(calls).toHaveLength(1);
    expect(calls[0]!.prompt).toContain('<source key="s1" name="Acme pricing"');
    expect(calls[0]!.prompt).toContain('Acme Starter costs $15 per month.');
    expect(calls[0]!.prompt).toContain('Brief: A brief on one competitor');
    // The suggestion is saved before the run and the section state are, so those are waited for.
    await expect
      .poll(async () => (await runs(team, pricing.id))[0])
      .toMatchObject({ trigger: 'FirstFill', status: 'Succeeded', tokens: 1200, suggestionId: first.id });
    await sectionState(olga, team, pricing.id, 'ChangesWaiting');
    expect((await olga.document(team, doc.id)).changesWaiting).toBe(1);
    expect((await olga.get<{ id: string }[]>(`/workspaces/${team}/needs-review`)).map((d) => d.id)).toContain(doc.id);

    // Add new items with a note (no feed items) writes nothing and calls no model; Watch never calls it.
    await expect.poll(async () => (await runs(team, shipped.id))[0]?.status, { timeout: 30_000 }).toBe('NoChange');
    expect(await stubCalls({ section: shipped.id })).toEqual([]);
    expect(await stubCalls({ section: win.id })).toEqual([]);

    await expect
      .poll(async () => (await notices(olga)).filter((n) => n.documentId === doc.id).map((n) => n.kind))
      .toContain('ChangesWaiting');
    // Viewers can't act on it, so they aren't told.
    expect((await notices(pia)).filter((n) => n.documentId === doc.id)).toEqual([]);
  });

  test('accepting applies it with BeforeAi and AfterAi versions; the section is Up to date; a second accept is 409', async () => {
    const accepted = await olga.post<Suggestion>(`/workspaces/${team}/suggestions/${first.id}/accept`, {});
    expect(accepted.status).toBe('Accepted');
    expect(accepted.edits.map((e) => e.status)).toEqual(['Accepted']);
    await sectionState(olga, team, pricing.id, 'UpToDate');
    const n = (await stubCalls({ section: pricing.id, schema: 'block_patch', since })).at(-1)!.n!;
    await expect.poll(() => olga.markdown(team, doc.id)).toContain(stubMarkdown(n));
    // The heading stays; the placeholder is what was replaced.
    const filled = sectionMarkdown(await olga.markdown(team, doc.id), pricing.id);
    expect(filled).toContain('## Pricing');
    expect(filled).toContain(stubMarkdown(n));
    expect(filled).not.toContain('Arxtic fills this in');
    const versions = await olga.versions(team, doc.id);
    expect(versions.filter((v) => v.suggestionId === first.id).map((v) => v.reason).sort()).toEqual(['AfterAi', 'BeforeAi']);
    const again = await olga.call<{ type: string }>('POST', `/workspaces/${team}/suggestions/${first.id}/accept`, {});
    expect(again.status).toBe(409);
    expect(again.json.type).toBe('suggestion-resolved');
    expect((await olga.document(team, doc.id)).changesWaiting).toBe(0);
  });

  test('the Watch section on it turns stale on that first accepted change, without a model call', async () => {
    // Its first fill recorded what it watches, so the accepted change upstream is news.
    expect((await runs(team, win.id)).map((r) => r.trigger)).toContain('FirstFill');
    const stale = await sectionState(olga, team, win.id, 'Stale', 30_000);
    expect(stale.stateReason).toContain('Pricing changed');
    expect(await stubCalls({ section: win.id })).toEqual([]);
    expect((await olga.document(team, doc.id)).staleSections).toBe(1);
    expect((await olga.get<{ id: string }[]>(`/workspaces/${team}/needs-review`)).map((d) => d.id)).toContain(doc.id);
    await expect
      .poll(async () => (await notices(olga)).filter((n) => n.url.includes(win.id)).map((n) => n.kind))
      .toContain('SectionStale');
  });

  test('Update now after the source changes suggests from the new text; a newer run supersedes the pending one', async () => {
    await setPrices('Acme Starter now costs $18 per month.\nTeam costs $30.');
    const run = await olga.call<{ jobId: string }>('POST', `/workspaces/${team}/sections/${pricing.id}/run`);
    expect(run.status).toBe(202);
    expect(run.json.jobId).toMatch(/^[0-9a-f-]{36}$/);
    const older = await pendingSuggestion(olga, team, doc.id, pricing.id);
    expectStubEdit(older.edits[0]!, 'Acme Starter now costs $18 per month.');

    await setPrices('Acme Starter now costs $19 per month.\nTeam costs $30.');
    expect((await olga.call('POST', `/workspaces/${team}/sections/${pricing.id}/run`)).status).toBe(202);
    await expect
      .poll(async () => (await suggestions(olga, team, doc.id)).find((s) => s.id === older.id)?.status, { timeout: 90_000 })
      .toBe('Superseded');
    const newer = await pendingSuggestion(olga, team, doc.id, pricing.id);
    expect(newer.id).not.toBe(older.id);
    expectStubEdit(newer.edits[0]!, 'Acme Starter now costs $19 per month.');
    await expect
      .poll(async () => (await runs(team, pricing.id)).filter((r) => r.trigger === 'Manual' && r.status === 'Succeeded' && r.tokens === 1200).length)
      .toBe(2);

    // Unchanged inputs: Update now runs, but makes no model call.
    const before = await lastStubSeq();
    expect((await olga.call('POST', `/workspaces/${team}/sections/${pricing.id}/run`)).status).toBe(202);
    await expect.poll(async () => (await runs(team, pricing.id))[0]?.status, { timeout: 30_000 }).toBe('NoChange');
    expect(await stubCalls({ section: pricing.id, since: before })).toEqual([]);

    // Accepting this second change keeps the Watch section stale, still without calling the model.
    await olga.post(`/workspaces/${team}/suggestions/${newer.id}/accept`, {});
    await sectionState(olga, team, win.id, 'Stale', 60_000);
    expect(await stubCalls({ section: win.id })).toEqual([]);

    // "Keep as it is" leaves its text alone and settles it for everyone. A change nobody has looked at yet stays due.
    await expect
      .poll(async () => (await olga.post<LiveSection>(`/workspaces/${team}/sections/${win.id}/keep`, {})).state, { timeout: 30_000 })
      .toBe('KeptAsWritten');
    expect((await olga.document(team, doc.id)).staleSections).toBe(0);
  });

  test('per-block accept and reject: the blocks resolve one at a time, ending PartiallyAccepted', async () => {
    // The first block is a heading that isn't the title ("Plans"), so it is content: the stub replaces it with a
    // paragraph, a structural replace held by the old block and the new one.
    const plans = await olga.createDocument(team, projectId, `Plans ${RUN}`, '## Plan list\n\nStarter is listed at the old price.');
    const ids = await blockIds(olga, team, plans);
    const created = await olga.post<LiveSection>(`/workspaces/${team}/documents/${plans.id}/sections`, {
      title: 'Plans',
      instruction: 'The plans and their prices.',
      inputs: [{ kind: 'Source', sourceId }],
      placement: { wrapBlocks: ids },
    });
    const pending = await pendingSuggestion(olga, team, plans.id, created.id);
    expect(pending.blocks).toHaveLength(2);
    const [oldBlock, newBlock] = pending.blocks as [string, string];
    expect(oldBlock).toBe(ids[0]);

    const unknown = await olga.call<{ type: string }>('POST', `/workspaces/${team}/suggestions/${pending.id}/accept`, {
      blocks: ['00000000-0000-4000-8000-000000000000'],
    });
    expect(unknown.status).toBe(422);
    expect(unknown.json.type).toBe('invalid-patch');

    const part = await olga.post<Suggestion>(`/workspaces/${team}/suggestions/${pending.id}/accept`, { blocks: [newBlock] });
    expect(part.status).toBe('Pending');
    const nothing = await olga.call<{ type: string }>('POST', `/workspaces/${team}/suggestions/${pending.id}/accept`, { blocks: [newBlock] });
    expect(nothing.status).toBe(409);
    expect(nothing.json.type).toBe('suggestion-resolved');
    const done = await olga.post<Suggestion>(`/workspaces/${team}/suggestions/${pending.id}/reject`, { blocks: [oldBlock] });
    expect(done.status).toBe('PartiallyAccepted');
    // The new paragraph went in, and rejecting the old block's removal kept the heading.
    const markdown = await olga.markdown(team, plans.id);
    expect(markdown).toContain('## Plan list');
    expect(markdown).toContain(stubMarkdown(1));
    await expect.poll(async () => (await section(olga, team, created.id)).pendingSuggestionIds).toEqual([]);
  });

  test('Viewers read sections and suggestions but cannot run, resolve or change them', async () => {
    await setPrices('Acme Starter now costs $22 per month.\nTeam costs $30.');
    await olga.post(`/workspaces/${team}/sections/${pricing.id}/run`);
    const pending = await pendingSuggestion(olga, team, doc.id, pricing.id);
    expect((await pia.call('GET', `/workspaces/${team}/documents/${doc.id}/sections`)).status).toBe(200);
    expect((await pia.call('GET', `/workspaces/${team}/documents/${doc.id}/suggestions?status=Pending`)).status).toBe(200);
    for (const [method, path] of [
      ['POST', `/workspaces/${team}/sections/${pricing.id}/run`],
      ['POST', `/workspaces/${team}/suggestions/${pending.id}/accept`],
      ['POST', `/workspaces/${team}/suggestions/${pending.id}/reject`],
      ['POST', `/workspaces/${team}/sections/${pricing.id}/suggestions/accept-all`],
      ['PUT', `/workspaces/${team}/sections/${pricing.id}`],
      ['DELETE', `/workspaces/${team}/sections/${pricing.id}`],
    ] as const) {
      const r = await pia.call(method, path, method === 'PUT' ? { title: 'x' } : method === 'POST' ? {} : undefined);
      expect(r.status, `${method} ${path}`).toBe(403);
    }
    // Accept all, by an editor, resolves it.
    const all = await olga.post<Suggestion[]>(`/workspaces/${team}/sections/${pricing.id}/suggestions/accept-all`, {});
    expect(all.map((s) => [s.id, s.status])).toEqual([[pending.id, 'Accepted']]);
  });

  test('a notice goes when its change is handled, and can be marked read before that', async () => {
    const unread = async () => (await notices(olga, '?unread=true')).filter((n) => n.documentId === doc.id);
    // Every change above was accepted or rejected.
    expect(await unread()).toEqual([]);
    await setPrices('Acme Starter now costs $23 per month.\nTeam costs $30.');
    await olga.post(`/workspaces/${team}/sections/${pricing.id}/run`);
    await pendingSuggestion(olga, team, doc.id, pricing.id);
    await expect.poll(async () => (await unread()).length, { timeout: 30_000 }).toBeGreaterThan(0);
    await olga.post('/notifications/read', {});
    expect(await unread()).toEqual([]);
  });
});

test.describe('the stub model’s Ok edits: Apply automatically and Add new items', () => {
  let modes = '';
  let modesProject = '';
  let modesSource = '';

  test.beforeAll(async () => {
    modes = (await olga.createTeam(`Live modes ${RUN}`)).slug;
    modesProject = (await olga.project(modes, 'Modes E2E')).id;
    modesSource = (
      await olga.post<{ id: string }>(`/workspaces/${modes}/projects/${modesProject}/sources`, {
        connectorType: 'Manual',
        name: 'Build status',
        connectionConfig: 'The build is green on main.\nAll checks passed.',
      })
    ).id;
  });

  test('Apply automatically: the Ok edit is applied directly, with BeforeAi and AfterAi versions, and nothing waits', async () => {
    // The stub replaces the first block after the title heading, "Status: red." (two words of the section's 24), well
    // under LiveSections:AutoDeleteThreshold (0.4).
    const doc = await olga.createDocument(
      modes,
      modesProject,
      `Automatic ${RUN}`,
      '# Status\n\n## Build\n\nStatus: red.\n\nThe nightly build runs on every merge to main and posts its results to the team channel before the morning standup.'
    );
    const ids = await blockIds(olga, modes, doc);
    const since = await lastStubSeq();
    const created = await olga.post<LiveSection>(`/workspaces/${modes}/documents/${doc.id}/sections`, {
      title: 'Build',
      instruction: 'The build status.',
      mode: 'KeepCurrent',
      changes: 'ApplyAutomatically',
      inputs: [{ kind: 'Source', sourceId: modesSource }],
      placement: { wrapBlocks: [ids[1], ids[2], ids[3]] },
    });
    // The first fill runs on its own.
    await expect.poll(async () => (await runs(modes, created.id))[0]?.status, { timeout: 60_000 }).toBe('Succeeded');
    const [call] = await stubCalls({ section: created.id, schema: 'block_patch', since });
    await expect.poll(() => olga.markdown(modes, doc.id)).toContain(stubMarkdown(call!.n!));
    const markdown = sectionMarkdown(await olga.markdown(modes, doc.id), created.id);
    expect(markdown).toContain('## Build');
    expect(markdown).not.toContain('Status: red.');
    expect(markdown).toContain('The nightly build runs on every merge to main');
    await sectionState(olga, modes, created.id, 'UpToDate');
    expect(await suggestions(olga, modes, doc.id, 'Pending')).toEqual([]);
    const applied = (await suggestions(olga, modes, doc.id)).filter((s) => s.sectionId === created.id);
    expect(applied.map((s) => s.status)).toEqual(['Accepted']);
    const versions = await olga.versions(modes, doc.id);
    expect(versions.filter((v) => v.suggestionId === applied[0]!.id).map((v) => v.reason).sort()).toEqual(['AfterAi', 'BeforeAi']);
  });

  test('Apply automatically, but a LargeDeletion: the whole patch becomes a suggestion and the text stays', async () => {
    // Replacing the only content paragraph removes seven of the section's nine words, past the 0.4 threshold.
    const doc = await olga.createDocument(modes, modesProject, `Large ${RUN}`, '# Status\n\n## Build\n\nThe build was red on main yesterday afternoon.');
    const ids = await blockIds(olga, modes, doc);
    const created = await olga.post<LiveSection>(`/workspaces/${modes}/documents/${doc.id}/sections`, {
      title: 'Build',
      instruction: 'The build status.',
      mode: 'KeepCurrent',
      changes: 'ApplyAutomatically',
      inputs: [{ kind: 'Source', sourceId: modesSource }],
      placement: { wrapBlocks: [ids[1], ids[2]] },
    });
    const pending = await pendingSuggestion(olga, modes, doc.id, created.id);
    // Suggested instead of applied, each edit saying why.
    expect(pending.edits[0]).toMatchObject({ op: 'replace', verdict: 'Flagged', reasons: ['LargeDeletion'] });
    expect(pending.edits[0]!.citations).toEqual([expect.objectContaining({ quote: 'The build is green on main.', verified: true })]);
    await sectionState(olga, modes, created.id, 'ChangesWaiting');
    expect(await olga.markdown(modes, doc.id)).toContain('The build was red on main yesterday afternoon.');
    expect((await olga.versions(modes, doc.id)).filter((v) => v.suggestionId === pending.id)).toEqual([]);
  });

  test('Add new items: the stub’s entry goes in after the section’s last block, and existing entries stay', async () => {
    const doc = await olga.createDocument(modes, modesProject, `Items ${RUN}`, '# Changelog\n\nReleases, oldest first:\n\n- First release');
    const ids = await blockIds(olga, modes, doc);
    const created = await olga.post<LiveSection>(`/workspaces/${modes}/documents/${doc.id}/sections`, {
      title: 'Releases',
      instruction: 'One line per release.',
      mode: 'AddItems',
      changes: 'AskFirst',
      addPosition: 'Bottom',
      inputs: [{ kind: 'Source', sourceId: modesSource }],
      placement: { wrapBlocks: [ids[1], ids[2]] },
    });
    // A note has no feed items, so the first fill finds nothing to add.
    await expect.poll(async () => (await runs(modes, created.id))[0]?.error, { timeout: 60_000 }).toBe('There are no new items.');

    seedItems(created.id, modesSource, ['Tern 4.3', 'Tern 4.4']);
    // The inputs must change for the run to go past "The inputs haven't changed"; the new text names no entry.
    await olga.put(`/workspaces/${modes}/projects/${modesProject}/sources/${modesSource}`, {
      name: 'Build status',
      connectionConfig: 'The build is green on main.\nTwo releases are out.',
    });
    const since = await lastStubSeq();
    await olga.post(`/workspaces/${modes}/sections/${created.id}/run`);
    const suggestion = await pendingSuggestion(olga, modes, doc.id, created.id);
    expect(suggestion.edits).toHaveLength(1);
    expectStubEdit(suggestion.edits[0]!, 'The build is green on main.', 'insert_after');
    expect(suggestion.edits[0]!.block).toBe(ids[2]);
    const [call] = await stubCalls({ section: created.id, schema: 'block_patch', since });
    expect(call!.prompt).toContain('mode="AddItems"');
    // The seeded entries reach the prompt as its entry list.
    expect(call!.prompt).toContain('<entry key="e2e:0:Tern 4.3"');
    expect(call!.prompt).toContain('<entry key="e2e:1:Tern 4.4"');

    expect((await olga.post<Suggestion>(`/workspaces/${modes}/suggestions/${suggestion.id}/accept`, {})).status).toBe('Accepted');
    const entry = stubItem(call!.n!).slice(2);
    await expect.poll(() => olga.markdown(modes, doc.id)).toContain(entry);
    const markdown = await olga.markdown(modes, doc.id);
    expect(markdown.indexOf(entry)).toBeGreaterThan(markdown.indexOf('- First release'));
    expect(markdown).toContain('Releases, oldest first:');
    await sectionState(olga, modes, created.id, 'UpToDate');
    // Both entries the run listed count as written.
    expect(psql(`select item_key || '=' || state from live_section_items where section_id = '${created.id}' order by item_key`).split('\n')).toEqual([
      'e2e:0:Tern 4.3=Added',
      'e2e:1:Tern 4.4=Added',
    ]);
  });
});
