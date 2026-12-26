// Live sections before any run (CONTRACTS C11 and C12): creating a section at the end or around existing blocks,
// its defaults and state, settings, pause and resume, source and section inputs with the cycle check, detaching by
// deleting its node in the editor and re-attaching with undo, deleting it while keeping its content, the
// live_sections limit (12 in compose.e2e.yaml), and Viewers. Runs, suggestions and templates are in
// live-sections.spec.ts.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { command, editorText, openEditor } from '../../lib/editor.ts';
import { RUN } from '../../lib/env.ts';
import { blockIds, section, sections, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const quinn = new Api('quinn');
const rae = new Api('rae');
let team = '';
let projectId = '';
let sourceId = '';

test.beforeAll(async () => {
  await quinn.provision();
  await rae.provision();
  team = (await quinn.createTeam(`Sections ${RUN}`)).slug;
  await quinn.setMember(team, rae, 'viewer');
  projectId = (await quinn.project(team, 'Sections E2E')).id;
  sourceId = (
    await quinn.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Release notes',
      connectionConfig: 'Version 4.2 ships parallel sharding.',
    })
  ).id;
});


const createSection = (doc: DocumentDetail, body: Record<string, unknown>) =>
  quinn.call<LiveSection & { type?: string; limit?: string; sectionId?: string }>('POST', `/workspaces/${team}/documents/${doc.id}/sections`, body);

let doc: DocumentDetail;
let wrapped: LiveSection;
let appended: LiveSection;
let placedAt = 0;

test('a section around existing blocks keeps them; one with no placement is added at the end; defaults apply', async () => {
  doc = await quinn.createDocument(team, projectId, `Release brief ${RUN}`, '# Release brief\n\n## Latest\n\nTern 4.1 is current.\n\n## Notes\n\nWritten by hand.');
  const ids = await blockIds(quinn, team, doc);
  expect(ids).toHaveLength(5);

  const created = await createSection(doc, {
    title: 'Latest release',
    instruction: 'The latest release and its headline change.',
    inputs: [{ kind: 'Source', sourceId }],
    placement: { wrapBlocks: [ids[1], ids[2]] },
  });
  expect(created.status).toBe(201);
  expect(created.headers.get('location')).toContain(created.json.id);
  wrapped = created.json;
  placedAt = Date.now();
  expect(wrapped).toMatchObject({
    documentId: doc.id,
    title: 'Latest release',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: expect.objectContaining({ kind: 'OnChange' }),
    addPosition: 'Top',
    status: 'Active',
    inputs: [expect.objectContaining({ kind: 'Source', sourceId, name: 'Release notes', enabled: true })],
  });

  appended = (await createSection(doc, { title: 'Appendix', placement: {} })).json;
  expect(appended.id).toBeTruthy();

  const markdown = await quinn.markdown(team, doc.id);
  expect(markdown).toMatch(new RegExp(`<!-- live:${wrapped.id} -->\\s*## Latest\\s*Tern 4\\.1 is current\\.\\s*<!-- /live -->`));
  expect(markdown).toContain(`<!-- live:${appended.id} -->`);
  expect(markdown.indexOf(`live:${appended.id}`)).toBeGreaterThan(markdown.indexOf('Written by hand.'));
  expect((await sections(quinn, team, doc.id)).map((s) => s.title)).toEqual(['Latest release', 'Appendix']);
  await expect.poll(async () => (await quinn.document(team, doc.id)).liveSectionCount).toBe(2);
});

test('the editor shows both sections around their content', async ({ browser }) => {
  const { page } = await signIn(browser, 'quinn');
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('live-section')).toHaveCount(2);
  await expect(page.locator(`[data-section-id="${wrapped.id}"]`)).toContainText('Tern 4.1 is current.');
  await expect(page.locator(`[data-section-id="${appended.id}"]`)).toBeVisible();
});

test('settings change, and a section can be paused and resumed; bad settings are 400', async () => {
  const updated = await quinn.put<LiveSection>(`/workspaces/${team}/sections/${wrapped.id}`, {
    title: 'Latest stable release',
    mode: 'AddItems',
    rhythm: { kind: 'Weekly', time: '09:00', weekday: 'Monday', timezone: 'Europe/Berlin' },
    addPosition: 'Bottom',
  });
  expect(updated).toMatchObject({
    title: 'Latest stable release',
    mode: 'AddItems',
    rhythm: { kind: 'Weekly', time: '09:00', weekday: 'Monday', timezone: 'Europe/Berlin' },
    addPosition: 'Bottom',
  });
  expect((await quinn.put<LiveSection>(`/workspaces/${team}/sections/${wrapped.id}`, { status: 'Paused' })).status).toBe('Paused');
  expect((await quinn.put<LiveSection>(`/workspaces/${team}/sections/${wrapped.id}`, { status: 'Active' })).status).toBe('Active');
  for (const body of [{ status: 'Detached' }, { rhythm: { kind: 'Daily', time: '25:00' } }, { rhythm: { kind: 'Daily', time: '09:00', timezone: 'Mars/Olympus' } }]) {
    expect((await quinn.call('PUT', `/workspaces/${team}/sections/${wrapped.id}`, body)).status, JSON.stringify(body)).toBe(400);
  }
  await quinn.put(`/workspaces/${team}/sections/${wrapped.id}`, { mode: 'KeepCurrent', rhythm: { kind: 'OnChange' } });
});

