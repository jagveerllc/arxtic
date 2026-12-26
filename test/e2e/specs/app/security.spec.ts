// Security probes through the real stack, under nginx's production Content-Security-Policy: XSS through paste,
// Mermaid, a malicious collaborator's Yjs writes and the link popover; no CSP violations in normal use; and only
// exactly /collab is proxied (the collab internal API is never reachable).
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { PNG, editorText, openEditor, pasteHtml } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

/** The editor shows images from signed URLs (C22): `/api/files/<id>?exp=<unix seconds>&sig=<base64url>&member=true`. */
const SIGNED_IMAGE = /^\/api\/files\/[0-9a-f-]{36}\?exp=\d+&sig=[\w-]+&member=true$/;

const max = new Api('max');
const ned = new Api('ned');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await max.provision();
  await ned.provision();
  team = (await max.createTeam(`Security ${RUN}`)).slug;
  await max.setMember(team, ned, 'member');
  projectId = (await max.project(team, 'Security E2E')).id;
});

/** Counts script execution (window.__xss) and dialogs on a page. */
async function watchXss(page: Page): Promise<string[]> {
  await page.context().addInitScript(() => ((window as unknown as { __xss: number }).__xss = 0));
  await page.evaluate(() => ((window as unknown as { __xss: number }).__xss = 0));
  const dialogs: string[] = [];
  page.on('dialog', (d) => {
    dialogs.push(d.message());
    void d.dismiss();
  });
  return dialogs;
}
const xss = (page: Page) => page.evaluate(() => (window as unknown as { __xss: number }).__xss);

test('pasted HTML with scripts, handlers and javascript: links does nothing, and nothing unsafe is stored', async ({ browser }) => {
  const doc = await max.createDocument(team, projectId, 'Paste', 'Start.');
  const { page } = await signIn(browser, 'max');
  const dialogs = await watchXss(page);
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p').first().click();
  await pasteHtml(
    page,
    `<p>Hi <a href="javascript:window.__xss++">js1</a> <a href="JaVaScRiPt:window.__xss++">js2</a> ` +
      `<a href=" javascript:window.__xss++">js3</a> <a href="java&#x09;script:window.__xss++">js4</a> ` +
      `<a href="data:text/html,<script>parent.__xss++</script>">data</a> <a href="vbscript:x">vb</a> ` +
      `<img src=x onerror="window.__xss++"> <img data-file-id="x" src=x onerror="window.__xss++" alt="a"> ` +
      `<svg onload="window.__xss++"></svg><script>window.__xss++</script><iframe src="javascript:parent.__xss++"></iframe>` +
      `<span onmouseover="window.__xss++" style="background:url(javascript:window.__xss++)">hover</span> ` +
      `<a href="https://ok.example/">ok</a> <a href="#heading">frag</a></p>` +
      `<details open ontoggle="window.__xss++"><summary onclick="window.__xss++">s</summary>x</details>` +
      `<span data-mention-id="x" data-kind="user" data-label="&lt;img src=x onerror=window.__xss++&gt;">@m</span>`
  );
  await expect.poll(() => editorText(page)).toContain('hover');
  await page.locator('.ProseMirror span', { hasText: 'hover' }).first().hover({ timeout: 2000 }).catch(() => undefined);
  for (const link of await page.locator('.ProseMirror a').all()) await link.click({ modifiers: ['ControlOrMeta'], timeout: 2000 }).catch(() => undefined);
  const result = await page.evaluate(() => {
    const root = document.querySelector('.ProseMirror')!;
    return {
      hrefs: [...root.querySelectorAll('a')].map((a) => a.getAttribute('href') ?? ''),
      active: root.querySelectorAll('script, iframe, svg, object, embed').length,
      handlers: [...root.querySelectorAll('*')].flatMap((el) => [...el.attributes].filter((a) => a.name.startsWith('on')).map((a) => `${el.tagName}.${a.name}`)),
    };
  });
  expect(await xss(page)).toBe(0);
  expect(dialogs).toEqual([]);
  expect(result.active).toBe(0);
  expect(result.handlers).toEqual([]);
  for (const href of result.hrefs) expect(href).toMatch(/^(https?:|mailto:|#|arxtic-|$)/);
  // Stored and exported, only inert text is left: no script URLs and no raw tags (a hostile mention label stays
  // escaped text).
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 20_000 }).toContain('hover');
  const stored = storedMarkdown(doc.id);
  expect(stored).not.toMatch(/javascript:|vbscript:|data:text/i);
  expect(stored).not.toMatch(/<(img|script|iframe|svg|details\s+[^>]*on)\b/i);
  const html = await max.call('GET', `/workspaces/${team}/documents/${doc.id}/export?format=html`);
  const exported = await page.evaluate((source) => {
    const parsed = new DOMParser().parseFromString(source, 'text/html');
    const all = [...parsed.querySelectorAll('*')];
    return {
      active: parsed.querySelectorAll('script, iframe, svg, object, embed').length,
      handlers: all.flatMap((el) => [...el.attributes].filter((a) => /^on/i.test(a.name)).map((a) => `${el.tagName}.${a.name}`)),
      urls: all.flatMap((el) => ['href', 'src'].map((n) => el.getAttribute(n) ?? '')).filter((u) => /^\s*(javascript|vbscript|data):/i.test(u)),
    };
  }, html.text);
  expect(exported).toEqual({ active: 0, handlers: [], urls: [] });
});

