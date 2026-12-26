// Transclusion through the API and the real collab service (CONTRACTS C42). It needs AI on and the stub model (the
// section runs and the assistant), as the live sections scenarios do, and compose.e2e.yaml's `Embeds__PollSeconds=10`.
//
// Document A ("Pricing") is the battlecard template: its Pricing section's first fill waits as the stub model's
// pending suggestion, and A also holds C18.5's canaries: comments, an instruction, an API source whose URL holds a
// token. Document B embeds A's Pricing section (its Markdown has `<!-- arxtic:embed <id> -->`). Every answer is
// parsed (JSON walked node by node, HTML as a DOM, DOCX unzipped and its XML parsed) and checked for the canaries,
// suggestion and comment marks, `suggestion` attributes, and the pending suggestion's and comments' IDs:
// - the access matrix: the Owner, a Member and a Viewer get the reader view; a guest on B only gets not-available; a
//   guest on A and B gets the content through /api/shared; a guest on a workspace route is 404;
// - an accept in A shows at the next poll; unsharing A from the guest mid-session is not-available at the next one;
// - forged section IDs (another workspace's section, a random UUID) and A in the trash;
// - exports (md, html, docx) for an editor (A's accepted section) and for a guest on B only (the placeholder);
// - search finds A's words in A, never in B; the assistant's read_document and a section run in B see only the
//   placeholder (the stub model's prompts);
// - public pages: B's shows the embed only while A has a public page of its own;
// - the section deleted in A: members are told it was removed.
import { inflateRawSync } from 'node:zlib';
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { RUN, APP } from '../../lib/env.ts';
import { lastStubSeq, pendingSuggestion, sections, stubCalls, type LiveSection, type Suggestion } from '../../lib/live.ts';

test.describe.configure({ mode: 'serial' });

type Node = { type: string; text?: string; attrs?: Record<string, unknown>; marks?: { type: string; attrs?: Record<string, unknown> }[]; content?: Node[] };
type EmbedView = {
  sectionId: string;
  status: 'ok' | 'unavailable';
  reason: string | null;
  title: string | null;
  content: Node[] | null;
  renderHash: string | null;
  lastChangedAt: string | null;
  source: { documentId: string; title: string; url: string } | null;
  pollSeconds: number;
};

const ella = new Api('ella'); // Owner
const emil = new Api('emil'); // Member
const eva = new Api('eva'); // Viewer
const gio = new Api('gio'); // a guest on B only
const gia = new Api('gia'); // a guest on A and B
const otis = new Api('otis'); // another workspace's Owner

const canary = `EMBCANARY${RUN}`;
const pendingText = 'Updated by the stub model';
let team = '';
let projectId = '';
let a: { id: string };
let b: DocumentDetail;
let pricing: LiveSection;
let pending: Suggestion;
let secrets: string[] = [];
let giaShareOnA = '';

const embedPath = (host: string, sectionId: string, shared = false) =>
  shared ? `/shared/documents/${host}/embeds/${sectionId}` : `/workspaces/${team}/documents/${host}/embeds/${sectionId}`;

/** Every string in parsed JSON: names and values. */
function strings(value: unknown, out: string[] = []): string[] {
  if (typeof value === 'string') out.push(value);
  else if (Array.isArray(value)) value.forEach((v) => strings(v, out));
  else if (value && typeof value === 'object')
    for (const [k, v] of Object.entries(value)) {
      out.push(k);
      strings(v, out);
    }
  return out;
}

/** The text of parsed ProseMirror JSON's text nodes. */
function texts(nodes: Node[] | null | undefined, out: string[] = []): string[] {
  for (const n of nodes ?? []) {
    if (n.type === 'text' && n.text) out.push(n.text);
    texts(n.content, out);
  }
  return out;
}

/** The leak checklist over parsed ProseMirror JSON: marks, attributes, canaries, IDs. */
function leaks(nodes: Node[] | null | undefined): string[] {
  const found: string[] = [];
  const visit = (n: Node) => {
    if (n.attrs?.['suggestion'] != null) found.push(`${n.type}: a suggestion attribute`);
    for (const m of n.marks ?? []) if (['suggestionInsert', 'suggestionDelete', 'comment'].includes(m.type)) found.push(`${m.type} mark`);
    n.content?.forEach(visit);
  };
  (nodes ?? []).forEach(visit);
  for (const s of strings(nodes)) for (const secret of secrets) if (s.includes(secret)) found.push(`holds ${secret}`);
  return found;
}

