// Exports with embeds (C42.3) and section renders (C42.2) in the conversion tasks. Document A is built by the real
// pipeline (applyBlockPatch with a canary in a pending insertion, suggestTransaction for a person's suggestion with
// another, addCommentMark inside the section). Each export is read back with a real parser (doc-core's Markdown
// import, collab's HTML import and an HTML DOM, mammoth for DOCX) and the result walked: never a canary, a suggestion or
// comment mark, a `suggestion` attribute, or a suggestion's or thread's ID.
import { describe, expect, it } from 'vitest';
import mammoth from 'mammoth';
import { DOMParser } from '@xmldom/xmldom';
import * as Y from 'yjs';
import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { EditorState } from '@tiptap/pm/state';
import {
  EMBED_UNAVAILABLE_TEXT,
  addCommentMark,
  applyBlockPatch,
  buildProjection,
  getArxticSchema,
  markdownToDoc,
  sectionRender,
  suggestTransaction,
  writeNodeToYDoc,
} from '@arxtic/doc-core';
import { storeParts } from '../../src/content.js';
import { docToDocx } from '../../src/convert/docx-export.js';
import { importDocx } from '../../src/convert/docx-import.js';
import { MAX_BLOCKS } from '../../src/convert/limits.js';
import { exportState, importContent, render } from '../../src/convert/tasks.js';
import { png } from '../support/docx-fixtures.js';

const schema = getArxticSchema();
const SECTION = '7c9e6679-7425-40de-944b-e07fc1f90ae7';
const OWN = '9a1f2b3c-4d5e-4f60-8a7b-1c2d3e4f5a6b';
const OTHER = '3d1e2f40-5a6b-4c7d-8e9f-0a1b2c3d4e5f';
const AI = 'a6f0b9a6-1111-4c3a-8d7e-000000000001';
const PERSON = 'a6f0b9a6-1111-4c3a-8d7e-0000000000f1';
const THREAD = 'd0c00009-1111-4c3a-8d7e-000000000009';
const FILE = '0f8fad5b-d9cb-469f-a165-70867728950e';
const CANARY = 'zebracanary';
const PERSON_CANARY = 'okapicanary';
const IDS = [AI, PERSON, THREAD];
const MARKS = ['suggestionInsert', 'suggestionDelete', 'comment'];

const fromMarkdown = (md: string) => schema.nodeFromJSON(markdownToDoc(md));
const stateOf = (doc: PMNode) => EditorState.create({ schema, doc });
const encode = (doc: PMNode) => {
  const ydoc = new Y.Doc();
  writeNodeToYDoc(ydoc, doc);
  return Y.encodeStateAsUpdate(ydoc);
};

/** The position range of `text` in the document. */
function rangeOf(doc: PMNode, text: string): { from: number; to: number } {
  let found: { from: number; to: number } | null = null;
  doc.descendants((n, pos) => {
    if (found || !n.isText) return !found;
    const i = n.text!.indexOf(text);
    if (i >= 0) found = { from: pos + i, to: pos + i + text.length };
    return !found;
  });
  if (!found) throw new Error(`"${text}" not found`);
  return found;
}

/** Document A: a section with an AI suggestion, a person's suggestion and a comment in it, and an image. */
function documentA(): PMNode {
  const base = fromMarkdown(`# A\n\nOutside.\n\n<!-- live:${SECTION} -->\n\nStarter costs twelve dollars.\n\n![Chart](arxtic-file:${FILE})\n\nPro costs forty dollars.\n\n<!-- /live -->\n`);
  const starter = buildProjection(base).blocks.find((b) => b.text === 'Starter costs twelve dollars.')!;
  const ai = applyBlockPatch(stateOf(base), {
    sectionId: SECTION,
    suggestionId: AI,
    mode: 'suggest',
    edits: [{ op: 'replace', block: starter.id, markdown: `Starter costs ${CANARY} dollars.`, baseHash: starter.hash }],
  });
  expect(ai.conflicts).toEqual([]);
  let state = stateOf(base).apply(ai.tr);
  const typed = suggestTransaction(state, state.tr.insertText(` ${PERSON_CANARY}`, rangeOf(state.doc, 'forty').to), { suggestionId: PERSON });
  if (!('tr' in typed)) throw new Error(typed.refused);
  state = state.apply(typed.tr);
  const r = rangeOf(state.doc, 'Pro costs');
  return state.apply(addCommentMark(state, THREAD, r.from, r.to)).doc;
}

