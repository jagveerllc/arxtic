// The editor with the collab service, as two real people in one team: live editing with carets, images, import and
// export, the editing tools, History, failure handling and the phone layout.
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { PNG, caret, command, editorText, openEditor, pasteImage } from '../../lib/editor.ts';
import { OUT, RUN } from '../../lib/env.ts';
import { signIn, toasts } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

/** The editor shows images from signed URLs (C22): `/api/files/<id>?exp=<unix seconds>&sig=<base64url>&member=true`. */
const SIGNED_IMAGE = /^\/api\/files\/[0-9a-f-]{36}\?exp=\d+&sig=[\w-]+&member=true$/;

const erin = new Api('erin');
const fay = new Api('fay');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await erin.provision();
  await fay.provision();
  team = (await erin.createTeam(`Editors ${RUN}`)).slug;
  await erin.setMember(team, fay, 'member');
  projectId = (await erin.project(team, 'Editor E2E')).id;
});

const newDocument = (markdown: string, title = 'Editor doc') => erin.createDocument(team, projectId, title, markdown);
const lastParagraph = (page: Page) => page.locator('.ProseMirror p').last();

test('two people edit one document and see each other’s changes and carets; a reload keeps it', async ({ browser }) => {
  const doc = await newDocument('# Plan\n\nThe price is $12 per seat.');
  const { page: a } = await signIn(browser, 'erin');
  const { page: b } = await signIn(browser, 'fay');
  await openEditor(a, team, doc.id);
  await openEditor(b, team, doc.id);
  await expect(a.locator('.ProseMirror h1')).toHaveText('Plan');

  // Erin types at the end of the paragraph; Fay sees it.
  const box = (await lastParagraph(a).boundingBox())!;
  await lastParagraph(a).click({ position: { x: box.width - 2, y: 8 } });
  await a.keyboard.type(' Ada was here.');
  await expect.poll(() => editorText(b)).toContain('Ada was here.');
  expect(await caret(a)).toBe('40/40');

  // Fay types at the start; Erin sees it, and Erin's caret stays after her own text.
  await lastParagraph(b).click({ position: { x: 1, y: 8 } });
  await b.keyboard.type('Bo says: ');
  await expect.poll(() => editorText(a)).toContain('Bo says: The price is $12 per seat. Ada was here.');
  expect(await caret(a)).toBe('49/49');

  // Each sees the other's caret, labelled with the name from the collab token, not what the page announced.
  await expect(a.locator('.collaboration-carets__caret:not([hidden])')).toHaveCount(1);
  await expect(a.locator('.collaboration-carets__label')).toHaveText('Fay E2e');
  await expect(b.locator('.collaboration-carets__label')).toHaveText('Erin E2e');
  const announced = await a.evaluate(() => {
    const ext = editorOf().extensionManager.extensions.find((e: { name: string }) => e.name === 'collaborationCaret');
    return ext.options.provider.awareness.getLocalState().user;
  });
  expect(announced).toEqual({ readOnly: false });
  await expect(a.getByTestId('save-status')).toHaveText('Saved');
  await a.screenshot({ path: OUT + 'editor-two-people.png' });

  // Once stored, a reload brings the content back from the server.
  await b.close();
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 20_000 }).toContain('Ada was here.');
  await a.reload();
  await expect(a.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect.poll(() => editorText(a)).toContain('Bo says: The price is $12 per seat. Ada was here.');
  expect((await erin.document(team, doc.id)).lastEditedBy?.name).toMatch(/Erin|Fay/);
});