/** The embed once B's stored projection lists it (the save debounce), for this caller. */
async function embedOf(api: Api, host: string, sectionId: string, shared = false): Promise<{ status: number; view: EmbedView; etag: string | null }> {
  let last = { status: 0, view: null as unknown as EmbedView, etag: null as string | null };
  await expect
    .poll(
      async () => {
        const r = await api.call<EmbedView>('GET', embedPath(host, sectionId, shared));
        last = { status: r.status, view: r.json, etag: r.headers.get('etag') };
        return r.status;
      },
      { timeout: 30_000, intervals: [1_000] }
    )
    .not.toBe(404);
  return last;
}

/** The text of a DOCX file's body, from its `word/document.xml` parsed as XML in the browser. */
async function docxText(page: Page, bytes: Buffer): Promise<string> {
  const xml = unzip(bytes).get('word/document.xml');
  expect(xml, 'word/document.xml').toBeDefined();
  return page.evaluate((source) => {
    const parsed = new DOMParser().parseFromString(source, 'application/xml');
    if (parsed.getElementsByTagName('parsererror').length) throw new Error('not XML');
    return Array.from(parsed.getElementsByTagNameNS('*', 't'))
      .map((t) => t.textContent ?? '')
      .join(' ');
  }, xml!.toString('utf8'));
}

/** A ZIP's entries by name (stored or deflated), from its central directory. */
function unzip(zip: Buffer): Map<string, Buffer> {
  let end = zip.length - 22;
  while (end >= 0 && zip.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0) throw new Error('not a ZIP');
  const count = zip.readUInt16LE(end + 10);
  let at = zip.readUInt32LE(end + 16);
  const entries = new Map<string, Buffer>();
  for (let i = 0; i < count; i++) {
    if (zip.readUInt32LE(at) !== 0x02014b50) throw new Error('bad central directory');
    const method = zip.readUInt16LE(at + 10);
    const size = zip.readUInt32LE(at + 20);
    const nameLength = zip.readUInt16LE(at + 28);
    const extra = zip.readUInt16LE(at + 30);
    const comment = zip.readUInt16LE(at + 32);
    const local = zip.readUInt32LE(at + 42);
    const name = zip.subarray(at + 46, at + 46 + nameLength).toString('utf8');
    const data = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28);
    const raw = zip.subarray(data, data + size);
    entries.set(name, method === 8 ? inflateRawSync(raw) : raw);
    at += 46 + nameLength + extra + comment;
  }
  return entries;
}

test.beforeAll(async ({}, info) => {
  // Users, a template document and the stub model's first fill: minutes on a busy machine.
  info.setTimeout(360_000);
  await Promise.all([ella, emil, eva, gio, gia, otis].map((person) => person.provision()));
  team = (await ella.createTeam(`Embeds ${RUN}`)).slug;
  await ella.setMember(team, emil, 'member');
  await ella.setMember(team, eva, 'viewer');
  projectId = (await ella.project(team, 'Embeds E2E')).id;

  const sourceId = (
    await ella.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.',
    })
  ).id;
  const apiSourceId = (
    await ella.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Api',
      name: 'Acme releases API',
      connectionConfig: JSON.stringify({ url: `https://api.acme.invalid/releases?key=${canary}A`, method: 'GET' }),
    })
  ).id;
  a = await ella.post<{ id: string }>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Pricing ${RUN}`,
    content: { templateKey: 'battlecard', inputs: { pricingPage: { sourceId }, changelogFeed: { sourceId: apiSourceId } } },
  });
  pricing = (await sections(ella, team, a.id)).find((s) => s.title === 'Pricing')!;
  pending = await pendingSuggestion(ella, team, a.id, pricing.id);
  const comment = await ella.post<{ id: string }>(`/workspaces/${team}/documents/${a.id}/comments`, { anchor: null, body: `Not for B ${canary}C` });
  const instruction = (pricing as unknown as { instruction: string }).instruction.slice(0, 40);
  secrets = [canary, pendingText, instruction, pending.id, comment.id, 'ella@example.com'];

  b = await ella.createDocument(team, projectId, `Brief ${RUN}`, `## Brief\n\nOur notes.\n\n<!-- arxtic:embed ${pricing.id} -->\n\nAfter the embed.`);
  const ids = { gio: await gio.userId(), gia: await gia.userId() };
  await ella.post(`/workspaces/${team}/documents/${b.id}/shares`, { userId: ids.gio, access: 'View' });
  await ella.post(`/workspaces/${team}/documents/${b.id}/shares`, { userId: ids.gia, access: 'Comment' });
  giaShareOnA = (await ella.post<{ id: string }>(`/workspaces/${team}/documents/${a.id}/shares`, { userId: ids.gia, access: 'View' })).id;
});

