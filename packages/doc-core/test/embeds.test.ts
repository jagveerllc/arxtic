// C42.1 to C42.3: embedded sections. The node and where it may be; its Markdown, projection and views; patches,
// suggesting mode and paste; a section's render (what an embed of it shows) and exports with embeds substituted.
// The leak rules are checked on documents built by the real pipeline (markdownToDoc, applyBlockPatch,
// suggestTransaction, addCommentMark), and on the renders parsed back into nodes and walked: never a pending
// insertion's text, a suggestion or comment mark, a `suggestion` attribute, or a suggestion's or thread's ID.
import type { JSONContent } from '@tiptap/core';
import { Editor } from '@tiptap/core';
import { Fragment, Slice, type Node as PMNode } from '@tiptap/pm/model';
import { EditorState, TextSelection } from '@tiptap/pm/state';
import type { EditorView } from '@tiptap/pm/view';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import {
  EMBED_UNAVAILABLE_TEXT,
  InvalidEmbedError,
  InvalidMarkdownError,
  acceptedView,
  addCommentMark,
  applyBlockPatch,
  arxticExtensions,
  blockHash,
  buildProjection,
  docToMarkdown,
  documentRender,
  markdownToBlocks,
  markdownToDoc,
  publicView,
  readerView,
  renderHash,
  repairDoc,
  resolveSuggestion,
  sanitizePastedSlice,
  sectionRender,
  sha256Hex,
  substituteEmbeds,
  suggestTransaction,
  yDocToNode,
  type EmbedContent,
} from '../src/index.js';
import { canonicalJson } from '../src/text.js';
import { EMBEDDED, EMBEDDED_2, OTHER, RICH, USER, allCorpora } from './corpora.js';
import { SECTION, SECTION_2, SUGGESTION, doc, find, rangeOf, schema, stateOf } from './helpers.js';

const CANARY = 'zebracanary';
const PERSON_CANARY = 'okapicanary';
const PERSON = 'a6f0b9a6-1111-4c3a-8d7e-0000000000f1';
const THREAD = 'd0c00009-1111-4c3a-8d7e-000000000009';
const MARK_NAMES = ['suggestionInsert', 'suggestionDelete', 'comment'];

const embed = (sectionId: string, attrs: Record<string, unknown> = {}) => schema.nodes['sectionEmbed']!.create({ sectionId, ...attrs });
const p = (text: string) => schema.nodes['paragraph']!.create(null, schema.text(text));
const embedsOf = (d: PMNode) => {
  const out: { node: PMNode; pos: number }[] = [];
  d.forEach((node, pos) => (node.type.name === 'sectionEmbed' ? out.push({ node, pos }) : undefined));
  return out;
};

/**
 * What a reader must never receive, found by walking parsed nodes: suggestion and comment marks, `suggestion`
 * attributes, and any of `ids` as an attribute value anywhere (a suggestion's or thread's ID).
 */
function leaks(nodes: PMNode[], ids: string[] = []): string[] {
  const out: string[] = [];
  const check = (n: PMNode) => {
    if (n.attrs['suggestion'] != null) out.push(`${n.type.name} suggestion attribute`);
    for (const m of n.marks) {
      if (MARK_NAMES.includes(m.type.name)) out.push(`${m.type.name} mark`);
      for (const v of Object.values(m.attrs)) if (ids.includes(String(v))) out.push(`${m.type.name} mark ID ${String(v)}`);
    }
    for (const v of Object.values(n.attrs)) if (ids.includes(String(v))) out.push(`${n.type.name} ID ${String(v)}`);
  };
  for (const node of nodes) {
    check(node);
    node.descendants((n) => {
      check(n);
      return true;
    });
  }
  return out;
}

/** Render JSON parsed back into nodes (each must fit the schema) and their text. */
function parsed(content: JSONContent[]): { nodes: PMNode[]; text: string } {
  const nodes = content.map((json) => {
    const node = schema.nodeFromJSON(json);
    node.check();
    return node;
  });
  return { nodes, text: nodes.map((n) => n.textContent).join('\n') };
}

/**
 * Document A as the pipeline makes it: a section, then an AI suggestion holding a canary (applyBlockPatch), a person's
 * suggestion typed in suggesting mode (suggestTransaction) holding another, and a comment anchored inside the
 * section (addCommentMark).
 */
