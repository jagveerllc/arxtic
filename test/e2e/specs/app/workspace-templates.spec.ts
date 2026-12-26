// A workspace's own templates (CONTRACTS C14.1). Users: tamsin (Owner of a new team), vito (Viewer there).
//
//   1. Save as template (the editor's More menu) keeps the document's accepted text and its live section; the note the
//      section reads becomes an input whose text a new source starts with, and the source itself, which the form
//      picks when the project has it. A Viewer can't save one (403).
//   2. The gallery shows it under "Made in this workspace" with its maker; Use template picks the project's source,
//      and the new document has the text and a new section reading it. In another project the form makes a new note
//      with the same text.
//   3. Its maker renames and deletes it from the gallery; a Viewer can't (403), and it's gone for everyone.
//
// The backend's WorkspaceTemplatesApiTests and the SPA's templates page and editor tests cover the same rules.
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { blockIds, sections, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type TemplateSummary = {
  key: string;
  id: string | null;
  name: string;
  scope: 'BuiltIn' | 'Workspace';
  canManage: boolean;
  createdBy: { name: string } | null;
  sections: { ref: string; title: string }[];
  inputs: { slot: string; connector: string; fields: string[]; hint: string | null; sourceId: string | null }[];
};
type Source = { id: string; name: string; connectorType: string; connectionConfig: string | null };

const tamsin = new Api('tamsin');
const vito = new Api('vito');
let team = '';
let projectId = '';
let otherProjectId = '';
let brief: DocumentDetail;
let noteId = '';
let section: LiveSection;
let page: Page;
const NAME = `Market brief template ${RUN}`;

const own = async (api: Api) =>
  (await api.get<TemplateSummary[]>(`/workspaces/${team}/templates`)).filter((t) => t.scope === 'Workspace');

test.beforeAll(async ({ browser }) => {
  await tamsin.provision();
  await vito.provision();
  team = (await tamsin.createTeam(`Templates ${RUN}`)).slug;
  await tamsin.setMember(team, vito, 'viewer');
  projectId = (await tamsin.project(team, 'Briefs')).id;
  otherProjectId = (await tamsin.project(team, 'Next year')).id;
  brief = await tamsin.createDocument(team, projectId, `Market brief ${RUN}`, '# Market brief\n\n## Pricing\n\nStarter is $12.\n\n## Notes\n\nKept by hand.');
  noteId = (
    await tamsin.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Price list',
      connectionConfig: 'Starter is $14 from January.',
    })
  ).id;
  const ids = await blockIds(tamsin, team, brief);
  section = await tamsin.post<LiveSection>(`/workspaces/${team}/documents/${brief.id}/sections`, {
    title: 'Pricing',
    instruction: 'The current plan prices.',
    inputs: [{ kind: 'Source', sourceId: noteId }],
    placement: { wrapBlocks: [ids[1], ids[2]] },
  });
  ({ page } = await signIn(browser, 'tamsin', { path: `/w/${team}` }));
});

test("1. Save as template keeps the text and the live section, the note it reads becoming an input", async () => {
  expect((await vito.call('POST', `/workspaces/${team}/documents/${brief.id}/template`, { name: 'Mine' })).status).toBe(403);

  await openEditor(page, team, brief.id);
  await page.getByTestId('more-menu').click();
  await page.getByTestId('save-as-template').click();
  const dialog = page.getByTestId('template-details-dialog');
  await expect(dialog.getByTestId('template-name-input')).toHaveValue(brief.title);
  await dialog.getByTestId('template-name-input').fill(NAME);
  await dialog.getByTestId('template-description-input').fill('Pricing, kept current, and notes.');
  await page.screenshot({ path: OUT + 'save-as-template.png' });
  await dialog.getByTestId('template-details-submit').click();
  await expect(dialog).toBeHidden();
  await expect(page.locator('.toast').filter({ hasText: 'Saved as a template' })).toBeVisible();

  const [saved] = await own(tamsin);
  expect(saved).toMatchObject({ name: NAME, key: `workspace:${saved!.id}`, canManage: true, createdBy: { name: 'Tamsin E2e' } });
  expect(saved!.sections).toEqual([expect.objectContaining({ ref: section.id, title: 'Pricing' })]);
  expect(saved!.inputs).toEqual([
    expect.objectContaining({ slot: 'source1', connector: 'Manual', fields: [], sourceId: noteId, hint: expect.stringContaining('text as it was') }),
  ]);
  // Viewers see it, but may not change it.
  expect((await own(vito)).map((t) => [t.name, t.canManage])).toEqual([[NAME, false]]);
});

