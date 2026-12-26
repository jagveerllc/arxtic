// Zip export and import end to end (CONTRACTS C48).
//
// What it checks:
// - The documents tab's Export makes a zip in the background and downloads it: a folder for the project, a Markdown
//   file per document (title in front matter, live section markers), the image a document shows next to it, a
//   relative link between two documents, and arxtic.json with the live section's settings and no person.
// - The Settings tab's Import a zip brings that zip into another project: the documents and their titles, the link
//   between them pointing at the new document, the image stored again for the new document, the live section back
//   and set to Ask first; the history lists the import with its report.
// - A Notion-style zip through the API: titles without Notion's page ids, a relative link and an image kept, a CSV
//   database left out and reported.
// - Hostile zips (a path outside the archive, a symbolic link, an encrypted entry) are refused at once with 422
//   invalid-archive and create nothing; Viewers export but can't import; a tampered download link is 404.
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { Api, fileForm, type DocumentDetail } from '../../lib/api.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { sections } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';
import { buildZip, readZip } from '../../lib/zip.ts';

test.describe.configure({ mode: 'serial' });

const DOCX = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';
const SAMPLE_DOCX = readFileSync(new URL('../../fixtures/docx/sample.docx', import.meta.url));

type ArchiveReport = {
  documents: number;
  files: number;
  liveSections: number;
  sources: number;
  skippedCount: number;
  created: { path: string; documentId: string; title: string }[];
  skipped: { path: string; reason: string }[];
};
type Archive = {
  id: string;
  kind: 'Export' | 'Import';
  status: 'Queued' | 'Running' | 'Succeeded' | 'Failed';
  jobId: string | null;
  report: ArchiveReport | null;
  error: string | null;
  downloadUrl: string | null;
};

const arlo = new Api('arlo');
const yuki = new Api('yuki');
let team = '';
let sourceProject = '';
let targetProject = '';
let page: Page;
let exported: Buffer;
const PROJECT_NAME = `Handbook ${RUN}`;

const docs = (api: Api, projectId: string) => api.get<DocumentDetail[]>(`/workspaces/${team}/documents?projectId=${projectId}`);

/** Uploads a zip into a project through the API. */
const importZip = (api: Api, projectId: string, name: string, body: Buffer) =>
  api.call<Archive>('POST', `/workspaces/${team}/projects/${projectId}/import`, fileForm({ name, type: 'application/zip', body }));

/** Waits for the archive's job to finish and returns it. */
async function finished(api: Api, id: string): Promise<Archive> {
  let archive: Archive | undefined;
  await expect
    .poll(async () => (archive = await api.get<Archive>(`/workspaces/${team}/archives/${id}`)).status, { timeout: 90_000 })
    .toMatch(/Succeeded|Failed/);
  return archive!;
}

test.beforeAll(async ({ browser }) => {
  await arlo.provision();
  await yuki.provision();
  team = (await arlo.createTeam(`Zips ${RUN}`)).slug;
  await arlo.setMember(team, yuki, 'viewer');
  sourceProject = (await arlo.project(team, PROJECT_NAME)).id;
  targetProject = (await arlo.project(team, `Imported ${RUN}`)).id;

  // Release notes, then Onboarding linking to it with a live section, and a Word import that shows an image.
  const notes = await arlo.createDocument(team, sourceProject, 'Release notes', '# Release notes\n\nVersion 2 is out.\n');
  const onboarding = await arlo.createDocument(
    team,
    sourceProject,
    'Onboarding',
    `# Onboarding\n\nRead the [release notes](arxtic-document:${notes.id}) first.\n`
  );
  await arlo.post(`/workspaces/${team}/documents/${onboarding.id}/sections`, {
    title: 'Status',
    instruction: 'Summarize where things stand.',
    mode: 'KeepCurrent',
    changes: 'ApplyAutomatically',
    rhythm: { kind: 'Daily', time: '09:00', timezone: 'UTC' },
    inputs: [],
    placement: {},
  });
  const word = await arlo.call<DocumentDetail>(
    'POST',
    `/workspaces/${team}/documents/import`,
    fileForm({ name: 'Quarterly plan.docx', type: DOCX, body: SAMPLE_DOCX }, { projectId: sourceProject })
  );
  expect(word.status).toBe(201);

  ({ page } = await signIn(browser, 'arlo', { path: `/w/${team}/projects/${sourceProject}` }));
});