test('members get the section’s reader view: no pending suggestion, comment or canary', async () => {
  for (const api of [ella, emil, eva]) {
    const { status, view, etag } = await embedOf(api, b.id, pricing.id);
    expect(status, api.username).toBe(200);
    expect(view.status).toBe('ok');
    expect(view.title).toBe('Pricing');
    expect(view.source).toEqual({ documentId: a.id, title: `Pricing ${RUN}`, url: `/w/${team}/d/${a.id}` });
    expect(view.content!.length).toBeGreaterThan(0);
    expect(leaks(view.content), api.username).toEqual([]);
    expect(strings(view).filter((s) => secrets.some((x) => s.includes(x)))).toEqual([]);
    // Through nginx (gzip) the tag is weak; the API takes it back either way.
    expect(etag).toMatch(/^(W\/)?"[0-9a-f]{64}\.[0-9a-f]{16}"$/);
    // Unchanged: a 304.
    const again = await fetch(`${APP}/api${embedPath(b.id, pricing.id)}`, {
      headers: { Authorization: `Bearer ${await api.token()}`, 'If-None-Match': etag! },
    });
    expect(again.status).toBe(304);
  }
});

test('a guest on B only gets not-available; a guest on A and B gets it through /api/shared; never a workspace route', async () => {
  const onlyB = await embedOf(gio, b.id, pricing.id, true);
  expect(onlyB.view).toEqual({
    sectionId: pricing.id,
    status: 'unavailable',
    reason: 'not-available',
    title: null,
    content: null,
    renderHash: null,
    lastChangedAt: null,
    source: null,
    pollSeconds: expect.any(Number),
  });
  expect(onlyB.etag).toMatch(/^(W\/)?"u:not-available"$/);

  const both = await embedOf(gia, b.id, pricing.id, true);
  expect(both.view.status).toBe('ok');
  expect(both.view.source!.url).toBe(`/shared/d/${a.id}`);
  expect(leaks(both.view.content)).toEqual([]);

  expect((await gia.call('GET', embedPath(b.id, pricing.id))).status).toBe(404);
  expect((await otis.call('GET', embedPath(b.id, pricing.id, true))).status).toBe(404);
});

test('exports: an editor’s carry A’s accepted section, a guest’s on B only the placeholder (md, html, docx)', async ({ page }) => {
  const editor = await ella.call('GET', `/workspaces/${team}/documents/${b.id}/export?format=md`);
  const guest = await gio.call('GET', `/shared/documents/${b.id}/export?format=md`);
  const section = (await embedOf(ella, b.id, pricing.id)).view;
  // The section's longest run of text, as its readers see it (before the accept: the template's own words).
  const words = texts(section.content).sort((x, y) => y.length - x.length)[0]!;
  expect(words.length).toBeGreaterThan(8);
  expect(editor.text).toContain(words);
  expect(guest.text).toContain('Embedded section not available.');
  expect(guest.text).not.toContain(words);
  for (const secret of secrets) {
    expect(editor.text).not.toContain(secret);
    expect(guest.text).not.toContain(secret);
  }

  // HTML, parsed as a DOM.
  const html = await ella.call('GET', `/workspaces/${team}/documents/${b.id}/export?format=html`);
  await page.setContent(html.text);
  const dom = await page.evaluate(() => ({
    text: document.body.textContent ?? '',
    marked: document.querySelectorAll('[data-suggestion], [data-comment], .suggestion-insert, ins, del').length,
    attributes: Array.from(document.querySelectorAll('*')).flatMap((e) => Array.from(e.attributes).map((x) => x.value)),
  }));
  expect(dom.text).toContain(words);
  expect(dom.marked).toBe(0);
  for (const secret of secrets) {
    expect(dom.text).not.toContain(secret);
    expect(dom.attributes.filter((v) => v.includes(secret))).toEqual([]);
  }

  // DOCX, unzipped and its body parsed as XML.
  const docx = async (api: Api, path: string) => {
    const res = await fetch(`${APP}/api${path}`, { headers: { Authorization: `Bearer ${await api.token()}` } });
    expect(res.status).toBe(200);
    return docxText(page, Buffer.from(await res.arrayBuffer()));
  };
  const editorDocx = await docx(ella, `/workspaces/${team}/documents/${b.id}/export?format=docx`);
  const guestDocx = await docx(gio, `/shared/documents/${b.id}/export?format=docx`);
  expect(editorDocx).toContain(words);
  expect(guestDocx).toContain('Embedded section not available.');
  expect(guestDocx).not.toContain(words);
  for (const secret of secrets) {
    expect(editorDocx).not.toContain(secret);
    expect(guestDocx).not.toContain(secret);
  }
});