test('2. Use template: the project\'s note in one project, a new note with its text in another', async () => {
  await page.goto(`${APP}/w/${team}/templates`);
  const card = page.getByTestId('own-templates').getByTestId('template-card').filter({ hasText: NAME });
  await expect(card.getByTestId('template-maker')).toHaveText('Made by Tamsin E2e');
  await page.screenshot({ path: OUT + 'workspace-templates.png' });
  await card.getByTestId('use-template').click();
  await page.getByTestId('template-project').selectOption(projectId);
  await expect(page.getByTestId('slot-source-source1')).toHaveValue(noteId);
  await page.getByTestId('template-title').fill(`From the template ${RUN}`);
  await page.getByTestId('template-create').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror')).toContainText('Kept by hand.');
  const first = page.url().split('/d/')[1]!;
  const [made] = await sections(tamsin, team, first);
  expect(made).toMatchObject({ title: 'Pricing', instruction: 'The current plan prices.', inputs: [expect.objectContaining({ sourceId: noteId })] });
  expect(made!.id).not.toBe(section.id);
  expect(await tamsin.markdown(team, first)).toMatch(new RegExp(`<!-- live:${made!.id} -->\\s*## Pricing\\s*Starter is \\$12\\.`));

  // In a project without the note, the form makes a new one with the same text.
  const [saved] = await own(tamsin);
  const created = await tamsin.post<DocumentDetail & { createdSources: { sourceId: string }[] }>(`/workspaces/${team}/documents`, {
    projectId: otherProjectId,
    title: `Next year ${RUN}`,
    content: { templateKey: saved!.key, timezone: 'UTC', inputs: { source1: { connector: 'Manual', config: {} } } },
  });
  const notes = await tamsin.get<Source[]>(`/workspaces/${team}/projects/${otherProjectId}/sources`);
  expect(notes.map((s) => [s.name, s.connectorType, s.connectionConfig])).toEqual([['Price list', 'Manual', 'Starter is $14 from January.']]);
  expect(created.createdSources.map((s) => s.sourceId)).toEqual([notes[0]!.id]);
});

test('3. its maker renames and deletes it in the gallery; a Viewer can\'t', async () => {
  const [saved] = await own(tamsin);
  expect((await vito.call('PUT', `/workspaces/${team}/templates/${saved!.id}`, { name: 'Mine' })).status).toBe(403);
  expect((await vito.call('DELETE', `/workspaces/${team}/templates/${saved!.id}`)).status).toBe(403);

  await page.goto(`${APP}/w/${team}/templates`);
  const ownTemplates = page.getByTestId('own-templates');
  await ownTemplates.getByRole('button', { name: `Rename ${NAME}` }).click();
  const dialog = page.getByTestId('template-details-dialog');
  await dialog.getByTestId('template-name-input').fill(`Weekly brief ${RUN}`);
  await dialog.getByTestId('template-details-submit').click();
  await expect(dialog).toBeHidden();
  await expect(ownTemplates.getByTestId('template-name')).toHaveText([`Weekly brief ${RUN}`]);
  expect((await own(vito)).map((t) => t.name)).toEqual([`Weekly brief ${RUN}`]);

  await ownTemplates.getByRole('button', { name: `Delete Weekly brief ${RUN}` }).click();
  await page.getByRole('alertdialog').getByTestId('confirm').click();
  await expect(page.getByTestId('own-templates-empty')).toBeVisible();
  expect(await own(vito)).toEqual([]);
  expect((await tamsin.call('DELETE', `/workspaces/${team}/templates/${saved!.id}`)).status).toBe(404);
});