test('images upload (button, drop, paste) and show for everyone; Markdown and HTML export download', async ({ browser }) => {
  const doc = await newDocument('# Pictures\n\nBelow is a chart.', 'Pictures doc');
  const { page: a } = await signIn(browser, 'erin');
  const { page: b } = await signIn(browser, 'fay');
  await openEditor(a, team, doc.id);
  await openEditor(b, team, doc.id);

  await lastParagraph(a).click();
  await a.getByTestId('image-input').setInputFiles({ name: 'chart.png', mimeType: 'image/png', buffer: PNG });
  const img = a.getByTestId('image-img');
  await expect(img).toHaveAttribute('src', SIGNED_IMAGE, { timeout: 20_000 });
  await expect.poll(() => img.evaluate((el: HTMLImageElement) => el.naturalWidth)).toBe(16);
  await expect(b.getByTestId('image-img')).toHaveAttribute('src', SIGNED_IMAGE, { timeout: 20_000 });

  // Drop a file from outside the browser.
  await a.evaluate((b64) => {
    const bytes = Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));
    const data = new DataTransfer();
    data.items.add(new File([bytes], 'dropped.png', { type: 'image/png' }));
    const target = document.querySelector('.ProseMirror h1')!;
    const rect = target.getBoundingClientRect();
    const init = { dataTransfer: data, bubbles: true, cancelable: true, clientX: rect.left + 5, clientY: rect.top + 5 };
    target.dispatchEvent(new DragEvent('dragover', init));
    target.dispatchEvent(new DragEvent('drop', init));
  }, PNG.toString('base64'));
  await expect(a.getByTestId('image-img')).toHaveCount(2, { timeout: 20_000 });

  // Paste one.
  await a.locator('.ProseMirror h1').click();
  await pasteImage(a, PNG);
  await expect(a.getByTestId('image-img')).toHaveCount(3, { timeout: 20_000 });
  await expect(b.getByTestId('image-img')).toHaveCount(3, { timeout: 20_000 });

  // Markdown export (doc-core, in the browser) links the files.
  await a.getByTestId('more-menu').click();
  const md = a.waitForEvent('download');
  await a.getByTestId('export-markdown').click();
  const mdFile = await md;
  expect(mdFile.suggestedFilename()).toBe('Pictures doc.md');
  const markdown = readFileSync((await mdFile.path())!, 'utf8');
  expect(markdown).toContain('# Pictures');
  expect(markdown.match(/!\[[^\]]*\]\(arxtic-file:[0-9a-f-]{36}\)/g)).toHaveLength(3);

  // HTML export (the API, through the collab service).
  await a.getByTestId('more-menu').click();
  const html = a.waitForEvent('download');
  await a.getByTestId('export-html').click();
  const htmlFile = await html;
  expect(htmlFile.suggestedFilename()).toBe('Pictures doc.html');
  const page = readFileSync((await htmlFile.path())!, 'utf8');
  expect(page).toContain('<title>Pictures doc</title>');
  expect(page).toMatch(/<img[^>]+src="[^"]*files\/[0-9a-f-]{36}/);
});

test('import: inserts into a non-empty document, replaces an empty one, sanitizes, and caps at 2 MiB', async ({ browser }) => {
  const { page } = await signIn(browser, 'erin');
  const doc = await newDocument('Keep me.');
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p').click();
  await page.keyboard.press('End');
  await page.evaluate(() => ((window as unknown as { __xss: number }).__xss = 0));
  const md =
    '# Imported\n\n<script>window.__xss++</script>\n\n<img src=x onerror=window.__xss++>\n\n' +
    '[bad](javascript:window.__xss++) and [good](https://example.com)\n\n' +
    '<!-- live:7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11 -->\n\nInside live\n\n<!-- /live -->\n';
  await page.getByTestId('import-input').setInputFiles({ name: 'in.md', mimeType: 'text/markdown', buffer: Buffer.from(md) });
  await expect.poll(() => editorText(page)).toContain('Imported');
  const after = await page.evaluate(() => {
    const root = document.querySelector('.ProseMirror')!;
    return {
      text: root.textContent ?? '',
      hrefs: [...root.querySelectorAll('a')].map((a) => a.getAttribute('href') ?? ''),
      live: root.querySelectorAll('[data-section-id]').length,
      active: root.querySelectorAll('script, img, iframe').length,
      xss: (window as unknown as { __xss: number }).__xss,
    };
  });
  expect(after.text).toContain('Keep me.');
  expect(after.live, 'an import never brings live sections in').toBe(0);
  expect(after.active).toBe(0);
  expect(after.xss).toBe(0);
  expect(after.hrefs).toContain('https://example.com');
  for (const href of after.hrefs) expect(href).not.toMatch(/javascript/i);

  const empty = await newDocument('');
  await openEditor(page, team, empty.id);
  await page.getByTestId('import-input').setInputFiles({ name: 'in.md', mimeType: 'text/markdown', buffer: Buffer.from('# Only this\n\nBody.') });
  await expect.poll(() => page.locator('.ProseMirror > *').count()).toBe(2);
  await expect(page.locator('.ProseMirror > *').first()).toHaveJSProperty('tagName', 'H1');

  const before = (await toasts(page)).length;
  await page.getByTestId('import-input').setInputFiles({ name: 'big.md', mimeType: 'text/markdown', buffer: Buffer.alloc(2 * 1024 * 1024 + 1, 'a') });
  await expect.poll(async () => (await toasts(page)).slice(before)).toEqual([expect.stringMatching(/too large/)]);
  await expect(page.locator('.ProseMirror > *')).toHaveCount(2);
});