test('an accept in A shows at the next poll; unsharing A from a guest mid-session is not-available at the next one', async () => {
  const before = await embedOf(ella, b.id, pricing.id);
  await ella.post(`/workspaces/${team}/suggestions/${pending.id}/accept`, {});
  const after = await ella.call<EmbedView>('GET', embedPath(b.id, pricing.id));
  expect(after.status).toBe(200);
  expect(after.headers.get('etag')).not.toBe(before.etag);
  expect(texts(after.json.content).join(' ')).toContain(pendingText);
  secrets = secrets.filter((s) => s !== pendingText && s !== pending.id);

  const shown = await embedOf(gia, b.id, pricing.id, true);
  expect(shown.view.status).toBe('ok');
  expect((await ella.call('DELETE', `/workspaces/${team}/document-shares/${giaShareOnA}`)).status).toBe(204);
  const unshared = await gia.call<EmbedView>('GET', embedPath(b.id, pricing.id, true));
  expect(unshared.json).toMatchObject({ status: 'unavailable', reason: 'not-available', content: null, title: null, source: null });
  expect(unshared.text).not.toContain(pendingText);
});

test('search finds A’s words in A only; the assistant and a section run in B see only the placeholder', async () => {
  // "stub" is only in A's section now (the accepted fill), never in a source or in B's own text.
  const hits = await ella.search(team, 'stub');
  expect(hits.map((h) => h.documentId)).toContain(a.id);
  expect(hits.map((h) => h.documentId)).not.toContain(b.id);

  // The assistant reads B (the stub's assistant_step rule calls read_document first).
  const since = await lastStubSeq();
  const { runId } = await ella.post<{ runId: string }>(`/workspaces/${team}/documents/${b.id}/assistant`, { mode: 'ask', prompt: 'What is in here?' });
  await expect.poll(async () => (await ella.get<{ status: string }>(`/workspaces/${team}/assistant/runs/${runId}`)).status, { timeout: 30_000 }).not.toBe('Running');
  const prompts = (await stubCalls({ schema: 'assistant_step', since })).map((c) => c.prompt).join('\n');
  expect(prompts).toContain(`[Embedded live section ${pricing.id}]`);
  expect(prompts).not.toContain('arxtic:embed');
  expect(prompts).not.toContain(pendingText);
  for (const secret of secrets) expect(prompts).not.toContain(secret);

  // A section run in B: its prompt has B's section and outline, never A's words.
  const created = await ella.post<{ id: string }>(`/workspaces/${team}/documents/${b.id}/sections`, {
    title: 'Notes',
    instruction: 'Keep the notes current.',
    inputs: [{ kind: 'Source', sourceId: (await ella.get<{ id: string; name: string }[]>(`/workspaces/${team}/projects/${projectId}/sources`)).find((s) => s.name === 'Acme pricing')!.id }],
    placement: {},
  });
  const runSince = await lastStubSeq();
  await ella.post(`/workspaces/${team}/sections/${created.id}/run`, {});
  await expect.poll(async () => (await stubCalls({ section: created.id, since: runSince })).length, { timeout: 60_000 }).toBeGreaterThan(0);
  const runPrompt = (await stubCalls({ section: created.id, since: runSince })).map((c) => c.prompt).join('\n');
  expect(runPrompt).not.toContain('arxtic:embed');
  expect(runPrompt).not.toContain(pendingText);
  for (const secret of secrets) expect(runPrompt).not.toContain(secret);
});