test('Mermaid sources with HTML, click handlers, javascript: links and an init directive do nothing', async ({ browser }) => {
  const sources = [
    'flowchart LR\n  A["<img src=x onerror=window.__xss++>"] --> B["<script>window.__xss++</script>"]\n  click A call window.__xss++()\n  click B href "javascript:window.__xss++"',
    '%%{init: {"securityLevel": "loose", "htmlLabels": true}}%%\nflowchart LR\n  A["<b onmouseover=window.__xss++>x</b>"] --> C\n  click A callback "window.__xss++"\n  click C href "javascript:window.__xss++"',
    'sequenceDiagram\n  Alice->>Bob: <img src=x onerror=window.__xss++>\n  link Alice: x @ javascript:window.__xss++',
    'flowchart LR\n  A["<a href=\'javascript:window.__xss++\'>a</a>"]',
  ];
  const doc = await max.createDocument(team, projectId, 'Diagrams', `Diagrams\n\n${sources.map((s) => '```mermaid\n' + s + '\n```').join('\n\n')}`);
  const { page } = await signIn(browser, 'max');
  const dialogs = await watchXss(page);
  await openEditor(page, team, doc.id);
  // Every source must render (all four do with securityLevel 'strict'): a diagram that failed to parse would leave
  // the href and handler checks below with nothing to look at.
  await expect(page.locator('[data-testid="mermaid"] .editor-mermaid-diagram[data-rendered="true"]')).toHaveCount(4, { timeout: 30_000 });
  await expect(page.locator('[data-testid="mermaid"] .editor-mermaid-diagram[data-rendered="error"]')).toHaveCount(0);
  for (const node of await page.locator('.editor-mermaid-diagram svg g.node, .editor-mermaid-diagram svg a, .editor-mermaid-diagram svg text').all()) {
    await node.hover({ force: true, timeout: 1000 }).catch(() => undefined);
    await node.click({ force: true, timeout: 1000 }).catch(() => undefined);
  }
  const result = await page.evaluate(() => {
    const diagrams = [...document.querySelectorAll('.editor-mermaid-diagram')];
    return {
      handlers: diagrams.flatMap((d) => [...d.querySelectorAll('*')].flatMap((el) => [...el.attributes].filter((a) => /^on/i.test(a.name)).map((a) => a.name))),
      jsHrefs: diagrams.flatMap((d) =>
        [...d.querySelectorAll('a, [href]')].map((a) => a.getAttribute('href') ?? a.getAttribute('xlink:href') ?? '').filter((h) => /javascript/i.test(h))
      ),
    };
  });
  expect(await xss(page)).toBe(0);
  expect(dialogs).toEqual([]);
  expect(result.handlers).toEqual([]);
  expect(result.jsHrefs).toEqual([]);
});