test("the documents tab exports the project as a zip of Markdown with its image, links and live section", async () => {
  await page.goto(`${APP}/w/${team}/projects/${sourceProject}`);
  await expect(page.getByTestId('documents')).toBeVisible();
  await page.getByTestId('export-project').click();
  const dialog = page.getByTestId('export-archive-dialog');
  await expect(dialog).toBeVisible();
  const link = dialog.getByTestId('archive-download');
  await expect(link).toBeVisible({ timeout: 90_000 });
  await expect(dialog.getByTestId('archive-done')).toContainText('Ready: 3 documents, 1 file, 1 live section.');
  await page.screenshot({ path: OUT + 'archive-export.png' });

  const [download] = await Promise.all([page.waitForEvent('download'), link.click()]);
  expect(download.suggestedFilename()).toBe(`${team}-${PROJECT_NAME}-${new Date().toISOString().slice(0, 10)}.zip`);
  exported = readFileSync((await download.path())!);
  const files = readZip(exported);
  const folder = PROJECT_NAME;
  expect([...files.keys()].sort()).toEqual(
    expect.arrayContaining(['arxtic.json', `${folder}/Onboarding.md`, `${folder}/Release notes.md`, `${folder}/Quarterly plan.md`])
  );

  const onboarding = files.get(`${folder}/Onboarding.md`)!.toString('utf8');
  expect(onboarding).toMatch(/^---\ntitle: "Onboarding"\n---\n/);
  expect(onboarding).toContain('[release notes](Release%20notes.md)');
  expect(onboarding).toMatch(/<!-- live:[0-9a-f-]{36} -->[\s\S]*<!-- \/live -->/);

  const plan = files.get(`${folder}/Quarterly plan.md`)!.toString('utf8');
  const image = /!\[A chart]\((Quarterly%20plan\/[^)]+\.png)\)/.exec(plan);
  expect(image, 'the image is a relative path next to the document').not.toBeNull();
  const png = files.get(`${folder}/${decodeURIComponent(image![1]!)}`)!;
  expect(png.subarray(0, 4).toString('hex')).toBe('89504e47');

  const manifest = JSON.parse(files.get('arxtic.json')!.toString('utf8'));
  expect(manifest.format).toBe('arxtic-archive');
  expect(manifest.projects[0].name).toBe(PROJECT_NAME);
  const section = manifest.projects[0].documents.find((d: { title: string }) => d.title === 'Onboarding').liveSections[0];
  expect(section).toMatchObject({ title: 'Status', mode: 'keepCurrent', changes: 'applyAutomatically' });
  const text = files.get('arxtic.json')!.toString('utf8');
  expect(text).not.toContain('arlo_e2e');
  expect(text).not.toContain('Arlo');
});

test('the download link only works as signed, and Viewers export but cannot import', async () => {
  const mine = await arlo.get<Archive[]>(`/workspaces/${team}/archives`);
  const url = mine.find((a) => a.kind === 'Export')!.downloadUrl!;
  expect((await fetch(`${APP}${url}`)).status).toBe(200);
  const tampered = url.replace(/sig=([^&]+)/, (_, sig: string) => `sig=${sig.startsWith('A') ? 'B' : 'A'}${sig.slice(1)}`);
  expect((await fetch(`${APP}${tampered}`)).status).toBe(404);
  expect((await fetch(`${APP}${url.replace(/exp=\d+/, 'exp=9999999999')}`)).status).toBe(404);

  const viewerExport = await yuki.call<Archive>('POST', `/workspaces/${team}/projects/${sourceProject}/export`);
  expect(viewerExport.status).toBe(201);
  expect((await finished(yuki, viewerExport.json.id)).status).toBe('Succeeded');
  expect((await importZip(yuki, targetProject, 'notes.zip', buildZip([{ name: 'a.md', data: '# A' }]))).status).toBe(403);
  expect((await yuki.call('POST', `/workspaces/${team}/export`)).status).toBe(403);
});

