// Documents around the editor (CONTRACTS C12): a project's documents (blank, imported Markdown, renamed),
// its sources, the trash, search, versions, files, import and export, and that nothing reaches another workspace.
import { expect, test, type Page } from '@playwright/test';
import { Api, fileForm, type DocumentDetail, type FileRef, type Version } from '../../lib/api.ts';
import { PNG, editorText, openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const ivy = new Api('ivy');
const outsider = new Api('jack');
let slug = '';
let projectId = '';
let page: Page;

test.beforeAll(async ({ browser }) => {
  await ivy.provision();
  await outsider.provision();
  slug = (await ivy.personal()).slug;
  projectId = (await ivy.project(slug, 'Documents E2E')).id;
  ({ page } = await signIn(browser, 'ivy', { path: `/w/${slug}/projects/${projectId}` }));
});

test('a blank document opens in the editor; its title is edited there and listed in the project', async () => {
  await page.goto(`${APP}/w/${slug}/projects/${projectId}`);
  await page.getByTestId('new-document').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  const id = page.url().split('/d/')[1]!;
  const title = `Blank ${RUN}`;
  await page.locator('textarea#document-title').fill(title);
  await page.locator('textarea#document-title').press('Enter');
  await expect.poll(async () => (await ivy.document(slug, id)).title).toBe(title);

  await page.goto(`${APP}/w/${slug}/projects/${projectId}`);
  await expect(page.getByTestId('document-row').filter({ hasText: title })).toHaveCount(1);
});

test('Import Markdown on the project page creates a document with the content', async () => {
  await page.goto(`${APP}/w/${slug}/projects/${projectId}`);
  await page.getByTestId('import-markdown').click();
  await page.getByTestId('document-title-input').fill(`Imported ${RUN}`);
  await page.getByTestId('document-markdown').fill('# Release notes\n\n- Faster sync\n- **Bold** claims\n\n| a | b |\n| - | - |\n| 1 | 2 |');
  await page.getByTestId('create-document-submit').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror h1')).toHaveText('Release notes');
  await expect(page.locator('.ProseMirror li')).toHaveCount(2);
  await expect(page.locator('.ProseMirror table td').first()).toHaveText('1');
  await page.screenshot({ path: OUT + 'documents-imported.png' });
});

test('import and export through the API: a Markdown file in, Markdown and an HTML page out', async () => {
  const markdown = `# Field guide ${RUN}\n\nThe *fox* is quick.\n\n1. One\n2. Two\n`;
  const r = await ivy.call<DocumentDetail>(
    'POST',
    `/workspaces/${slug}/documents/import`,
    fileForm({ name: `field-guide-${RUN}.md`, type: 'text/markdown', body: markdown }, { projectId })
  );
  expect(r.status).toBe(201);
  expect(r.headers.get('location')).toContain(r.json.id);
  expect(r.json.title).toBe(`field-guide-${RUN}`);

  const md = await ivy.markdown(slug, r.json.id);
  expect(md).toContain(`# Field guide ${RUN}`);
  expect(md).toContain('*fox*');
  expect(md).toMatch(/1\. One\n2\. Two/);

  const html = await ivy.call('GET', `/workspaces/${slug}/documents/${r.json.id}/export?format=html`);
  expect(html.status).toBe(200);
  expect(html.headers.get('content-type')).toContain('text/html');
  expect(html.text).toContain(`<title>field-guide-${RUN}</title>`);
  expect(html.text).toContain('<em>fox</em>');

  const invalid = await ivy.call('POST', `/workspaces/${slug}/documents/import`, fileForm({ name: 'bad.md', type: 'text/markdown', body: Buffer.from([0xff, 0xfe, 0x00]) }, { projectId }));
  expect(invalid.status).toBe(422);
});

test('sources: a note added on the project shows in the Sources library', async () => {
  const name = `Pricing note ${RUN}`;
  await page.goto(`${APP}/w/${slug}/projects/${projectId}?tab=sources`);
  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Manual').click();
  await page.locator('#source-field-1').fill(name);
  await page.locator('#source-field-2').fill('Starter costs $15 per month.');
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: name })).toHaveCount(1);

  await page.goto(`${APP}/w/${slug}/sources`);
  await expect(page.getByTestId('library-row').filter({ hasText: name })).toHaveCount(1);
});