test('a Mermaid click callback to a real function never runs: the diagram renders, and clicking calls nothing', async ({ browser }) => {
  // Two layers keep Mermaid click callbacks from running: securityLevel 'strict', and the editor inserting the SVG
  // without Mermaid's bindFunctions. A probe the page can resolve (`__probe`) makes a callback that ran visible.
  // Mermaid sanitizes labels with DOMPurify in every mode, but in 'loose' it skips URL formatting and the final pass
  // over the SVG, which the href and handler checks above would catch; this one guards the second layer. Checked
  // against Mermaid 11.17.2 and 12.4.1 in a blank page: the probe fires only with 'loose' and bindFunctions both (2
  // calls), never with either layer in place.
  const doc = await max.createDocument(
    team,
    projectId,
    'Callbacks',
    'Callbacks\n\n```mermaid\nflowchart LR\n  A["Click me"] --> B["Then me"]\n  click A call __probe()\n  click B __probe\n```'
  );
  const { context, page } = await signIn(browser, 'max');
  await context.addInitScript(() => {
    const w = window as unknown as { __xss: number; __probe: () => void };
    w.__xss = 0;
    w.__probe = () => {
      w.__xss++;
    };
  });
  await openEditor(page, team, doc.id);
  const diagram = page.locator('[data-testid="mermaid"] .editor-mermaid-diagram');
  await expect(diagram).toHaveAttribute('data-rendered', 'true', { timeout: 30_000 });
  for (const label of ['Click me', 'Then me']) await diagram.locator('g.node', { hasText: label }).click({ force: true });
  await page.waitForTimeout(500);
  expect(await xss(page)).toBe(0);
  // The probe itself works, so a callback that ran would have counted.
  await page.evaluate(() => (window as unknown as { __probe: () => void }).__probe());
  expect(await xss(page)).toBe(1);
});

test('a malicious collaborator writes a javascript: link, an HTML mention label and alt text through Yjs: nothing runs', async ({ browser }) => {
  const doc = await max.createDocument(team, projectId, 'Hostile peer', 'Click this word please.\n\n![pic](arxtic-file:00000000-0000-4000-8000-000000000000)');
  const { page: attacker } = await signIn(browser, 'ned');
  const { page: victim } = await signIn(browser, 'max');
  const dialogs = await watchXss(victim);
  await openEditor(attacker, team, doc.id);
  await openEditor(victim, team, doc.id);
  await attacker.evaluate(() => {
    const editor = editorOf();
    const { state } = editor;
    let from = -1;
    state.doc.descendants((n: { isText: boolean; text?: string }, pos: number) => {
      if (from === -1 && n.isText && n.text!.includes('word')) from = pos + n.text!.indexOf('word');
    });
    const tr = state.tr.addMark(from, from + 4, state.schema.marks.link.create({ href: 'javascript:window.__xss++' }));
    tr.insert(1, state.schema.nodes.mention.create({ kind: 'user', id: '00000000-0000-4000-8000-000000000001', label: '<img src=x onerror=window.__xss++>' }));
    editor.view.dispatch(tr);
    let imgPos = -1;
    editor.state.doc.descendants((n: { type: { name: string } }, pos: number) => {
      if (n.type.name === 'image') imgPos = pos;
    });
    editor.view.dispatch(editor.state.tr.setNodeMarkup(imgPos, undefined, { ...editor.state.doc.nodeAt(imgPos).attrs, alt: '"><img src=x onerror=window.__xss++>' }));
  });
  await expect.poll(() => editorText(victim)).toContain('<img src=x onerror');
  const seen = await victim.evaluate(() => {
    const root = document.querySelector('.ProseMirror')!;
    return {
      hrefs: [...root.querySelectorAll('a')].map((x) => x.getAttribute('href') ?? ''),
      imgs: [...root.querySelectorAll('img')].map((i) => i.getAttribute('src') ?? ''),
    };
  });
  for (const href of seen.hrefs) expect(href).not.toMatch(/javascript/i);
  for (const src of seen.imgs) expect(src).not.toBe('x');
  const link = victim.locator('.ProseMirror a').first();
  if (await link.count()) {
    await link.click();
    await expect(victim.getByTestId('link-menu').locator('a')).toHaveCount(0);
    await link.click({ modifiers: ['ControlOrMeta'] });
  }
  await victim.waitForTimeout(500);
  expect(await xss(victim)).toBe(0);
  expect(dialogs).toEqual([]);
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 20_000 }).toContain('please');
  expect(storedMarkdown(doc.id)).not.toMatch(/\]\(javascript:/i);
});

