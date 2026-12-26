import type { Node as PMNode, Slice } from '@tiptap/pm/model';
import { Editor } from '@tiptap/core';
import { EditorState } from '@tiptap/pm/state';
import type { EditorView } from '@tiptap/pm/view';
import { describe, expect, it } from 'vitest';
import { addCommentMark, arxticExtensions, arxticPastePlugin, buildProjection, listCommentThreads, sanitizePastedSlice } from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, hasSuggestions, rangeOf, schema, suggestionMarks } from './helpers.js';

const MD = `Before

<!-- live:${SECTION} -->

## Pricing

Starter costs $12.

<!-- /live -->

After`;

const sectionOf = (d: PMNode) => find(d, (n) => n.type.name === 'liveSection');
const sectionIds = (d: PMNode) => buildProjection(d).sections.map((s) => s.sectionId);

const fakeView = (state: EditorState, dragging: unknown = null) => ({ state, dragging }) as unknown as EditorView;

/** A document with a pending suggestion: "$12" deleted, "$15" inserted, and an inserted paragraph. */
function withSuggestion(base: PMNode): PMNode {
  const tr = EditorState.create({ schema, doc: base }).tr;
  const r = rangeOf(base, 'b4', '$12');
  tr.addMark(r.from, r.to, schema.marks['suggestionDelete']!.create({ suggestionId: SUGGESTION }));
  tr.insert(r.to, schema.text('$15', [schema.marks['suggestionInsert']!.create({ suggestionId: SUGGESTION })]));
  const p = find(tr.doc, (n) => n.attrs['id'] === 'b4');
  tr.insert(
    p.pos + p.node.nodeSize,
    schema.nodes['paragraph']!.create({ id: 'ins', suggestion: { id: SUGGESTION, op: 'insert' } }, schema.text('Pending')),
  );
  return tr.doc;
}

const THREAD = 'd0c00001-1111-4c3a-8d7e-000000000001';

/** `d` with a comment thread over "costs $12" (C19). */
function withComment(d: PMNode): PMNode {
  const state = EditorState.create({ schema, doc: d });
  const r = rangeOf(d, 'b4', 'costs $12');
  return state.apply(addCommentMark(state, THREAD, r.from, r.to)).doc;
}

const commentMarks = (n: PMNode | Slice) => {
  let count = 0;
  n.content.descendants((c) => {
    count += c.marks.filter((m) => m.type.name === 'comment').length;
    return true;
  });
  return count;
};