test('the trash: move a document there, it leaves the project and search, opens read-only, and comes back', async () => {
  const title = `Trashable ${RUN}`;
  const doc = await ivy.createDocument(slug, projectId, title, `Findable trashword${RUN} here.`);
  await page.goto(`${APP}/w/${slug}/projects/${projectId}`);
  const row = page.getByTestId('document-row').filter({ hasText: title });
  await row.getByTestId('trash-document').click();
  await page.getByTestId('confirm').click();
  await expect(row).toHaveCount(0);

  await page.goto(`${APP}/w/${slug}/trash`);
  const trashed = page.getByTestId('document-row').filter({ hasText: title });
  await expect(trashed).toContainText('Deleted');
  expect(await ivy.search(slug, `trashword${RUN}`)).toEqual([]);
  expect((await ivy.document(slug, doc.id)).access).toBe('View');
  expect((await ivy.call('PUT', `/workspaces/${slug}/documents/${doc.id}`, { title: 'x' })).status).toBe(409);

  await openEditor(page, slug, doc.id);
  await expect(page.locator('.badge-warning', { hasText: 'In the trash' })).toBeVisible();
  await expect(page.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'false');
  await expect(page.getByTestId('editor-toolbar')).toHaveCount(0);

  await page.goto(`${APP}/w/${slug}/trash`);
  await page.getByTestId('document-row').filter({ hasText: title }).getByTestId('restore').click();
  await expect(page.getByTestId('document-row').filter({ hasText: title })).toHaveCount(0);
  await expect.poll(async () => (await ivy.search(slug, `trashword${RUN}`)).length).toBe(1);
  expect((await ivy.document(slug, doc.id)).access).toBe('Edit');
});

test('the trash: Delete for good removes a trashed document; only trashed documents can be', async () => {
  const doc = await ivy.createDocument(slug, projectId, `Doomed ${RUN}`, 'Bye.');
  expect((await ivy.call('DELETE', `/workspaces/${slug}/documents/${doc.id}?permanent=true`)).status).toBe(409);
  expect((await ivy.call('DELETE', `/workspaces/${slug}/documents/${doc.id}`)).status).toBe(204);
  await page.goto(`${APP}/w/${slug}/trash`);
  await page.getByTestId('document-row').filter({ hasText: `Doomed ${RUN}` }).getByTestId('delete-forever').click();
  await page.getByTestId('confirm').click();
  await expect(page.getByTestId('document-row').filter({ hasText: `Doomed ${RUN}` })).toHaveCount(0);
  expect((await ivy.call('GET', `/workspaces/${slug}/documents/${doc.id}`)).status).toBe(404);
});

test('search: every word must match, the last as a prefix; snippets mark the words and carry no markup', async () => {
  const word = `quokka${RUN}`;
  await ivy.createDocument(slug, projectId, `Marsupials ${RUN}`, `# Field notes\n\nThe ${word} smiles. \`<img src=x onerror=window.__xss=1>\` is code.`);
  // A near miss: the word with its last letter changed (to y when it ends in x, so it never equals the word).
  const nearMiss = `${word.slice(0, -1)}${word.endsWith('x') ? 'y' : 'x'}`;
  await ivy.createDocument(slug, projectId, `Other ${RUN}`, `Nothing about ${nearMiss} here.`);

  const hits = await ivy.search(slug, `${word} smil`);
  expect(hits.map((h) => h.title)).toEqual([`Marsupials ${RUN}`]);
  expect(hits[0]!.snippetHtml).toContain(`<mark>${word}</mark>`);
  expect(hits[0]!.snippetHtml.replace(/<\/?mark>/g, '')).not.toMatch(/</);

  // `<` and `>` are spaces to the search (the stored vector and the headline alike), so the code span's words are
  // found and shown, as plain text: never as markup.
  expect(hits[0]!.snippetHtml).toContain('img src=x onerror');
  expect(hits[0]!.snippetHtml).not.toContain('<img');
  // Operators stay inert.
  expect((await ivy.call('GET', `/workspaces/${slug}/search?q=${encodeURIComponent("' | ! & :*")}`)).status).toBe(200);

  await page.evaluate(() => ((window as unknown as { __xss: number }).__xss = 0));
  await page.goto(`${APP}/w/${slug}/search`);
  await page.getByTestId('search-input').fill(word);
  const hit = page.getByTestId('search-hit');
  await expect(hit).toHaveCount(1);
  await expect(hit).toContainText(`Marsupials ${RUN}`);
  await expect(hit.getByTestId('search-snippet').locator('mark').first()).toBeVisible();
  await expect(hit.locator('img')).toHaveCount(0);
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss ?? 0)).toBe(0);
  await page.screenshot({ path: OUT + 'documents-search.png' });

  await hit.locator('a').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  await expect(page.locator('.ProseMirror')).toContainText(word);
  // The code span is shown as text, never as an element.
  await expect(page.locator('.ProseMirror code')).toHaveText('<img src=x onerror=window.__xss=1>');
  await expect(page.locator('.ProseMirror img')).toHaveCount(0);
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss ?? 0)).toBe(0);
});