function documentA(): PMNode {
  const base = doc(`# A\n\nOutside the section.\n\n<!-- live:${SECTION} -->\n\nStarter costs twelve dollars.\n\nPro costs forty dollars.\n\n<!-- /live -->\n`);
  const starter = buildProjection(base).blocks.find((b) => b.text === 'Starter costs twelve dollars.')!;
  const ai = applyBlockPatch(stateOf(base), {
    sectionId: SECTION,
    suggestionId: SUGGESTION,
    mode: 'suggest',
    edits: [{ op: 'replace', block: starter.id, markdown: `Starter costs ${CANARY} dollars.`, baseHash: starter.hash }],
  });
  expect(ai.conflicts).toEqual([]);
  let state = stateOf(base).apply(ai.tr);
  const pro = rangeOf(state.doc, buildProjection(state.doc).blocks.find((b) => b.text === 'Pro costs forty dollars.')!.id, 'forty');
  const typed = suggestTransaction(state, state.tr.insertText(` ${PERSON_CANARY}`, pro.to), { suggestionId: PERSON });
  if (!('tr' in typed)) throw new Error(`refused: ${typed.refused}`);
  state = state.apply(typed.tr);
  const costs = rangeOf(state.doc, buildProjection(state.doc).blocks.find((b) => b.text.startsWith('Pro costs'))!.id, 'Pro costs');
  state = state.apply(addCommentMark(state, THREAD, costs.from, costs.to));
  return state.doc;
}

describe('the sectionEmbed node (C42.1)', () => {
  const type = schema.nodes['sectionEmbed']!;

  it('is an atom with no content, outside the block group, only a direct child of doc', () => {
    expect(type.isAtom && type.isLeaf).toBe(true);
    expect(type.isInGroup('block')).toBe(false);
    expect(Object.keys(type.spec.attrs ?? {}).sort()).toEqual(['id', 'sectionId', 'suggestion']);
    expect(() => schema.topNodeType.create(null, [embed(EMBEDDED)]).check()).not.toThrow();
    expect(() => schema.topNodeType.create(null, [p('a'), embed(EMBEDDED), embed(EMBEDDED)]).check()).not.toThrow();
  });

  it('is refused inside a live section, a list, a table, a details block, a callout and a quote', () => {
    const n = schema.nodes;
    const inside = (wrap: (e: PMNode) => PMNode) => () => schema.topNodeType.create(null, [wrap(embed(EMBEDDED))]).check();
    expect(inside((e) => n['liveSection']!.create({ sectionId: SECTION }, [p('x'), e]))).toThrow();
    expect(inside((e) => n['bulletList']!.create(null, n['listItem']!.create(null, [p('x'), e])))).toThrow();
    expect(inside((e) => n['table']!.create(null, n['tableRow']!.create(null, n['tableCell']!.create(null, [e]))))).toThrow();
    expect(inside((e) => n['details']!.create(null, [n['detailsSummary']!.create(), n['detailsContent']!.create(null, [e])]))).toThrow();
    expect(inside((e) => n['callout']!.create(null, [e]))).toThrow();
    expect(inside((e) => n['blockquote']!.create(null, [e]))).toThrow();
  });

  it('renders as an empty element holding only its IDs, and parses back from it', () => {
    const html = type.spec.toDOM!(embed(EMBEDDED, { id: 'b1' }));
    expect(html).toEqual(['div', { 'data-id': 'b1', 'data-section-id': EMBEDDED, 'data-section-embed': '' }]);
    expect(type.spec.parseDOM).toEqual([expect.objectContaining({ tag: 'div[data-section-embed]' })]);
  });

  it('gets a block ID, and a suggestion attribute like every top-level block', () => {
    const d = doc(`<!-- arxtic:embed ${EMBEDDED} -->`);
    expect(d.firstChild!.attrs).toEqual({ id: 'b1', sectionId: EMBEDDED, suggestion: null });
  });
});