/** Document B: an embed of A's section, one of a section nobody gave content for, one of its own section. */
const B = `# B\n\n<!-- arxtic:embed ${SECTION} -->\n\n<!-- live:${OWN} -->\n\nB's own.\n\n<!-- /live -->\n\n<!-- arxtic:embed ${OTHER} -->\n\n<!-- arxtic:embed ${OWN} -->\n\nEnd.\n`;

/** What of the leak checklist a document holds, by walking it. */
function leaks(json: JSONContent): string[] {
  const out: string[] = [];
  const visit = (n: JSONContent) => {
    if (n.attrs?.['suggestion'] != null) out.push(`${n.type} suggestion attribute`);
    for (const m of n.marks ?? []) if (MARKS.includes(m.type)) out.push(`${m.type} mark`);
    for (const v of [...Object.values(n.attrs ?? {}), ...(n.marks ?? []).flatMap((m) => Object.values(m.attrs ?? {}))]) {
      if (IDS.includes(String(v))) out.push(`ID ${String(v)}`);
    }
    if (n.type === 'text') for (const c of [CANARY, PERSON_CANARY]) if (n.text?.includes(c)) out.push(c);
    n.content?.forEach(visit);
  };
  visit(json);
  return out;
}

const textOf = (n: JSONContent): string => (n.type === 'text' ? (n.text ?? '') : (n.content ?? []).map(textOf).join(' '));

describe('section renders in the worker (C42.2)', () => {
  const a = documentA();

  it('gives the section\'s reader or public view, as doc-core\'s sectionRender does, from a stored state', () => {
    for (const view of ['reader', 'public'] as const) {
      const r = render(encode(a), view, SECTION)!;
      const expected = sectionRender(a, SECTION, view)!;
      expect(r.renderHash).toBe(expected.renderHash);
      const content = JSON.parse(r.content) as JSONContent[];
      expect(content).toEqual(expected.content);
      expect(leaks({ type: 'doc', content })).toEqual([]);
      expect(textOf({ type: 'doc', content })).not.toContain('Outside');
    }
  });

  it('is null for a section the document doesn\'t hold, and the whole document without one', () => {
    expect(render(encode(a), 'reader', OTHER)).toBeNull();
    const whole = render(encode(a), 'reader', null)!;
    expect(leaks(JSON.parse(whole.content) as JSONContent)).toEqual([]);
    expect(JSON.parse(whole.content)).toMatchObject({ type: 'doc' });
  });
});

