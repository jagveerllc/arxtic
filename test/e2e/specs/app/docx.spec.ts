// Word import and export end to end (CONTRACTS C24). The fixtures in fixtures/docx/ were generated
// by collab/test/support/docx-fixtures.ts (raw WordprocessingML, built byte by byte), which the collab tests use too:
// - sample.docx: Heading 1 and 2, bold/italic/underline, a nested bullet list, a 2-column table with a merged row,
//   a PNG image ("A chart"), an EMF image (left out with a warning), an https link, a javascript: link, a footnote.
// - xxe-external-entity.docx: a DOCTYPE with a SYSTEM entity in word/document.xml → 422 invalid-content.
// - zip-bomb-ratio.docx: 10 MiB of spaces deflated to 12 KB in one part → 413 too-large-to-convert.
// - zip-bomb-entries.docx: 1,006 parts → 413 too-large-to-convert.
// - declared-size-lie.docx: the body inflates past the size its directory declares → 413 too-large-to-convert.
// - not-word-zip.docx: a spreadsheet package → 415 unsupported-file-type (the API reads [Content_Types].xml).
// - corrupt-zip.docx: a Word package whose body fails its checksum → 422 invalid-content.
//
// What it checks:
// - The project page's Import takes a Word file; the new document opens with its headings, list, table and image.
// - The import's warnings name the EMF image; the javascript: link is text; the https link is a link.
// - The editor's More menu downloads Word (.docx) and imports a Word file as a new document, which opens.
// - Export → import round trip through the API keeps headings, lists, tables, marks, links and images.
// - The attacks and caps answer their statuses, and create nothing.
// - Viewers may export but not import.
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { Api, fileForm, type DocumentDetail } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

const FIXTURES = new URL('../../fixtures/docx/', import.meta.url);
const DOCX = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';
const fixture = (name: string) => readFileSync(new URL(name, FIXTURES));

test.describe.configure({ mode: 'serial' });

const ivy = new Api('ivy');
const vera = new Api('vera');
let team = '';
let projectId = '';
let page: Page;

type Imported = DocumentDetail & { warnings?: string[] };

const importFile = (api: Api, name: string, body: Buffer, type = DOCX) =>
  api.call<Imported>('POST', `/workspaces/${team}/documents/import`, fileForm({ name, type, body }, { projectId }));

test.beforeAll(async ({ browser }) => {
  await ivy.provision();
  await vera.provision();
  team = (await ivy.createTeam(`Word ${RUN}`)).slug;
  await ivy.setMember(team, vera, 'viewer');
  projectId = (await ivy.project(team, 'Word E2E')).id;
  ({ page } = await signIn(browser, 'ivy', { path: `/w/${team}/projects/${projectId}` }));
});

test('the project page imports a Word file: it opens with its headings, list, table and image', async () => {
  await page.goto(`${APP}/w/${team}/projects/${projectId}`);
  await page.getByTestId('import-markdown').click();
  await page.getByTestId('document-file').setInputFiles({ name: `Quarterly plan ${RUN}.docx`, mimeType: DOCX, buffer: fixture('sample.docx') });
  await expect(page.getByTestId('document-word-file')).toContainText('.docx');
  await page.getByTestId('create-document-submit').click();

  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  // The warning toast names what was left out. It shows for 8 s, so check it before waiting for the save.
  await expect(page.getByText(/An image in EMF was left out/)).toBeVisible();
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror h1')).toHaveText('Quarterly plan');
  await expect(page.locator('.ProseMirror h2')).toHaveText('Goals');
  await expect(page.locator('.ProseMirror ul li')).toHaveCount(3);
  await expect(page.locator('.ProseMirror table tr')).toHaveCount(3);
  await expect(page.locator('.ProseMirror img')).toHaveCount(1);
  await expect(page.locator('.ProseMirror a[href="https://example.com/"]')).toHaveText('our site');
  await expect(page.locator('.ProseMirror a[href^="javascript"]')).toHaveCount(0);
  await expect(page.locator('.ProseMirror')).toContainText('a script link');
  await expect(page.locator('.ProseMirror')).toContainText('Its source.');
  await expect(page.locator('.ProseMirror')).not.toContainText('↑');
  await page.screenshot({ path: OUT + 'docx-imported.png' });
});

test('the import through the API answers warnings, stores the image, and titles the document after the file', async () => {
  const r = await importFile(ivy, `plan-${RUN}.docx`, fixture('sample.docx'));
  expect(r.status).toBe(201);
  expect(r.json.title).toBe(`plan-${RUN}`);
  expect(r.json.warnings).toEqual(['An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported.']);

  const md = await ivy.markdown(team, r.json.id);
  expect(md).toContain('# Quarterly plan');
  expect(md).toMatch(/- First goal\n {2}- A detail\n- Second goal/);
  expect(md).toMatch(/\| Plan +\| Price +\|/);
  expect(md).toContain('**Bold**');
  expect(md).toContain('[our site](https://example.com/)');
  expect(md).not.toContain('javascript:');
  const image = /!\[A chart]\(arxtic-file:([0-9a-f-]{36})\)/.exec(md);
  expect(image, 'the image points at a stored file').not.toBeNull();
  const file = await ivy.call('GET', `/workspaces/${team}/files/${image![1]}`);
  expect(file.status).toBe(200);
  expect(file.headers.get('content-type')).toBe('image/png');
});