describe('sanitizePastedSlice', () => {
  const base = doc(MD);

  it('unwraps a whole pasted section into its content', () => {
    const { node, pos } = sectionOf(base);
    const slice = base.slice(pos, pos + node.nodeSize);
    const clean = sanitizePastedSlice(slice, schema);
    const types: string[] = [];
    clean.content.forEach((c) => types.push(c.type.name));
    expect(types).toEqual(['heading', 'paragraph']);
    expect([clean.openStart, clean.openEnd]).toEqual([0, 0]);
  });

  it('unwraps an open section and lowers the open depth, so the slice still fits', () => {
    // From inside the section's paragraph to inside "After".
    const from = rangeOf(base, 'b4', 'costs').from;
    const to = rangeOf(base, 'b5', 'After').from + 2;
    const slice = base.slice(from, to);
    expect(slice.openStart).toBe(2);
    const clean = sanitizePastedSlice(slice, schema);
    expect(clean.openStart).toBe(1);
    expect(clean.content.firstChild!.type.name).toBe('paragraph');
    // Paste it at the end of "Before".
    const at = rangeOf(base, 'b1', 'Before').to;
    const pasted = EditorState.create({ schema, doc: base }).tr.replace(at, at, clean).doc;
    pasted.check();
    expect(sectionIds(pasted)).toEqual([SECTION]);
  });

  it('pastes the accepted view: no suggestion marks or block suggestions', () => {
    const pending = withSuggestion(base);
    const { node, pos } = sectionOf(pending);
    const clean = sanitizePastedSlice(pending.slice(pos, pos + node.nodeSize), schema);
    const texts: string[] = [];
    clean.content.forEach((c) => texts.push(c.textContent));
    expect(texts).toEqual(['Pricing', 'Starter costs $12.']);
    clean.content.forEach((c) => expect(hasSuggestions(c)).toBe(false));
  });

  it('treats suggested inline atoms like text: a pending mention goes, a pending line-break deletion stays', () => {
    const p = schema.nodes['paragraph']!.create(null, [
      schema.text('a'),
      schema.nodes['mention']!.create({ kind: 'user', id: 'u1', label: 'Ada', suggestion: { id: SUGGESTION, op: 'insert' } }),
      schema.nodes['hardBreak']!.create({ suggestion: { id: SUGGESTION, op: 'delete' } }),
      schema.text('b'),
    ]);
    const d = schema.nodes['doc']!.create(null, [p]);
    const clean = sanitizePastedSlice(d.slice(0, d.content.size), schema);
    const para = clean.content.firstChild!;
    expect(para.childCount).toBe(3);
    expect(para.child(1).type.name).toBe('hardBreak');
    expect(para.child(1).attrs['suggestion']).toBeNull();
    expect(hasSuggestions(para)).toBe(false);
  });

  it('drops comment marks, so a pasted copy never duplicates an anchor', () => {
    const commented = withComment(base);
    const { node, pos } = sectionOf(commented);
    const slice = commented.slice(pos, pos + node.nodeSize);
    expect(commentMarks(slice)).toBeGreaterThan(0);
    const clean = sanitizePastedSlice(slice, schema);
    expect(commentMarks(clean)).toBe(0);
    // A slice of commented text alone, inside a paragraph.
    const r = rangeOf(commented, 'b4', 'costs');
    const inline = sanitizePastedSlice(commented.slice(r.from, r.to), schema);
    expect(commentMarks(inline)).toBe(0);
    expect(inline.content.textBetween(0, inline.content.size)).toBe('costs');
  });

  it('returns the slice itself when there is nothing to change', () => {
    const slice = base.slice(rangeOf(base, 'b1', 'Before').from, rangeOf(base, 'b1', 'Before').to);
    expect(sanitizePastedSlice(slice, schema)).toBe(slice);
  });
});

/**
 * A headless editor's full plugin list (UniqueID, the paste rule and the rest of arxticExtensions()), in a state
 * of its own schema, as the SPA's editor has it.
 */
function editorState(d: PMNode): EditorState {
  // JSON content: a headless editor never needs a DOM.
  const editor = new Editor({ extensions: arxticExtensions(), content: d.toJSON() });
  // The editor stays alive: some plugins (Tiptap's paste rules) call back into it.
  return EditorState.create({ schema: editor.schema, doc: editor.state.doc, plugins: editor.extensionManager.plugins });
}

type DropProps = {
  handleDOMEvents?: { drop?: (view: EditorView, event: DragEvent) => boolean | void; paste?: (view: EditorView, event: ClipboardEvent) => boolean | void };
  transformPasted?: (slice: Slice, view: EditorView, plain: boolean) => Slice;
  handleDrop?: (view: EditorView, event: DragEvent, slice: Slice, moved: boolean) => boolean;
};

/**
 * ProseMirror's drop, step by step (prosemirror-view's editHandlers.drop): handleDOMEvents.drop, transformPasted
 * on the dragged slice, handleDrop, then one transaction that deletes the source on a move and inserts the
 * slice, applied with every plugin's appendTransaction. The drag began as a move (`dragging.move`, decided at
 * dragstart); `copyAtDrop` is a modifier key pressed at the drop.
 */