test("Settings' Import a zip brings the export into another project, live section set to ask first", async () => {
  await page.goto(`${APP}/w/${team}/projects/${targetProject}?tab=settings`);
  await page.getByTestId('settings-import').click();
  const dialog = page.getByTestId('import-archive-dialog');
  await dialog.getByTestId('archive-file').setInputFiles({ name: 'handbook.zip', mimeType: 'application/zip', buffer: exported });
  await dialog.getByTestId('archive-upload').click();
  await expect(dialog.getByTestId('archive-done')).toContainText('Imported 3 documents, 1 image, 1 live section.', { timeout: 90_000 });
  await expect(dialog.getByTestId('archive-created').getByRole('link')).toHaveCount(3);
  await page.screenshot({ path: OUT + 'archive-import.png' });
  await dialog.locator('.dialog-footer').getByRole('button', { name: 'Close' }).click();
  await expect(page.getByTestId('archive-history')).toContainText('3 documents imported');

  const imported = await docs(arlo, targetProject);
  expect(imported.map((d) => d.title).sort()).toEqual(['Onboarding', 'Quarterly plan', 'Release notes']);
  const byTitle = (title: string) => imported.find((d) => d.title === title)!;
  const onboarding = await arlo.markdown(team, byTitle('Onboarding').id);
  expect(onboarding).toContain(`[release notes](arxtic-document:${byTitle('Release notes').id})`);
  const plan = await arlo.markdown(team, byTitle('Quarterly plan').id);
  const image = /!\[A chart]\(arxtic-file:([0-9a-f-]{36})\)/.exec(plan);
  expect(image).not.toBeNull();
  expect((await arlo.call('GET', `/workspaces/${team}/files/${image![1]}`)).status).toBe(200);

  const [section] = await sections(arlo, team, byTitle('Onboarding').id);
  expect(section).toMatchObject({ title: 'Status', mode: 'KeepCurrent', changes: 'AskFirst' });
  expect(section!.rhythm).toMatchObject({ kind: 'Daily', time: '09:00' });
});

test('a Notion-style zip: titles without page ids, a relative link and an image kept, a CSV reported', async () => {
  const png = [...readZip(exported)].find(([name]) => name.endsWith('.png'))![1];
  const id = 'a1b2c3d4e5f60718293a4b5c6d7e8f90';
  const zip = buildZip([
    { name: `Wiki ${id}.md`, data: `# Wiki\n\nSee [Team](Wiki/Team%20${id}.md).\n\n![logo](Wiki/logo.png)\n` },
    { name: `Wiki/Team ${id}.md`, data: '# Team\n\nWho we are.\n' },
    { name: 'Wiki/logo.png', data: png, deflate: false },
    { name: `Wiki/Tasks ${id}.csv`, data: 'Name,Done\nShip,Yes\n' },
    { name: '__MACOSX/._Wiki.md', data: 'resource fork' },
  ]);
  const started = await importZip(arlo, targetProject, 'Notion export.zip', zip);
  expect(started.status).toBe(201);
  const done = await finished(arlo, started.json.id);
  expect(done.status, done.error ?? '').toBe('Succeeded');
  expect(done.report!.created.map((c) => c.title).sort()).toEqual(['Team', 'Wiki']);
  expect(done.report!.files).toBe(1);
  expect(done.report!.skipped).toEqual([{ path: `Wiki/Tasks ${id}.csv`, reason: "Databases (CSV files) aren't imported." }]);
  const wiki = done.report!.created.find((c) => c.title === 'Wiki')!;
  const teamPage = done.report!.created.find((c) => c.title === 'Team')!;
  const markdown = await arlo.markdown(team, wiki.documentId);
  expect(markdown).toContain(`[Team](arxtic-document:${teamPage.documentId})`);
  expect(markdown).toMatch(/!\[logo]\(arxtic-file:[0-9a-f-]{36}\)/);
});

test('hostile zips are refused at once and create nothing', async () => {
  const before = (await docs(arlo, targetProject)).length;
  const hostile: [string, Buffer][] = [
    ['a path outside the archive', buildZip([{ name: '../escape.md', data: '# Out' }])],
    ['a symbolic link', buildZip([{ name: 'link.md', data: '/etc/passwd', externalAttributes: 0xa1ff << 16 }])],
    ['an encrypted entry', buildZip([{ name: 'secret.md', data: '# Secret', flags: 1 }])],
    ['names differing only in case', buildZip([{ name: 'A.md', data: '# A' }, { name: 'a.md', data: '# a' }])],
    ['not a zip', Buffer.from('# Just Markdown\n')],
  ];
  for (const [what, body] of hostile) {
    const r = await importZip(arlo, targetProject, 'bad.zip', body);
    expect(r.status, what).toBe(422);
    expect((r.json as unknown as { type: string }).type, what).toBe('invalid-archive');
  }
  expect(await docs(arlo, targetProject)).toHaveLength(before);
});