test('export to Word and back keeps headings, lists, tables, marks, links and images', async () => {
  // Marks, lists and a table from Markdown; an image from the imported sample.
  const markdown = `# Round trip ${RUN}\n\n## Part\n\nSome **bold**, *italic*, <u>under</u>, ~~gone~~ and a [link](https://example.com/x).\n\n- one\n  - nested\n- two\n\n3. three\n4. four\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n`;
  const fromMarkdown = await ivy.createDocument(team, projectId, `Round trip ${RUN}`, markdown);
  const fromWord = (await importFile(ivy, `with-image-${RUN}.docx`, fixture('sample.docx'))).json;

  const md = await ivy.markdown(team, (await reimport(fromMarkdown.id, `round-trip-${RUN}`)).id);
  expect(md).toContain(`# Round trip ${RUN}`);
  expect(md).toContain('## Part');
  for (const piece of ['**bold**', '*italic*', '<u>under</u>', '~~gone~~', '[link](https://example.com/x)']) expect(md).toContain(piece);
  expect(md).toMatch(/- one\n {2}- nested\n- two/);
  expect(md).toMatch(/3\. three\n4\. four/);
  expect(md).toMatch(/\| A +\| B +\|/); // cells are padded to the delimiter row's width

  const withImage = await ivy.markdown(team, (await reimport(fromWord.id, `image-round-trip-${RUN}`)).id);
  expect(withImage).toMatch(/!\[A chart]\(arxtic-file:[0-9a-f-]{36}\)/);
  expect(withImage).toMatch(/\| Plan +\| Price +\|/);
});

/** The document exported as Word (checking the download), then imported again as a new document. */
async function reimport(id: string, name: string): Promise<DocumentDetail> {
  const res = await fetch(`${APP}/api/workspaces/${team}/documents/${id}/export?format=docx`, {
    headers: { Authorization: `Bearer ${await ivy.token()}` },
  });
  expect(res.status).toBe(200);
  expect(res.headers.get('content-type')).toBe(DOCX);
  expect(res.headers.get('content-disposition')).toMatch(/attachment;.*\.docx/);
  expect(res.headers.get('x-content-type-options')).toBe('nosniff');
  const bytes = Buffer.from(await res.arrayBuffer());
  expect(bytes.subarray(0, 2).toString('latin1')).toBe('PK');
  const back = await importFile(ivy, `${name}.docx`, bytes);
  expect(back.status).toBe(201);
  return back.json;
}

test("the editor's menu downloads Word, and imports a Word file as a new document", async () => {
  const doc = await ivy.createDocument(team, projectId, `Menu ${RUN}`, '# Menu\n\nText.');
  await openEditor(page, team, doc.id);

  await page.getByTestId('more-menu').click();
  const download = page.waitForEvent('download');
  await page.getByTestId('export-docx').click();
  const file = await download;
  expect(file.suggestedFilename()).toBe(`Menu ${RUN}.docx`);

  await page.getByTestId('more-menu').click();
  await page.getByTestId('import-docx').click();
  await page.getByTestId('import-docx-input').setInputFiles({ name: 'From menu.docx', mimeType: DOCX, buffer: fixture('sample.docx') });
  await expect(page).not.toHaveURL(new RegExp(`/d/${doc.id}$`));
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror h1')).toHaveText('Quarterly plan');
});

test('attacks and caps answer their statuses and create nothing', async () => {
  const before = (await ivy.get<DocumentDetail[]>(`/workspaces/${team}/documents?projectId=${projectId}`)).length;
  const cases: [string, number, string][] = [
    ['xxe-external-entity.docx', 422, 'invalid-content'],
    ['zip-bomb-ratio.docx', 413, 'too-large-to-convert'],
    ['zip-bomb-entries.docx', 413, 'too-large-to-convert'],
    ['declared-size-lie.docx', 413, 'too-large-to-convert'],
    ['not-word-zip.docx', 415, 'unsupported-file-type'],
    ['corrupt-zip.docx', 422, 'invalid-content'],
  ];
  for (const [name, status, type] of cases) {
    const r = await importFile(ivy, name, fixture(name));
    expect(r.status, name).toBe(status);
    expect((r.json as unknown as { type: string }).type, name).toBe(type);
    expect(r.text, name).not.toMatch(/root:|daemon:/);
  }
  const big = await importFile(ivy, 'big.docx', Buffer.alloc(10 * 1024 * 1024 + 1));
  expect(big.status).toBe(413);
  expect((big.json as unknown as { type: string }).type).toBe('file-too-large');
  expect(await ivy.get<DocumentDetail[]>(`/workspaces/${team}/documents?projectId=${projectId}`)).toHaveLength(before);
});

test('Viewers may export Word but not import', async () => {
  const doc = await ivy.createDocument(team, projectId, `Viewer ${RUN}`, '# For viewers');
  const exported = await vera.call('GET', `/workspaces/${team}/documents/${doc.id}/export?format=docx`);
  expect(exported.status).toBe(200);
  expect((await importFile(vera, 'nope.docx', fixture('sample.docx'))).status).toBe(403);
});