test('a section can read another; a dependency cycle is refused with 422 dependency-cycle', async () => {
  const reader = await quinn.put<LiveSection>(`/workspaces/${team}/sections/${appended.id}`, {
    mode: 'Watch',
    inputs: [{ kind: 'Section', sectionId: wrapped.id }],
  });
  expect(reader.inputs).toEqual([expect.objectContaining({ kind: 'Section', sectionId: wrapped.id, name: 'Latest stable release' })]);
  const cycle = await quinn.call<{ type: string; sectionId?: string }>('PUT', `/workspaces/${team}/sections/${wrapped.id}`, {
    inputs: [
      { kind: 'Source', sourceId },
      { kind: 'Section', sectionId: appended.id },
    ],
  });
  expect(cycle.status).toBe(422);
  expect(cycle.json.type).toBe('dependency-cycle');
  expect((await section(quinn, team, wrapped.id)).inputs.map((i) => i.kind)).toEqual(['Source']);
  expect((await quinn.call('PUT', `/workspaces/${team}/sections/${wrapped.id}`, { inputs: [{ kind: 'Section', sectionId: wrapped.id }] })).status).toBe(422);
});

test('Update now queues a run: 202 with a job id', async () => {
  const run = await quinn.call<{ jobId: string }>('POST', `/workspaces/${team}/sections/${wrapped.id}/run`);
  expect(run.status).toBe(202);
  expect(run.json.jobId).toMatch(/^[0-9a-f-]{36}$/);
  expect((await quinn.call('GET', `/workspaces/${team}/sections/${wrapped.id}/runs`)).status).toBe(200);
});

test('deleting a section’s node in the editor detaches it; undo brings it back, attached again', async ({ browser }) => {
  const { page } = await signIn(browser, 'quinn');
  await openEditor(page, team, doc.id);
  // The placement sweep ignores a missing node until the document is stored 30 s after the section was placed (its
  // ProjectionMargin, so a projection stored just before the node arrived can't detach it).
  await page.waitForTimeout(Math.max(0, placedAt + 32_000 - Date.now()));
  await page.evaluate((id) => {
    const editor = editorOf();
    let at = -1;
    let size = 0;
    editor.state.doc.descendants((node: { type: { name: string }; attrs: Record<string, unknown>; nodeSize: number }, pos: number) => {
      if (node.type.name === 'liveSection' && node.attrs['sectionId'] === id) {
        at = pos;
        size = node.nodeSize;
      }
    });
    editor.view.dispatch(editor.state.tr.delete(at, at + size));
  }, wrapped.id);
  await expect(page.locator(`[data-section-id="${wrapped.id}"]`)).toHaveCount(0);
  await expect.poll(async () => (await section(quinn, team, wrapped.id)).status, { timeout: 30_000 }).toBe('Detached');
  const refused = await quinn.call<{ type: string }>('PUT', `/workspaces/${team}/sections/${wrapped.id}`, { title: 'x' });
  expect(refused.status).toBe(409);
  expect(refused.json.type).toBe('section-detached');
  expect((await quinn.call('POST', `/workspaces/${team}/sections/${wrapped.id}/run`)).status).toBe(409);

  await command(page, 'undo');
  await expect(page.locator(`[data-section-id="${wrapped.id}"]`)).toContainText('Tern 4.1 is current.');
  await expect.poll(async () => (await section(quinn, team, wrapped.id)).status, { timeout: 30_000 }).toBe('Active');
});

test('DELETE unwraps a section and keeps its content', async ({ browser }) => {
  expect((await quinn.call('DELETE', `/workspaces/${team}/sections/${appended.id}`)).status).toBe(204);
  expect((await quinn.call('GET', `/workspaces/${team}/sections/${appended.id}`)).status).toBe(404);
  const markdown = await quinn.markdown(team, doc.id);
  expect(markdown).not.toContain(`live:${appended.id}`);
  expect(markdown).toContain('Written by hand.');
  const { page } = await signIn(browser, 'quinn');
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('live-section')).toHaveCount(1);
  expect(await editorText(page)).toContain('Written by hand.');
});

test('Viewers read sections but cannot create, change, run or delete them', async () => {
  expect((await rae.call('GET', `/workspaces/${team}/documents/${doc.id}/sections`)).status).toBe(200);
  expect((await rae.call('GET', `/workspaces/${team}/sections/${wrapped.id}`)).status).toBe(200);
  for (const [method, path, body] of [
    ['POST', `/workspaces/${team}/documents/${doc.id}/sections`, { title: 'Mine', placement: {} }],
    ['PUT', `/workspaces/${team}/sections/${wrapped.id}`, { title: 'x' }],
    ['POST', `/workspaces/${team}/sections/${wrapped.id}/run`, undefined],
    ['DELETE', `/workspaces/${team}/sections/${wrapped.id}`, undefined],
  ] as const) {
    expect((await rae.call(method, path, body)).status, `${method} ${path}`).toBe(403);
  }
  // Another workspace sees nothing.
  const outsider = new Api('jack');
  await outsider.provision();
  expect((await outsider.call('GET', `/workspaces/${team}/sections/${wrapped.id}`)).status).toBe(404);
});

test('the live_sections limit: past 12 in the workspace, creating one is 402 limit-reached', async () => {
  const other = await quinn.createDocument(team, projectId, `Many sections ${RUN}`, 'Lots.');
  let count = (await sections(quinn, team, doc.id)).length;
  while (count < 12) {
    expect((await createSection(other, { title: `Extra ${count}`, placement: {} })).status).toBe(201);
    count++;
  }
  const refused = await createSection(other, { title: 'One too many', placement: {} });
  expect(refused.status).toBe(402);
  expect(refused.json).toMatchObject({ type: 'limit-reached', limit: 'live_sections' });
});