test('search forgives a typo, says so, and can be narrowed to a person and a time', async () => {
  const title = `Offsite plans ${RUN}`;
  await ivy.createDocument(slug, projectId, title, 'Everyone brings a kayak and a waterproof jacket.');
  await expect.poll(async () => (await ivy.search(slug, 'waterproof kayak')).map((h) => h.title)).toContain(title);

  await page.goto(`${APP}/w/${slug}/search`);
  await page.getByTestId('search-input').fill('waterprof kayak');
  await expect(page.getByTestId('search-corrected')).toHaveText(
    'Nothing matches “waterprof kayak”. These match “waterproof kayak”.',
  );
  const hit = page.getByTestId('search-hit').filter({ hasText: title });
  await expect(hit).toBeVisible();

  await page.getByTestId('search-person').selectOption({ label: 'Ivy E2e' });
  await page.getByTestId('search-since').selectOption('week');
  await expect(page).toHaveURL(/by=[0-9a-f-]{36}&since=week/);
  await expect(hit).toBeVisible();
  await page.getByTestId('search-waiting').check();
  await expect(page.getByTestId('search-empty')).toBeVisible();
  await page.getByTestId('search-widen').click();
  await expect(hit).toBeVisible();
});

test('search finds words written inside <…>, in text and in code, the query read as the vector is', async () => {
  const tag = `zebra${RUN}`;
  // In text, doc-core writes `<` escaped; in a code span it stays as typed. Both were once dropped as tags.
  await ivy.createDocument(slug, projectId, `Angles ${RUN}`, `Press <kbd>${tag}</kbd> to save.\n\nThen \`<okapi${RUN} id=1>\` in code.`);
  const titles = async (q: string) => (await ivy.search(slug, q)).map((h) => h.title);
  for (const q of [tag, `<kbd>${tag}`, `okapi${RUN}`, `<okapi${RUN}`, `kbd ${tag}`]) {
    await expect.poll(() => titles(q), { message: q }).toEqual([`Angles ${RUN}`]);
  }
  const [hit] = await ivy.search(slug, tag);
  expect(hit!.snippetHtml).toContain(`<mark>${tag}</mark>`);
  expect(hit!.snippetHtml.replace(/<\/?mark>/g, '')).not.toMatch(/[<>]/);
});

test('versions: version 1 is Created; a named version; restoring version 1 brings its content back', async () => {
  const doc = await ivy.createDocument(slug, projectId, `Versioned ${RUN}`, 'First draft.');
  const [first] = await ivy.versions(slug, doc.id);
  expect(first).toMatchObject({ number: 1, reason: 'Created' });

  await openEditor(page, slug, doc.id);
  await page.locator('.ProseMirror p').click();
  await page.keyboard.press('End');
  await page.keyboard.type(' Second thoughts.');
  await expect.poll(() => ivy.markdown(slug, doc.id), { timeout: 20_000 }).toContain('Second thoughts.');

  const named = await ivy.call<Version>('POST', `/workspaces/${slug}/documents/${doc.id}/versions`, { name: 'Before restore' });
  expect(named.status).toBe(201);
  expect(named.json).toMatchObject({ reason: 'Named', name: 'Before restore' });
  const content = await ivy.get<{ version: Version; markdown: string }>(`/workspaces/${slug}/documents/${doc.id}/versions/${named.json.id}`);
  expect(content.markdown).toContain('Second thoughts.');

  const restored = await ivy.post<Version>(`/workspaces/${slug}/documents/${doc.id}/versions/${first!.id}/restore`);
  expect(restored.number).toBeGreaterThan(named.json.number);
  await expect.poll(() => editorText(page), { timeout: 20_000 }).toBe('First draft.');
  expect(await ivy.markdown(slug, doc.id)).not.toContain('Second thoughts.');
});