function drop(state: EditorState, from: number, to: number, at: number, opts: { move: boolean; copyAtDrop?: boolean; node?: boolean }) {
  const source = state.doc.slice(from, to);
  const parentElement = {};
  const view = { state, dragging: { slice: source, move: opts.move }, dom: { parentElement } } as unknown as EditorView;
  // ProseMirror marks every drag copyMove.
  const event = { dataTransfer: { effectAllowed: 'copyMove' }, defaultPrevented: false } as unknown as DragEvent;
  const props = state.plugins.map((p) => p.props as DropProps);
  for (const p of props) p.handleDOMEvents?.drop?.(view, event);
  let slice = source;
  for (const p of props) if (p.transformPasted) slice = p.transformPasted(slice, view, false);
  const moved = opts.move && !opts.copyAtDrop;
  for (const p of props) if (p.handleDrop?.(view, event, slice, moved)) return state;
  const tr = state.tr;
  if (moved) tr.delete(from, to);
  const pos = tr.mapping.map(at);
  if (slice.openStart === 0 && slice.openEnd === 0 && slice.content.childCount === 1) tr.replaceRangeWith(pos, pos, slice.content.firstChild!);
  else tr.replaceRange(pos, pos, slice);
  tr.setMeta('uiEvent', 'drop');
  return state.apply(tr);
}

/** A paste through the same plugins: handleDOMEvents.paste, transformPasted, then the replace. */
function paste(state: EditorState, slice: Slice, at: number) {
  const view = { state, dragging: null, dom: { parentElement: {} } } as unknown as EditorView;
  const props = state.plugins.map((p) => p.props as DropProps);
  for (const p of props) p.handleDOMEvents?.paste?.(view, {} as ClipboardEvent);
  let out = slice;
  for (const p of props) if (p.transformPasted) out = p.transformPasted(out, view, false);
  return state.apply(state.tr.replace(at, at, out).setMeta('uiEvent', 'paste'));
}

const blockIds = (d: PMNode) => buildProjection(d).blocks.map((b) => b.id);