describe('repair: what a client writes (C2, C42.1)', () => {
  it('keeps an embed at the top level, lower-cases its ID, and drops it anywhere else or without a UUID', () => {
    const r = repairDoc(
      {
        type: 'doc',
        content: [
          { type: 'sectionEmbed', attrs: { sectionId: EMBEDDED.toUpperCase() } },
          { type: 'liveSection', attrs: { sectionId: SECTION }, content: [{ type: 'paragraph' }, { type: 'sectionEmbed', attrs: { sectionId: EMBEDDED } }] },
          { type: 'callout', content: [{ type: 'sectionEmbed', attrs: { sectionId: EMBEDDED } }, { type: 'paragraph' }] },
          { type: 'bulletList', content: [{ type: 'listItem', content: [{ type: 'paragraph' }, { type: 'sectionEmbed', attrs: { sectionId: EMBEDDED } }] }] },
          { type: 'sectionEmbed', attrs: { sectionId: 'not-a-uuid' } },
          { type: 'sectionEmbed', attrs: { sectionId: { toString: 'x' } } },
          { type: 'sectionEmbed' },
          { type: 'sectionEmbed', attrs: { sectionId: EMBEDDED_2, content: 'secret', title: 'secret' }, content: [{ type: 'text', text: 'secret' }] },
        ],
      },
      schema,
    );
    r.check();
    const types: string[] = [];
    r.descendants((n) => {
      types.push(n.type.name);
      return true;
    });
    expect(embedsOf(r).map((e) => e.node.attrs)).toEqual([
      { id: null, sectionId: EMBEDDED, suggestion: null },
      { id: null, sectionId: EMBEDDED_2, suggestion: null },
    ]);
    expect(types.filter((t) => t === 'sectionEmbed')).toHaveLength(2);
    expect(JSON.stringify(r.toJSON())).not.toContain('secret');
  });

  it('reads a forged Y.Doc the same way: an embed in a section, or with content and extra attributes, gives nothing more', () => {
    const ydoc = new Y.Doc();
    ydoc.transact(() => {
      const f = ydoc.getXmlFragment('default');
      const section = new Y.XmlElement('liveSection');
      section.setAttribute('sectionId', SECTION);
      const para = new Y.XmlElement('paragraph');
      para.insert(0, [new Y.XmlText('In the section.')]);
      const nested = new Y.XmlElement('sectionEmbed');
      nested.setAttribute('sectionId', EMBEDDED);
      section.insert(0, [para, nested]);
      const forged = new Y.XmlElement('sectionEmbed');
      forged.setAttribute('sectionId', EMBEDDED_2);
      forged.setAttribute('content', 'secret');
      forged.insert(0, [new Y.XmlText('secret')]);
      f.insert(0, [section, forged]);
    });
    const node = yDocToNode(ydoc);
    node.check();
    expect(embedsOf(node).map((e) => e.node.attrs['sectionId'])).toEqual([EMBEDDED_2]);
    expect(node.firstChild!.type.name).toBe('liveSection');
    expect(node.firstChild!.childCount).toBe(1);
    expect(JSON.stringify(node.toJSON())).not.toContain('secret');
  });

  it('leaves an embed whose ID isn\'t a UUID out of the accepted view, the reader view and the projection', () => {
    const forged = schema.topNodeType.create(null, [p('a'), embed('NOT-A-UUID', { id: 'e1' }), embed(EMBEDDED, { id: 'e2' })]);
    expect(embedsOf(acceptedView(forged)).map((e) => e.node.attrs['id'])).toEqual(['e2']);
    expect(embedsOf(readerView(forged)).map((e) => e.node.attrs['id'])).toEqual(['e2']);
    expect(buildProjection(forged).embeds).toEqual([{ block: 'e2', sectionId: EMBEDDED }]);
    expect(docToMarkdown(forged)).toBe(`a\n\n<!-- arxtic:embed ${EMBEDDED} -->\n`);
    expect(acceptedView(schema.topNodeType.create(null, [embed('x')])).toJSON()).toEqual(schema.topNodeType.createAndFill()!.toJSON());
  });
});

describe('Markdown (C42.1)', () => {
  it('is one line, read back only at the top level', () => {
    const md = `Intro.\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\nOutro.\n`;
    expect(docToMarkdown(doc(md))).toBe(md);
    expect(markdownToDoc(md).content!.map((c) => c.type)).toEqual(['paragraph', 'sectionEmbed', 'paragraph']);
  });

  it('is never read from text: a paragraph that reads like the marker stays a paragraph', () => {
    const d = schema.topNodeType.create(null, [p(`<!-- arxtic:embed ${EMBEDDED} -->`)]);
    const md = docToMarkdown(d);
    expect(markdownToDoc(md).content!.map((c) => c.type)).toEqual(['paragraph']);
    expect(buildProjection(doc(md)).embeds).toEqual([]);
  });

  it('is refused in patch Markdown, at the top or nested', () => {
    expect(() => markdownToBlocks(`<!-- arxtic:embed ${EMBEDDED} -->`)).toThrow(InvalidMarkdownError);
    expect(() => markdownToBlocks(`Text.\n\n<!-- arxtic:embed ${EMBEDDED} -->`)).toThrow(InvalidMarkdownError);
    expect(() => markdownToBlocks(`- a\n\n  <!-- arxtic:embed ${EMBEDDED} -->`)).toThrow(InvalidMarkdownError);
    // Not a marker: text.
    expect(markdownToBlocks('<!-- arxtic:embed nope -->').map((b) => b.type)).toEqual(['paragraph']);
  });
});