test('the link popover refuses javascript:, data: and vbscript: hrefs, and completes a bare domain', async ({ browser }) => {
  const doc = await max.createDocument(team, projectId, 'Links', 'Link me.');
  const { page } = await signIn(browser, 'max');
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p').dblclick({ position: { x: 5, y: 8 } });
  await page.keyboard.press('ControlOrMeta+k');
  await expect(page.getByTestId('link-editor')).toBeVisible();
  for (const bad of ['javascript:alert(1)', 'JAVASCRIPT:alert(1)', 'data:text/html,x', '  javascript:alert(1)', 'vbscript:x']) {
    await page.getByTestId('link-href').fill(bad);
    await page.getByTestId('link-apply').click();
    await expect(page.getByTestId('link-editor')).toBeVisible();
    await expect(page.locator('.ProseMirror a')).toHaveCount(0);
  }
  await page.getByTestId('link-href').fill('example.com/x');
  await page.getByTestId('link-apply').click();
  await expect(page.locator('.ProseMirror a')).toHaveAttribute('href', 'https://example.com/x');
});

test('the production CSP: Mermaid, code highlighting, images and collab work without a violation', async ({ browser }) => {
  const csp = (await fetch(`${APP}/`)).headers.get('content-security-policy') ?? '';
  expect(csp).toContain("script-src 'self'");
  expect(csp).not.toMatch(/script-src[^;]*'unsafe-(inline|eval)'/);
  const doc = await max.createDocument(
    team,
    projectId,
    'CSP',
    '# CSP\n\n```mermaid\nsequenceDiagram\n  A->>B: hi\n```\n\n```mermaid\nflowchart LR\n  A --> B\n```\n\n```ts\nconst x: number = 1;\n```'
  );
  const { context, page } = await signIn(browser, 'max');
  await context.addInitScript(() => {
    const w = window as unknown as { __csp: string[] };
    w.__csp = [];
    document.addEventListener('securitypolicyviolation', (e) => w.__csp.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  await openEditor(page, team, doc.id);
  await expect(page.locator('.editor-mermaid-diagram[data-rendered="true"]')).toHaveCount(2, { timeout: 30_000 });
  await expect(page.locator('.ProseMirror pre .hljs-keyword').first()).toBeVisible();
  await page.locator('.ProseMirror h1').click();
  await page.getByTestId('image-input').setInputFiles({ name: 'ok.png', mimeType: 'image/png', buffer: PNG });
  await expect(page.getByTestId('image-img')).toHaveAttribute('src', SIGNED_IMAGE, { timeout: 20_000 });
  await page.waitForTimeout(1000);
  expect(await page.evaluate(() => (window as unknown as { __csp: string[] }).__csp)).toEqual([]);
});

test('only exactly /collab is proxied: the internal API is never reachable through nginx', async ({ browser }) => {
  for (const path of ['/internal/import', '/internal/documents', '/collab/internal/import']) {
    const res = await fetch(APP + path);
    expect(res.status, path).toBe(200);
    expect(await res.text(), path).toContain('<app-root');
  }
  for (const path of ['/internal/import%2F..%2F..%2Fcollab', '/internal/documents%2F..%2F..%2Fcollab', '/x/..%2Fcollab']) {
    for (const method of ['GET', 'POST']) {
      const res = await fetch(APP + path, {
        method,
        headers: { 'Content-Type': 'application/json', Authorization: 'Bearer guess' },
        body: method === 'POST' ? JSON.stringify({ format: 'md', content: 'x' }) : undefined,
      });
      const text = await res.text();
      expect(res.status, `${method} ${path}`).not.toBe(401);
      expect(text, `${method} ${path}`).not.toContain('unauthorized');
      expect(text, `${method} ${path}`).not.toContain('"json"');
    }
  }
  // A WebSocket anywhere but /collab is refused, from a real page.
  const { page } = await signIn(browser, 'max');
  const outcome = await page.evaluate(
    (url) =>
      new Promise<string>((resolve) => {
        const ws = new WebSocket(url);
        ws.onopen = () => resolve('open');
        ws.onerror = () => resolve('refused');
      }),
    APP.replace(/^http/, 'ws') + '/collab/x'
  );
  expect(outcome).toBe('refused');
});