test('editing tools: selection menu, slash menu, mentions, find and replace, and History restore', async ({ browser }) => {
  const { page } = await signIn(browser, 'erin');
  const doc = await newDocument('Alpha beta gamma.', `Tools ${RUN}`);
  await newDocument('Elsewhere.', `Target ${RUN}`);
  await openEditor(page, team, doc.id);

  await page.locator('.ProseMirror p', { hasText: 'Alpha' }).dblclick({ position: { x: 10, y: 8 } });
  await expect(page.getByTestId('selection-menu')).toBeVisible();
  await page.getByTestId('selection-menu').getByRole('button', { name: 'Bold' }).click();
  await expect(page.locator('.ProseMirror p strong')).toHaveText('Alpha');

  await command(page, 'focus', 'end');
  await page.keyboard.press('Enter');
  await page.keyboard.type('/tab');
  await expect(page.getByTestId('slash-menu')).toBeVisible();
  await page.keyboard.press('Enter');
  await expect(page.locator('.ProseMirror table')).toBeVisible();

  // Mention a workspace member and a document.
  await command(page, 'focus', 'end');
  await page.keyboard.type('Ask @Fay');
  await expect(page.getByTestId('mention-menu')).toContainText('Fay E2e');
  await page.keyboard.press('Enter');
  await expect(page.locator('.ProseMirror span[data-mention][data-kind="user"]')).toHaveText('@Fay E2e');
  // The menu offers other documents (never the open one).
  await page.keyboard.type('about @Target');
  await expect(page.getByTestId('mention-menu').getByRole('option').first()).toContainText(`Target ${RUN}`);
  await page.keyboard.press('Enter');
  await expect(page.locator('.ProseMirror span[data-mention][data-kind="document"]').first()).toHaveText(`@Target ${RUN}`);

  await page.getByTestId('open-find').click();
  await page.getByTestId('find-query').fill('gamma');
  await expect(page.getByTestId('find-count')).toHaveText('1 of 1');
  await page.getByTestId('find-replacement').fill('delta');
  await page.getByTestId('replace-all').click();
  await expect.poll(() => editorText(page)).toContain('delta');

  // History: version 1 (Created); name the current state; compare; restore version 1.
  await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-history').click();
  await expect(page.getByTestId('version-1')).toBeVisible();
  await page.getByTestId('name-version').click();
  await page.getByTestId('version-name').fill('Tools named');
  await page.getByTestId('version-name').press('Enter');
  await expect(page.getByTestId('version-list')).toContainText('Tools named', { timeout: 20_000 });
  await page.getByTestId('version-1').click();
  await expect(page.getByTestId('version-diff')).toBeVisible();
  await page.getByTestId('compare-current').click();
  await expect(page.getByTestId('diff-summary')).toContainText(/added|edited/);
  await page.screenshot({ path: OUT + 'editor-history.png' });
  await page.getByTestId('restore-version').click();
  await page.getByTestId('confirm').click();
  await expect.poll(() => editorText(page), { timeout: 20_000 }).toBe('Alpha beta gamma.');
  const versions = await erin.versions(team, doc.id);
  expect(versions.map((v) => v.name)).toContain('Tools named');
  expect(versions.some((v) => v.reason === 'Restored' || v.reason === 'Restore')).toBe(true);
});

test('images: broken ones leave the editor working; each upload error toasts once; object URLs are revoked', async ({ browser }) => {
  const { context, page } = await signIn(browser, 'erin');
  await context.addInitScript(() => {
    const created: string[] = [];
    const revoked: string[] = [];
    const create = URL.createObjectURL.bind(URL);
    const revoke = URL.revokeObjectURL.bind(URL);
    URL.createObjectURL = (o: Blob | MediaSource) => {
      const url = create(o);
      created.push(url);
      return url;
    };
    URL.revokeObjectURL = (url: string) => {
      revoked.push(url);
      revoke(url);
    };
    (window as unknown as { __urls: unknown }).__urls = { created, revoked };
  });
  const doc = await newDocument('Pics.\n\n![missing](arxtic-file:00000000-0000-4000-8000-000000000000)\n\n![bad id](arxtic-file:nope)');
  await openEditor(page, team, doc.id);
  await expect(page.locator('.editor-image-missing')).toHaveCount(2, { timeout: 15_000 });
  await page.locator('.ProseMirror p').first().click();
  await page.keyboard.press('End');
  await page.keyboard.type(' still typing');
  await expect.poll(() => editorText(page)).toContain('Pics. still typing');

  await page.getByTestId('image-input').setInputFiles({ name: 'ok.png', mimeType: 'image/png', buffer: PNG });
  await expect(page.getByTestId('image-img')).toHaveCount(1, { timeout: 20_000 });
  const t0 = (await toasts(page)).length;
  await page.getByTestId('image-input').setInputFiles({ name: 'fake.png', mimeType: 'image/png', buffer: Buffer.from('not a png at all') });
  await expect.poll(async () => (await toasts(page)).length).toBe(t0 + 1);
  const big = Buffer.concat([PNG, Buffer.alloc(11 * 1024 * 1024)]);
  await page.getByTestId('image-input').setInputFiles({ name: 'big.png', mimeType: 'image/png', buffer: big });
  await expect.poll(async () => (await toasts(page)).length, { timeout: 20_000 }).toBe(t0 + 2);
  await page.waitForTimeout(1000);
  expect(await toasts(page), 'no second toast for the same error').toHaveLength(t0 + 2);
  await expect(page.locator('.image-upload-placeholder')).toHaveCount(0);

  // Leaving through the app revokes every image URL.
  await page.locator('.editor-crumbs a').first().click();
  await expect(page.locator('.ProseMirror')).toHaveCount(0);
  await expect
    .poll(() =>
      page.evaluate(() => {
        const { created, revoked } = (window as unknown as { __urls: { created: string[]; revoked: string[] } }).__urls;
        return created.filter((u) => !revoked.includes(u));
      })
    )
    .toEqual([]);
});