describe('exports with embeds (C42.3)', () => {
  const a = documentA();
  const fromA = { content: sectionRender(a, SECTION, 'reader')!.content };
  const b = fromMarkdown(B);
  const state = encode(b);
  const embeds = { [SECTION]: fromA, [OWN]: fromA };

  it('writes Markdown with each embed substituted, the placeholder for the rest, and never the reference', () => {
    const md = exportState(state, 'md', { embeds });
    expect(md).not.toContain('arxtic:embed');
    const back = markdownToDoc(md);
    expect(leaks(back)).toEqual([]);
    expect((back.content ?? []).map((c) => (c.type === 'liveSection' ? `[section] ${textOf(c)}` : c.type === 'image' ? `[image ${String(c.attrs?.['fileId'])}]` : textOf(c)))).toEqual([
      'B',
      'Starter costs twelve dollars.',
      `[image ${FILE}]`,
      'Pro costs forty dollars.',
      "[section] B's own.",
      EMBED_UNAVAILABLE_TEXT,
      EMBED_UNAVAILABLE_TEXT,
      'End.',
    ]);
    // A GET gives no embeds: every one is the placeholder.
    const plain = markdownToDoc(exportState(state, 'md'));
    expect((plain.content ?? []).filter((c) => textOf(c) === EMBED_UNAVAILABLE_TEXT)).toHaveLength(3);
  });

  it('writes HTML the same way, with embedded images through the same file URL template', () => {
    const html = exportState(state, 'html', { title: 'B', fileUrl: '/files/{id}', embeds });
    const dom = new DOMParser().parseFromString(html, 'text/html');
    const all = Array.from(dom.getElementsByTagName('*'));
    for (const el of all) {
      for (const name of ['data-suggestion-id', 'data-suggestion-op', 'data-comment-thread', 'data-section-embed']) {
        expect(el.hasAttribute(name), `${el.tagName} ${name}`).toBe(false);
      }
    }
    // B's own live section keeps its wrapper, as before; no other section ID is written.
    expect(all.filter((el) => el.hasAttribute('data-section-id')).map((el) => [el.tagName, el.getAttribute('data-section-id')])).toEqual([['section', OWN]]);
    expect(dom.getElementsByTagName('ins').length + dom.getElementsByTagName('del').length).toBe(0);
    expect(Array.from(dom.getElementsByTagName('img')).map((img) => img.getAttribute('src'))).toEqual([`/files/${FILE}`]);
    const back = importContent('html', html);
    expect(leaks(back)).toEqual([]);
    expect(textOf(back)).toContain('Starter costs twelve dollars.');
    expect(textOf(back)).toContain(EMBED_UNAVAILABLE_TEXT);
  });

  it('writes a DOCX that mammoth re-opens, with embedded images from the same images map', async () => {
    const file = await docToDocx(b, { title: 'B', images: { [FILE]: { contentType: 'image/png', data: png(4, 3).toString('base64') } }, embeds });
    const raw = (await mammoth.extractRawText({ buffer: Buffer.from(file) })).value;
    for (const c of [CANARY, PERSON_CANARY]) expect(raw).not.toContain(c);
    expect(raw).toContain('Starter costs twelve dollars.');
    expect(raw).toContain(EMBED_UNAVAILABLE_TEXT);
    const { json, images } = await importDocx(file);
    expect(leaks(json)).toEqual([]);
    expect(images.map((i) => i.contentType)).toEqual(['image/png']);
    expect((json.content ?? []).filter((c) => textOf(c) === EMBED_UNAVAILABLE_TEXT)).toHaveLength(2);
  });

  it('reduces content a caller passed beyond the reader view to it: no pending insertion, mark or comment', () => {
    let full: JSONContent[] = [];
    a.forEach((child) => (child.type.name === 'liveSection' ? (full = (child.content.toJSON() ?? []) as JSONContent[]) : undefined));
    expect(leaks({ type: 'doc', content: full }).length).toBeGreaterThan(0);
    const md = exportState(state, 'md', { embeds: { [SECTION]: { content: full } } });
    expect(leaks(markdownToDoc(md))).toEqual([]);
    const html = exportState(state, 'html', { embeds: { [SECTION]: { content: full } } });
    expect(leaks(importContent('html', html))).toEqual([]);
  });

  it('refuses content holding a live section or an embed, so embeds never chain', async () => {
    const chained = [
      { content: [{ type: 'sectionEmbed', attrs: { sectionId: OTHER } }] },
      { content: [{ type: 'liveSection', attrs: { sectionId: OTHER }, content: [{ type: 'sectionEmbed', attrs: { sectionId: SECTION } }] }] },
    ] as { content: JSONContent[] }[];
    for (const embed of chained) {
      expect(() => exportState(state, 'md', { embeds: { [SECTION]: embed } })).toThrow(expect.objectContaining({ name: 'InvalidEmbedError' }));
      await expect(docToDocx(b, { embeds: { [SECTION]: embed } })).rejects.toMatchObject({ name: 'InvalidEmbedError' });
    }
  });

  it('holds the export to the structural cap, counting a section each time it is embedded', () => {
    const many = Array.from({ length: Math.ceil(MAX_BLOCKS / 2) + 10 }, (_, i) => ({ type: 'paragraph', content: [{ type: 'text', text: `p${i}` }] }));
    const twice = encode(fromMarkdown(`<!-- arxtic:embed ${SECTION} -->\n\n<!-- arxtic:embed ${SECTION} -->\n`));
    expect(() => exportState(twice, 'md', { embeds: { [SECTION]: { content: many } } })).toThrow(expect.objectContaining({ name: 'TooLargeToConvertError' }));
    expect(exportState(encode(fromMarkdown(`<!-- arxtic:embed ${SECTION} -->\n`)), 'md', { embeds: { [SECTION]: { content: many } } })).toContain('p0');
  });
});

describe('the store columns of a document with embeds (C4, C5)', () => {
  it('keeps embedded section IDs out of section_ids, and adds no text for search', () => {
    const parts = storeParts(fromMarkdown(`Intro.\n\n<!-- arxtic:embed ${OTHER} -->\n\n<!-- live:${SECTION} -->\n\nIn.\n\n<!-- /live -->\n`));
    expect(parts.sectionIds).toEqual([SECTION]);
    expect(parts.plainText.split('\n').filter(Boolean)).toEqual(['Intro.', 'In.']);
    expect(parts.wordCount).toBe(2);
    expect(parts.markdown).toContain(`<!-- arxtic:embed ${OTHER} -->`);
    expect((JSON.parse(parts.projection) as { embeds: unknown[] }).embeds).toEqual([{ block: expect.any(String) as string, sectionId: OTHER }]);
  });
});