test('files: images are served inline and safely, other types refused or downloaded', async () => {
  const doc = await ivy.createDocument(slug, projectId, `Files ${RUN}`, 'Pictures.');
  const png = await ivy.call<FileRef>('POST', `/workspaces/${slug}/files`, fileForm({ name: 'chart', type: 'image/png', body: PNG }, { documentId: doc.id }));
  expect(png.status).toBe(201);
  expect(png.json).toMatchObject({ name: 'chart.png', contentType: 'image/png', size: PNG.length });

  const bytes = await ivy.call('GET', `/workspaces/${slug}/files/${png.json.id}`);
  expect(bytes.status).toBe(200);
  expect(bytes.headers.get('x-content-type-options')).toBe('nosniff');
  expect(bytes.headers.get('content-security-policy')).toContain("default-src 'none'");
  expect(bytes.headers.get('content-disposition') ?? 'inline').toMatch(/^inline/);

  const svg = await ivy.call('POST', `/workspaces/${slug}/files`, fileForm({ name: 'x.svg', type: 'image/svg+xml', body: '<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"/>' }));
  expect(svg.status).toBe(415);
  const html = await ivy.call('POST', `/workspaces/${slug}/files`, fileForm({ name: 'page.html', type: 'text/html', body: '<script>alert(1)</script>' }));
  expect(html.status).toBe(415);
  const disguised = await ivy.call('POST', `/workspaces/${slug}/files`, fileForm({ name: 'fake.png', type: 'image/png', body: 'not a png at all' }));
  expect(disguised.status).toBe(415);

  // Text keeps a text extension and downloads as an attachment.
  const text = await ivy.call<FileRef>('POST', `/workspaces/${slug}/files`, fileForm({ name: 'run.bat', type: 'text/plain', body: 'echo notes' }));
  expect(text.status).toBe(201);
  expect(text.json).toMatchObject({ name: 'run.bat.txt', contentType: 'text/plain' });
  const download = await ivy.call('GET', `/workspaces/${slug}/files/${text.json.id}`);
  expect(download.headers.get('content-disposition')).toMatch(/^attachment/);
  expect(download.headers.get('x-content-type-options')).toBe('nosniff');
});

test('another workspace sees none of it: documents, exports, tokens, versions, files and search are 404', async () => {
  const doc = await ivy.createDocument(slug, projectId, `Private ${RUN}`, 'Secret plans.');
  const file = await ivy.post<FileRef>(`/workspaces/${slug}/files`, fileForm({ name: 'p.png', type: 'image/png', body: PNG }, { documentId: doc.id }));
  const theirs = (await outsider.personal()).slug;
  for (const [method, path] of [
    ['GET', `/workspaces/${slug}/documents/${doc.id}`],
    ['GET', `/workspaces/${slug}/documents/${doc.id}/export?format=md`],
    ['POST', `/workspaces/${slug}/documents/${doc.id}/collab-token`],
    ['GET', `/workspaces/${slug}/documents/${doc.id}/versions`],
    ['GET', `/workspaces/${slug}/files/${file.id}`],
    ['GET', `/workspaces/${slug}/search?q=Secret`],
    ['GET', `/workspaces/${theirs}/documents/${doc.id}`],
    ['GET', `/workspaces/${theirs}/files/${file.id}`],
  ] as const) {
    const r = await outsider.call(method, path);
    expect(r.status, `${method} ${path}`).toBe(404);
    expect(r.text).not.toContain('Secret plans');
  }
});