test('keyboard: Alt+F10 reaches the toolbar with one tab stop; menus and the link popover keep focus', async ({ browser }) => {
  const { page } = await signIn(browser, 'erin');
  const doc = await newDocument('Keys.');
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p').click();
  await page.keyboard.press('Alt+F10');
  expect(await page.evaluate(() => !!document.activeElement?.closest('[role="toolbar"]'))).toBe(true);
  await expect(page.locator('[data-testid="editor-toolbar"] [data-toolbar-item][tabindex="0"]')).toHaveCount(1);
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('Tab');
  expect(await page.evaluate(() => !!document.activeElement?.closest('[role="toolbar"]'))).toBe(false);

  await page.getByTestId('more-menu').focus();
  await page.keyboard.press('Enter');
  await expect.poll(() => page.evaluate(() => document.activeElement?.getAttribute('role'))).toBe('menuitem');
  await page.keyboard.press('Escape');
  await expect.poll(() => page.evaluate(() => document.activeElement?.getAttribute('data-testid'))).toBe('more-menu');

  await page.locator('.ProseMirror p').click();
  await page.keyboard.press('ControlOrMeta+k');
  await expect(page.getByTestId('link-editor')).toBeVisible();
  expect(await page.evaluate(() => document.activeElement?.id)).toBe('link-href');
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('link-editor')).toHaveCount(0);

  await page.locator('.ProseMirror p').click();
  await page.keyboard.press('End');
  await page.keyboard.press('Enter');
  await page.keyboard.type('/');
  await expect(page.getByTestId('slash-menu')).toBeVisible();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.ProseMirror')).toHaveAttribute('aria-activedescendant', /suggestion-menu-\d+-1/);
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('slash-menu')).toHaveCount(0);
  await expect(page.locator('.ProseMirror')).not.toHaveAttribute('aria-activedescendant', /./);
});

test('phones: the editor and its History panel fit a 390 px screen', async ({ browser }) => {
  const doc = await newDocument('# Phone\n\nA long line of text that should wrap on a narrow screen without scrolling sideways at all.');
  const { page } = await signIn(browser, 'erin', { context: { viewport: { width: 390, height: 844 }, hasTouch: true } });
  await openEditor(page, team, doc.id);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  await page.screenshot({ path: OUT + 'editor-phone.png' });
  await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-history').click();
  await expect(page.getByTestId('panel-history')).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  await page.screenshot({ path: OUT + 'editor-phone-panel.png' });
});

test('desktop screenshot of a rich document', async ({ browser }) => {
  const doc = await newDocument(
    '# Competitor brief\n\nAcme sells **three** plans. See [pricing](https://example.com).\n\n> [!TIP]\n> Check the annual discount.\n\n' +
      '- Starter: $12\n- Team: $30\n\n```ts\nconst seats = 5;\n```\n\n| Plan | Price |\n| --- | --- |\n| Starter | $12 |\n\n```mermaid\nflowchart LR\n  A --> B\n```'
  );
  const { page } = await signIn(browser, 'erin');
  await openEditor(page, team, doc.id);
  await expect(page.locator('.editor-mermaid-diagram[data-rendered="true"]')).toHaveCount(1, { timeout: 30_000 });
  await page.getByTestId('toggle-outline').click();
  await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-history').click();
  await page.screenshot({ path: OUT + 'editor-desktop.png' });
});