test('forged section IDs and another workspace’s section are not-available, with nothing of them', async () => {
  const otherTeam = (await otis.createTeam(`Elsewhere ${RUN}`)).slug;
  const otherProject = (await otis.project(otherTeam, 'Elsewhere E2E')).id;
  const theirs = await otis.createDocument(otherTeam, otherProject, `Theirs ${RUN}`, 'Their words.');
  const theirSection = await otis.post<{ id: string }>(`/workspaces/${otherTeam}/documents/${theirs.id}/sections`, {
    title: 'Their plans',
    instruction: 'x',
    inputs: [],
    placement: {},
  });
  const random = crypto.randomUUID();
  const forged = await ella.createDocument(team, projectId, `Forged ${RUN}`, `<!-- arxtic:embed ${theirSection.id} -->\n\n<!-- arxtic:embed ${random} -->`);
  for (const id of [theirSection.id, random]) {
    const { view, etag } = await embedOf(ella, forged.id, id);
    expect(view).toMatchObject({ status: 'unavailable', reason: 'not-available', title: null, content: null, source: null });
    expect(etag).toMatch(/^(W\/)?"u:not-available"$/);
    expect(JSON.stringify(view)).not.toContain('Their');
  }
});

test('public pages: B’s page shows the embed only while A has a public page of its own', async () => {
  const token = (await ella.put<{ url: string }>(`/workspaces/${team}/documents/${b.id}/public-page`, { showCitations: false })).url.split('/p/')[1]!;
  const page = async () => {
    const res = await fetch(`${APP}/api/public/${token}`);
    expect(res.status).toBe(200);
    return { json: (await res.json()) as { embeds: Record<string, { title?: string; content?: Node[]; unavailable?: boolean }> }, etag: res.headers.get('etag') };
  };
  const hidden = await page();
  expect(hidden.json.embeds[pricing.id]).toEqual({ unavailable: true });
  expect(strings(hidden.json).filter((s) => s.includes(pendingText) || s.includes(`Pricing ${RUN}`))).toEqual([]);

  await ella.put(`/workspaces/${team}/documents/${a.id}/public-page`, { showCitations: false });
  const shown = await page();
  expect(shown.etag).not.toBe(hidden.etag);
  expect(shown.json.embeds[pricing.id]!.title).toBe('Pricing');
  expect(leaks(shown.json.embeds[pricing.id]!.content)).toEqual([]);
  for (const secret of [...secrets, a.id, team, 'ella']) expect(JSON.stringify(shown.json), secret).not.toContain(secret);

  expect((await ella.call('DELETE', `/workspaces/${team}/documents/${a.id}/public-page`)).status).toBe(204);
  expect((await page()).json.embeds[pricing.id]).toEqual({ unavailable: true });
  expect((await ella.call('DELETE', `/workspaces/${team}/documents/${b.id}/public-page`)).status).toBe(204);
});

test('A in the trash, then the section deleted: members are told, a guest only gets not-available', async () => {
  expect((await ella.call('DELETE', `/workspaces/${team}/documents/${a.id}`)).status).toBe(204);
  expect((await ella.call<EmbedView>('GET', embedPath(b.id, pricing.id))).json).toMatchObject({ status: 'unavailable', reason: 'source-in-trash', title: null });
  expect((await gio.call<EmbedView>('GET', embedPath(b.id, pricing.id, true))).json).toMatchObject({ reason: 'not-available' });
  await ella.post(`/workspaces/${team}/documents/${a.id}/restore-from-trash`);
  expect((await ella.call<EmbedView>('GET', embedPath(b.id, pricing.id))).json.status).toBe('ok');

  // Once the sweep has seen B show the section (it reads a projection once it is 10 s old), B remembers A: deleting the
  // section then tells members it was removed. (Deleted before the sweep ever saw it, it would be not-available.)
  await expect
    .poll(async () => (await ella.get<{ documents: { id: string }[] }>(`/workspaces/${team}/sections/${pricing.id}/embedded-in`)).documents.map((d) => d.id), {
      timeout: 60_000,
      intervals: [2_000],
    })
    .toContain(b.id);
  expect((await ella.call('DELETE', `/workspaces/${team}/sections/${pricing.id}`)).status).toBe(204);
  expect((await ella.call<EmbedView>('GET', embedPath(b.id, pricing.id))).json).toMatchObject({ status: 'unavailable', reason: 'section-removed', title: null, source: null });
  expect((await eva.call<EmbedView>('GET', embedPath(b.id, pricing.id))).json).toMatchObject({ reason: 'section-removed' });
  expect((await gio.call<EmbedView>('GET', embedPath(b.id, pricing.id, true))).json).toMatchObject({ reason: 'not-available' });
});