describe('the paste rule, through the full plugin list', () => {
  const base = doc(MD);

  it('unwraps a pasted section and gives its blocks new IDs', () => {
    const state = editorState(base);
    const { node, pos } = sectionOf(state.doc);
    const next = paste(state, state.doc.slice(pos, pos + node.nodeSize), state.doc.content.size);
    next.doc.check();
    const p = buildProjection(next.doc);
    expect(p.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(p.duplicateSectionIds).toEqual([]);
    expect(new Set(blockIds(next.doc)).size).toBe(blockIds(next.doc).length);
  });

  it('moves a section with a drag, keeping it and its block IDs', () => {
    const state = editorState(withSuggestion(base));
    const { node, pos } = sectionOf(state.doc);
    const before = buildProjection(state.doc);
    const next = drop(state, pos, pos + node.nodeSize, state.doc.content.size, { move: true, node: true });
    next.doc.check();
    expect(next.doc.lastChild!.type.name).toBe('liveSection');
    const after = buildProjection(next.doc);
    expect(after.sections).toEqual(before.sections);
    expect(after.suggestions).toEqual(before.suggestions);
    expect([...blockIds(next.doc)].sort()).toEqual([...blockIds(state.doc)].sort());
  });

  it('moves text with a drag, keeping its suggestion and the block IDs', () => {
    const state = editorState(withSuggestion(base));
    const r = rangeOf(state.doc, 'b4', 'Starter');
    const at = rangeOf(state.doc, 'b5', 'After').to;
    const next = drop(state, r.from, r.to, at, { move: true });
    expect(find(next.doc, (n) => n.attrs['id'] === 'b5').node.textContent).toBe('AfterStarter');
    expect(suggestionMarks(next.doc)).toEqual(['delete:$12', 'insert:$15']);
    expect(blockIds(next.doc)).toEqual(blockIds(state.doc));
  });

  it('unwraps a section copied by a drag that began as a copy', () => {
    const state = editorState(withSuggestion(base));
    const { node, pos } = sectionOf(state.doc);
    const next = drop(state, pos, pos + node.nodeSize, state.doc.content.size, { move: false, node: true });
    next.doc.check();
    const p = buildProjection(next.doc);
    expect(p.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(p.duplicateSectionIds).toEqual([]);
    // The original keeps its suggestion; the copy is its accepted view, with new IDs.
    expect(p.suggestions).toEqual(buildProjection(state.doc).suggestions);
    expect(new Set(blockIds(next.doc)).size).toBe(blockIds(next.doc).length);
  });

  it('unwraps a section copied by a drag that began as a move (a modifier key at the drop)', () => {
    const state = editorState(withSuggestion(base));
    const { node, pos } = sectionOf(state.doc);
    const next = drop(state, pos, pos + node.nodeSize, state.doc.content.size, { move: true, copyAtDrop: true, node: true });
    next.doc.check();
    const p = buildProjection(next.doc);
    expect(p.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(p.duplicateSectionIds).toEqual([]);
    expect(p.suggestions).toEqual(buildProjection(state.doc).suggestions);
    expect(new Set(blockIds(next.doc)).size).toBe(blockIds(next.doc).length);
    const copy: string[] = [];
    for (let i = 3; i < next.doc.childCount; i++) copy.push(next.doc.child(i).textContent);
    expect(copy).toEqual(['Pricing', 'Starter costs $12.']);
  });

  it('strips suggestions only from copied text, not from the rest of its block', () => {
    const state = editorState(withSuggestion(base));
    const r = rangeOf(state.doc, 'b4', '$15');
    const at = rangeOf(state.doc, 'b5', 'After').to;
    const next = drop(state, r.from, r.to, at, { move: true, copyAtDrop: true });
    expect(suggestionMarks(next.doc)).toEqual(['delete:$12', 'insert:$15']);
    expect(find(next.doc, (n) => n.attrs['id'] === 'b5').node.textContent).toBe('After');
  });

  it('pastes commented text without its comment marks; the original keeps them', () => {
    const state = editorState(withComment(base));
    const r = rangeOf(state.doc, 'b4', 'costs $12');
    const at = rangeOf(state.doc, 'b5', 'After').to;
    const next = paste(state, state.doc.slice(r.from, r.to), at);
    expect(find(next.doc, (n) => n.attrs['id'] === 'b5').node.textContent).toBe('Aftercosts $12');
    expect(listCommentThreads(next.doc)).toEqual([{ threadId: THREAD, blocks: ['b4'], quote: 'costs $12' }]);
  });

  it('moves commented text with a drag, keeping its thread', () => {
    const state = editorState(withComment(base));
    const r = rangeOf(state.doc, 'b4', 'costs $12');
    const at = rangeOf(state.doc, 'b5', 'After').to;
    const next = drop(state, r.from, r.to, at, { move: true });
    expect(find(next.doc, (n) => n.attrs['id'] === 'b5').node.textContent).toBe('Aftercosts $12');
    expect(listCommentThreads(next.doc)).toEqual([{ threadId: THREAD, blocks: ['b5'], quote: 'costs $12' }]);
  });

  it('moves a commented section with a drag, keeping its thread; a copy by drag has none', () => {
    const state = editorState(withComment(base));
    const { node, pos } = sectionOf(state.doc);
    const moved = drop(state, pos, pos + node.nodeSize, state.doc.content.size, { move: true, node: true });
    expect(listCommentThreads(moved.doc)).toEqual(listCommentThreads(state.doc));
    for (const opts of [{ move: false }, { move: true, copyAtDrop: true }]) {
      const copied = drop(state, pos, pos + node.nodeSize, state.doc.content.size, { ...opts, node: true });
      copied.doc.check();
      expect(listCommentThreads(copied.doc)).toEqual(listCommentThreads(state.doc));
      expect(commentMarks(copied.doc)).toBe(commentMarks(state.doc));
    }
  });

  it('leaves ordinary transactions alone', () => {
    const state = editorState(base);
    const { node } = sectionOf(state.doc);
    const next = state.apply(state.tr.insert(state.doc.content.size, node));
    expect(sectionIds(next.doc)).toEqual([SECTION, SECTION]);
  });
});

describe('the paste plugin on its own', () => {
  const base = doc(MD);

  it('sanitizes pastes and drops from elsewhere', () => {
    const plugin = arxticPastePlugin();
    const state = EditorState.create({ schema, doc: base, plugins: [plugin] });
    const { node, pos } = sectionOf(base);
    const out = (plugin.props as unknown as DropProps).transformPasted!(base.slice(pos, pos + node.nodeSize), fakeView(state), false);
    expect(out.content.firstChild!.type.name).toBe('heading');
  });
});