describe('the projection (C5, C42.1)', () => {
  const d = doc(`# T\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\n<!-- live:${SECTION} -->\n\nIn.\n\n<!-- /live -->\n\n<!-- arxtic:embed ${EMBEDDED} -->\n`);
  const projection = buildProjection(d);

  it('lists each embed, and describes its block with empty text and the section it shows', () => {
    expect(projection.embeds).toEqual([
      { block: 'b2', sectionId: EMBEDDED },
      { block: 'b5', sectionId: EMBEDDED },
    ]);
    const block = projection.blocks.find((b) => b.id === 'b2')!;
    const markdown = `<!-- arxtic:embed ${EMBEDDED} -->`;
    expect(block).toEqual({
      id: 'b2',
      type: 'sectionEmbed',
      sectionId: null,
      text: '',
      markdown,
      hash: sha256Hex(`sectionEmbed\n${markdown}`),
      pendingSuggestionIds: [],
      embedSectionId: EMBEDDED,
    });
    expect(block.hash).toBe(blockHash(d.child(1)));
  });

  it('adds no words, outline, sections or text: search and the AI see nothing of the other document', () => {
    expect(projection.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(projection.wordCount).toBe(2);
    expect(projection.outline).toHaveLength(1);
    expect(projection.blocks.filter((b) => b.type === 'sectionEmbed').map((b) => b.text)).toEqual(['', '']);
    expect(projection.blocks.filter((b) => b.type !== 'sectionEmbed').every((b) => b.embedSectionId === undefined)).toBe(true);
  });

  it('describes the accepted view: an embed pending insertion is only in suggestions, one pending deletion stays', () => {
    const tr = stateOf(d).tr;
    const [first, second] = embedsOf(d);
    tr.setNodeAttribute(first!.pos, 'suggestion', { id: SUGGESTION, op: 'insert' });
    tr.setNodeAttribute(second!.pos, 'suggestion', { id: OTHER, op: 'delete' });
    const pending = buildProjection(tr.doc);
    expect(pending.embeds).toEqual([{ block: 'b5', sectionId: EMBEDDED }]);
    expect(pending.blocks.map((b) => b.id)).not.toContain('b2');
    expect(pending.blocks.find((b) => b.id === 'b5')!.pendingSuggestionIds).toEqual([OTHER]);
    expect(pending.suggestions).toEqual(expect.arrayContaining([{ id: SUGGESTION, blocks: ['b2'] }, { id: OTHER, blocks: ['b5'] }]));
  });
});

describe('the reader and public views keep the node, with only its IDs (C42.1)', () => {
  it('keeps it as it is, without a suggestion; a pending insertion goes; idempotent', () => {
    const base = doc(`A\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\n<!-- arxtic:embed ${EMBEDDED_2} -->\n`);
    const tr = stateOf(base).tr;
    const [first, second] = embedsOf(base);
    tr.setNodeAttribute(first!.pos, 'suggestion', { id: SUGGESTION, op: 'delete' });
    tr.setNodeAttribute(second!.pos, 'suggestion', { id: SUGGESTION, op: 'insert' });
    for (const view of [readerView, publicView]) {
      const v = view(tr.doc);
      expect(embedsOf(v).map((e) => e.node.attrs)).toEqual([{ id: 'b2', sectionId: EMBEDDED, suggestion: null }]);
      expect(leaks([v], [SUGGESTION])).toEqual([]);
      expect(view(v).eq(v)).toBe(true);
    }
  });
});

describe('patches treat it as a section node (C3, C42.1)', () => {
  const base = doc(`Intro.\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\n<!-- live:${SECTION} -->\n\nIn.\n\n<!-- /live -->\n`);
  const node = base.child(1);
  const patch = (sectionId: string | null, edit: Parameters<typeof applyBlockPatch>[1]['edits'][number], mode: 'suggest' | 'direct' = 'direct') =>
    applyBlockPatch(stateOf(base), { sectionId, suggestionId: SUGGESTION, mode, edits: [edit] });

  it('refuses a replace or a delete of it in document scope (section-node)', () => {
    for (const mode of ['suggest', 'direct'] as const) {
      expect(patch(null, { op: 'replace', block: 'b2', markdown: 'Gone.', baseHash: blockHash(node) }, mode).conflicts).toEqual([{ edit: 0, reason: 'section-node' }]);
      expect(patch(null, { op: 'delete', block: 'b2', baseHash: blockHash(node) }, mode).conflicts).toEqual([{ edit: 0, reason: 'section-node' }]);
    }
  });

  it('allows inserting next to it in document scope', () => {
    const before = patch(null, { op: 'insert_before', block: 'b2', markdown: 'Before the embed.' });
    const after = patch(null, { op: 'insert_after', block: 'b2', markdown: 'After the embed.' });
    expect(before.applied).toEqual([0]);
    const texts = (r: typeof before) => buildProjection(stateOf(base).apply(r.tr).doc).blocks.filter((b) => b.sectionId === null).map((b) => b.text || b.type);
    expect(texts(before)).toEqual(['Intro.', 'Before the embed.', 'sectionEmbed']);
    expect(texts(after)).toEqual(['Intro.', 'sectionEmbed', 'After the embed.']);
  });

  it('is outside every section\'s scope, and patch Markdown can\'t create one', () => {
    expect(patch(SECTION, { op: 'insert_after', block: 'b2', markdown: 'x' }).conflicts).toEqual([{ edit: 0, reason: 'outside-section' }]);
    const inSection = buildProjection(base).sections[0]!.blocks[0]!;
    expect(patch(SECTION, { op: 'insert_after', block: inSection, markdown: `<!-- arxtic:embed ${EMBEDDED} -->` }).conflicts).toEqual([{ edit: 0, reason: 'invalid-markdown' }]);
    expect(patch(null, { op: 'insert_after', block: 'b1', markdown: `<!-- arxtic:embed ${EMBEDDED} -->` }).conflicts).toEqual([{ edit: 0, reason: 'invalid-markdown' }]);
  });
});

describe('suggesting mode (C20.2): an embed is added and removed like an image', () => {
  const base = doc(`Intro.\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\nOutro.\n`);

  it('marks an inserted embed `op: insert`: the accepted view is unchanged until it is accepted', () => {
    const state = stateOf(base);
    const r = suggestTransaction(state, state.tr.insert(base.child(0).nodeSize, embed(EMBEDDED_2)), { suggestionId: SUGGESTION });
    if (!('tr' in r)) throw new Error(r.refused);
    const next = state.apply(r.tr).doc;
    expect(embedsOf(next).map((e) => [e.node.attrs['sectionId'], e.node.attrs['suggestion']])).toEqual([
      [EMBEDDED_2, { id: SUGGESTION, op: 'insert' }],
      [EMBEDDED, null],
    ]);
    expect(buildProjection(next).embeds.map((e) => e.sectionId)).toEqual([EMBEDDED]);
    const blocks = buildProjection(next).suggestions[0]!.blocks;
    const accepted = stateOf(next).apply(resolveSuggestion(stateOf(next), SUGGESTION, 'accept', blocks).tr).doc;
    expect(buildProjection(accepted).embeds.map((e) => e.sectionId)).toEqual([EMBEDDED_2, EMBEDDED]);
    const rejected = stateOf(next).apply(resolveSuggestion(stateOf(next), SUGGESTION, 'reject', blocks).tr).doc;
    expect(rejected.eq(base)).toBe(true);
  });

  it('marks a deleted embed `op: delete`, kept until the deletion is accepted', () => {
    const state = stateOf(base);
    const { pos, node } = embedsOf(base)[0]!;
    const r = suggestTransaction(state, state.tr.delete(pos, pos + node.nodeSize), { suggestionId: SUGGESTION });
    if (!('tr' in r)) throw new Error(r.refused);
    const next = state.apply(r.tr).doc;
    expect(embedsOf(next)[0]!.node.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(buildProjection(next).embeds).toEqual(buildProjection(base).embeds);
    const accepted = stateOf(next).apply(resolveSuggestion(stateOf(next), SUGGESTION, 'accept', ['b2']).tr).doc;
    expect(buildProjection(accepted).embeds).toEqual([]);
  });
});

/** A headless editor's plugin list, as in the SPA (UniqueID, the paste rule and the rest). */
function editorState(d: PMNode): EditorState {
  const editor = new Editor({ extensions: arxticExtensions(), content: d.toJSON() });
  return EditorState.create({ schema: editor.schema, doc: editor.state.doc, plugins: editor.extensionManager.plugins });
}

type PasteProps = {
  handleDOMEvents?: { paste?: (view: EditorView, event: ClipboardEvent) => boolean | void };
  transformPasted?: (slice: Slice, view: EditorView, plain: boolean) => Slice;
};

/**
 * A paste as ProseMirror makes it: the caret at `at`, handleDOMEvents.paste and transformPasted through every plugin,
 * then replaceSelection.
 */
function pasteAt(state: EditorState, slice: Slice, at: number): EditorState {
  const placed = state.apply(state.tr.setSelection(TextSelection.create(state.doc, at)));
  const view = { state: placed, dragging: null, dom: { parentElement: {} } } as unknown as EditorView;
  const props = placed.plugins.map((plugin) => plugin.props as PasteProps);
  for (const p of props) p.handleDOMEvents?.paste?.(view, {} as ClipboardEvent);
  let out = slice;
  for (const p of props) if (p.transformPasted) out = p.transformPasted(out, view, false);
  return placed.apply(placed.tr.replaceSelection(out).setMeta('uiEvent', 'paste'));
}

describe('paste (C42.1)', () => {
  const base = doc(`Intro.\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\n<!-- live:${SECTION} -->\n\nIn the section.\n\n<!-- /live -->\n\nOutro.\n`);
  /** The embed copied from the editor's own document (its schema is the editor's). */
  const copied = (state: EditorState) => {
    const { pos, node } = embedsOf(state.doc)[0]!;
    return state.doc.slice(pos, pos + node.nodeSize);
  };

  it('keeps an embed pasted at the top level, with a new block ID', () => {
    const state = editorState(base);
    const outro = rangeOf(state.doc, buildProjection(state.doc).blocks.find((b) => b.text === 'Outro.')!.id, 'Outro.');
    const next = pasteAt(state, copied(state), outro.to).doc;
    next.check();
    const projection = buildProjection(next);
    expect(projection.embeds.map((e) => e.sectionId)).toEqual([EMBEDDED, EMBEDDED]);
    expect(new Set(projection.embeds.map((e) => e.block)).size).toBe(2);
    expect(projection.duplicateBlockIds).toEqual([]);
  });

  it('drops an embed pasted inside a live section, and keeps the rest of the paste', () => {
    const state = editorState(base);
    const inside = rangeOf(state.doc, buildProjection(state.doc).sections[0]!.blocks[0]!, 'In the');
    const pasted = state.schema.nodes['paragraph']!.create(null, state.schema.text('Pasted text.'));
    const slice = new Slice(Fragment.from([copied(state).content.firstChild!, pasted]), 0, 0);
    const next = pasteAt(state, slice, inside.to).doc;
    next.check();
    const projection = buildProjection(next);
    expect(projection.embeds.map((e) => e.sectionId)).toEqual([EMBEDDED]);
    expect(projection.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(projection.duplicateSectionIds).toEqual([]);
    expect(next.textContent).toContain('Pasted text.');
  });

  it('sanitizePastedSlice drops embeds only when told the paste is inside a section', () => {
    const slice = new Slice(Fragment.from([embed(EMBEDDED), p('x'), embed(EMBEDDED_2)]), 0, 0);
    expect(sanitizePastedSlice(slice, schema)).toBe(slice);
    const inSection = sanitizePastedSlice(slice, schema, { inSection: true });
    expect(inSection.content.childCount).toBe(1);
    expect(inSection.content.firstChild!.type.name).toBe('paragraph');
  });
});

describe('a section\'s render (C42.2)', () => {
  const a = documentA();
  const secrets = [CANARY, PERSON_CANARY];
  const ids = [SUGGESTION, PERSON, THREAD];

  it('holds the section\'s accepted children and nothing of the leak checklist, in both views', () => {
    // The checks find them where they are: in the document.
    expect(leaks([a], ids).length).toBeGreaterThan(0);
    for (const s of secrets) expect(a.textContent).toContain(s);
    for (const view of ['reader', 'public'] as const) {
      const r = sectionRender(a, SECTION, view)!;
      const { nodes, text } = parsed(JSON.parse(JSON.stringify(r.content)) as JSONContent[]);
      expect(leaks(nodes, ids), view).toEqual([]);
      for (const s of secrets) expect(text, view).not.toContain(s);
      expect(text).toBe('Starter costs twelve dollars.\nPro costs forty dollars.');
      // Only the section's blocks: nothing from outside it.
      expect(text).not.toContain('Outside the section');
      expect(r.renderHash).toBe(sha256Hex(canonicalJson(r.content)));
    }
  });

  it('is the section\'s children in readerView (and publicView) of the whole document, over every corpus document', () => {
    let checked = 0;
    for (const c of allCorpora()) {
      for (const sectionId of [SECTION, SECTION_2]) {
        for (const [view, fn] of [['reader', readerView], ['public', publicView]] as const) {
          const whole = fn(c.doc);
          let expected: JSONContent[] | null = null;
          whole.forEach((child) => {
            if (expected === null && child.type.name === 'liveSection' && child.attrs['sectionId'] === sectionId) expected = (child.content.toJSON() ?? []) as JSONContent[];
          });
          const r = sectionRender(c.doc, sectionId, view);
          expect(r?.content ?? null, `${c.name} ${sectionId} ${view}`).toEqual(expected);
          if (r) {
            expect(leaks(parsed(r.content).nodes), c.name).toEqual([]);
            checked++;
          }
        }
      }
    }
    expect(checked).toBeGreaterThan(300);
  });

  it('turns mentions into text and drops arxtic links on the public view, and keeps them on the reader view', () => {
    const d = doc(RICH);
    const reader = JSON.stringify(sectionRender(d, SECTION, 'reader')!.content);
    const pub = JSON.stringify(sectionRender(d, SECTION, 'public')!.content);
    expect(reader).toContain(USER);
    expect(pub).not.toContain(USER);
    expect(pub).not.toContain('"mention"');
  });

  it('is null for an unknown section, a detached one and one whose node is a pending insertion', () => {
    expect(sectionRender(a, EMBEDDED, 'reader')).toBeNull();
    const { pos, node } = find(a, (n) => n.type.name === 'liveSection');
    const detached = stateOf(a).tr.replaceWith(pos, pos + node.nodeSize, node.content).doc;
    expect(sectionRender(detached, SECTION, 'reader')).toBeNull();
    const pending = stateOf(a).tr.setNodeAttribute(pos, 'suggestion', { id: OTHER, op: 'insert' }).doc;
    expect(sectionRender(pending, SECTION, 'reader')).toBeNull();
    expect(sectionRender(pending, SECTION, 'public')).toBeNull();
  });

  it('keeps its hash through edits outside the section, pending suggestions and comments inside it; an accept changes it', () => {
    const base = doc(`Outside.\n\n<!-- live:${SECTION} -->\n\nStarter costs twelve dollars.\n\n<!-- /live -->\n`);
    const hash = (d: PMNode) => sectionRender(d, SECTION, 'reader')!.renderHash;
    const outside = rangeOf(base, 'b1', 'Outside.');
    expect(hash(stateOf(base).tr.insertText(' More.', outside.to).doc)).toBe(hash(base));
    const starter = buildProjection(base).blocks.find((b) => b.sectionId === SECTION)!;
    const r = applyBlockPatch(stateOf(base), {
      sectionId: SECTION,
      suggestionId: SUGGESTION,
      mode: 'suggest',
      edits: [{ op: 'replace', block: starter.id, markdown: 'Starter costs fifteen dollars.', baseHash: starter.hash }],
    });
    const pending = stateOf(base).apply(r.tr).doc;
    expect(hash(pending)).toBe(hash(base));
    const range = rangeOf(pending, starter.id, 'Starter');
    expect(hash(stateOf(pending).apply(addCommentMark(stateOf(pending), THREAD, range.from, range.to)).doc)).toBe(hash(base));
    const accepted = stateOf(pending).apply(resolveSuggestion(stateOf(pending), SUGGESTION, 'accept').tr).doc;
    expect(hash(accepted)).not.toBe(hash(base));
  });
});

describe('a whole document\'s render (C21, C42.2)', () => {
  it('is publicView with renderHash for public, and readerView with the hash of its JSON for reader', () => {
    for (const c of allCorpora().slice(0, 60)) {
      const pub = documentRender(c.doc, 'public');
      expect(pub.content).toEqual(publicView(c.doc).toJSON());
      expect(pub.renderHash).toBe(renderHash(c.doc));
      const reader = documentRender(c.doc, 'reader');
      expect(reader.content).toEqual(readerView(c.doc).toJSON());
      expect(reader.renderHash).toBe(sha256Hex(canonicalJson(reader.content)));
    }
  });
});

describe('exports with embeds (C42.3)', () => {
  const host = doc(
    `# B\n\n<!-- arxtic:embed ${EMBEDDED} -->\n\n<!-- live:${SECTION_2} -->\n\nB's own section.\n\n<!-- /live -->\n\n<!-- arxtic:embed ${EMBEDDED_2} -->\n\n<!-- arxtic:embed ${SECTION_2} -->\n\nEnd.\n`,
  );
  const fromA: EmbedContent = { content: sectionRender(documentA(), SECTION, 'reader')!.content };
  const types = (d: PMNode) => {
    const out: string[] = [];
    d.descendants((n) => {
      out.push(n.type.name);
      return true;
    });
    return out;
  };

  it('replaces each embed by its content, or the placeholder when unavailable, missing or one of the document\'s own sections', () => {
    const out = substituteEmbeds(host, { [EMBEDDED]: fromA, [SECTION_2]: fromA });
    out.check();
    expect(types(out)).not.toContain('sectionEmbed');
    const texts: string[] = [];
    out.forEach((c) => texts.push(c.type.name === 'liveSection' ? `[section] ${c.textContent}` : c.textContent));
    expect(texts).toEqual([
      'B',
      'Starter costs twelve dollars.',
      'Pro costs forty dollars.',
      "[section] B's own section.",
      EMBED_UNAVAILABLE_TEXT,
      EMBED_UNAVAILABLE_TEXT,
      'End.',
    ]);
    expect(texts.filter((t) => t === EMBED_UNAVAILABLE_TEXT)).toHaveLength(2);
    const unavailable = substituteEmbeds(host, { [EMBEDDED]: { unavailable: true } });
    expect(unavailable.child(1).textContent).toBe(EMBED_UNAVAILABLE_TEXT);
    expect(docToMarkdown(out)).not.toContain('arxtic:embed');
  });

  it('reduces the given content to its reader view, so an export never holds a pending suggestion or a comment', () => {
    // The section's children as the full document has them: pending insertions, marks, the comment.
    const a = documentA();
    const full = (find(a, (n) => n.type.name === 'liveSection').node.content.toJSON() ?? []) as JSONContent[];
    expect(leaks(parsed(full).nodes, [SUGGESTION, PERSON, THREAD]).length).toBeGreaterThan(0);
    const out = substituteEmbeds(host, { [EMBEDDED]: { content: full } });
    const nodes: PMNode[] = [];
    out.forEach((c) => nodes.push(c));
    expect(leaks(nodes, [SUGGESTION, PERSON, THREAD])).toEqual([]);
    expect(out.textContent).not.toContain(CANARY);
    expect(out.textContent).not.toContain(PERSON_CANARY);
    expect(docToMarkdown(out)).not.toContain(CANARY);
  });

  it('refuses content that isn\'t blocks a live section can hold: no section, no embed, no document, so embeds never chain', () => {
    const bad: unknown[] = [
      [{ type: 'sectionEmbed', attrs: { sectionId: EMBEDDED_2 } }],
      [{ type: 'liveSection', attrs: { sectionId: EMBEDDED_2 }, content: [{ type: 'paragraph' }] }],
      [{ type: 'doc', content: [{ type: 'paragraph' }] }],
      [{ type: 'listItem', content: [{ type: 'paragraph' }] }],
      [{ type: 'text', text: 'loose' }],
      [{ type: 'script' }],
      [{ type: 'callout', content: [{ type: 'sectionEmbed', attrs: { sectionId: EMBEDDED_2 } }] }],
      [{ type: 'paragraph', content: [{ type: 'paragraph' }] }],
      [{ type: '__proto__' }],
      [null],
      'not an array',
      { 0: { type: 'paragraph' } },
    ];
    for (const content of bad) {
      expect(() => substituteEmbeds(host, { [EMBEDDED]: { content } as EmbedContent }), JSON.stringify(content)).toThrow(InvalidEmbedError);
    }
  });

  it('reads only the entry\'s own properties, and leaves a pending embed out while it substitutes one pending deletion', () => {
    const inherited = Object.create({ [EMBEDDED]: fromA }) as Record<string, EmbedContent>;
    expect(substituteEmbeds(host, inherited).child(1).textContent).toBe(EMBED_UNAVAILABLE_TEXT);
    const tr = stateOf(host).tr;
    const [first, second] = embedsOf(host);
    tr.setNodeAttribute(first!.pos, 'suggestion', { id: SUGGESTION, op: 'insert' });
    tr.setNodeAttribute(second!.pos, 'suggestion', { id: SUGGESTION, op: 'delete' });
    const out = substituteEmbeds(tr.doc, { [EMBEDDED]: fromA, [EMBEDDED_2]: fromA });
    expect(out.textContent).toBe(`BB's own section.Starter costs twelve dollars.Pro costs forty dollars.${EMBED_UNAVAILABLE_TEXT}End.`);
  });

  it('returns the reader view itself for a document without embeds', () => {
    const d = doc(RICH);
    expect(substituteEmbeds(d, { [EMBEDDED]: fromA })).toBe(readerView(d));
  });
});
