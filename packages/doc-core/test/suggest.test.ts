// C20.2: human suggesting mode. Each case builds the transaction an editor would dispatch (ProseMirror's own commands
// for Enter, Backspace, Delete, marks and block types; replaceSelection for typing and pasting), rewrites it, and
// checks the two things that must always hold: the accepted view is unchanged (a suggestion changes nothing until it
// is accepted), and accepting the suggestion gives what the person typed.
import type { Node as PMNode } from '@tiptap/pm/model';
import { Fragment, Slice } from '@tiptap/pm/model';
import { chainCommands, deleteSelection, joinBackward, selectNodeBackward, setBlockType, splitBlock, toggleMark } from '@tiptap/pm/commands';
import { splitListItem } from '@tiptap/pm/schema-list';
import { EditorState, NodeSelection, TextSelection, type Command, type Transaction } from '@tiptap/pm/state';
import { addRowAfter } from '@tiptap/pm/tables';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import {
  acceptedView,
  addCommentMark,
  applyWhiteboardOps,
  emptyWhiteboard,
  parseWhiteboard,
  serializeWhiteboard,
  blockHash,
  buildProjection,
  docToMarkdown,
  resolveSuggestion,
  suggestTransaction,
  writeNodeToYDoc,
  writeTransactionToYDoc,
  yDocToNode,
  type SuggestRefusal,
} from '../src/index.js';
import { USER, seeded, suggestionCorpus } from './corpora.js';
import { SECTION, SUGGESTION, doc, find, rangeOf, schema, suggestionMarks } from './helpers.js';

const S = SUGGESTION;
const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';

const backspace = chainCommands(deleteSelection, joinBackward, selectNodeBackward);
const enter = splitBlock;
/** Backspace and Delete inside text: the browser edits the text, and ProseMirror reads it back as this step. */
const backspaceChar = (state: EditorState) => state.tr.delete(state.selection.head - 1, state.selection.head);
const deleteChar = (state: EditorState) => state.tr.delete(state.selection.head, state.selection.head + 1);

/** The transaction a command would dispatch. */
function run(state: EditorState, command: Command): Transaction {
  let out: Transaction | null = null;
  expect(command(state, (tr) => (out = tr))).toBe(true);
  return out!;
}

const at = (d: PMNode, pos: number) => EditorState.create({ schema, doc: d, selection: TextSelection.create(d, pos) });
const selecting = (d: PMNode, from: number, to: number) => EditorState.create({ schema, doc: d, selection: TextSelection.create(d, from, to) });
const type = (state: EditorState, text: string) => state.tr.insertText(text);

const md = (d: PMNode) => docToMarkdown(d);
const resolved = (d: PMNode, action: 'accept' | 'reject', id = S) => {
  const state = EditorState.create({ schema, doc: d });
  return state.apply(resolveSuggestion(state, id, action).tr).doc;
};

/**
 * Rewrites `tr` as suggestion `id`, applies it, and checks the invariants: the result fits the schema, the accepted
 * view is unchanged, accepting gives what the person typed (unless typed text took a suggestion mark from where it
 * was typed, which the rewrite replaces), and rejecting gives what rejecting gave before.
 */
function suggest(state: EditorState, tr: Transaction, id = S, opts: { typedInsideMark?: boolean } = {}): EditorState {
  const result = suggestTransaction(state, tr, { suggestionId: id });
  if ('refused' in result) throw new Error(`refused: ${result.refused}`);
  const next = state.apply(result.tr);
  next.doc.check();
  expect(md(acceptedView(next.doc))).toBe(md(acceptedView(state.doc)));
  if (!opts.typedInsideMark) expect(md(resolved(next.doc, 'accept', id))).toBe(md(resolved(tr.doc, 'accept', id)));
  expect(md(resolved(next.doc, 'reject', id))).toBe(md(resolved(state.doc, 'reject', id)));
  return next;
}

function refusal(state: EditorState, tr: Transaction, id = S): SuggestRefusal {
  const result = suggestTransaction(state, tr, { suggestionId: id });
  expect('refused' in result).toBe(true);
  return (result as { refused: SuggestRefusal }).refused;
}

/** Block-level suggestion attributes, in document order: `op:text`. */
const blockOps = (d: PMNode) => {
  const out: string[] = [];
  d.descendants((n) => {
    const s = n.attrs['suggestion'] as { op: string } | null | undefined;
    if (s && !n.isInline) out.push(`${s.op}:${n.textContent}`);
    return true;
  });
  return out;
};

const ids = (d: PMNode) => buildProjection(d).blocks.map((b) => b.id);

describe('suggestTransaction: typing', () => {
  const base = doc('The quick brown fox.');

  it('marks typed text as inserted, leaving the accepted view alone, with the cursor after it', () => {
    const state = at(base, rangeOf(base, 'b1', 'brown').from);
    const next = suggest(state, type(state, 'very '));
    expect(suggestionMarks(next.doc)).toEqual(['insert:very ']);
    expect(next.selection.from).toBe(rangeOf(base, 'b1', 'brown').from + 5);
  });

  it('extends its own insertion keystroke by keystroke, at its edge (the mark is added explicitly)', () => {
    let state = at(base, rangeOf(base, 'b1', 'brown').from);
    for (const ch of 'very ') state = suggest(state, type(state, ch));
    expect(suggestionMarks(state.doc)).toEqual(['insert:very ']);
  });

  it('replaces a selection: the old text kept as deleted, the new text after it', () => {
    const r = rangeOf(base, 'b1', 'quick');
    const state = selecting(base, r.from, r.to);
    const next = suggest(state, type(state, 'slow'));
    expect(suggestionMarks(next.doc)).toEqual(['delete:quick', 'insert:slow']);
    expect(next.selection.from).toBe(r.to + 4);
    expect(md(resolved(next.doc, 'accept'))).toBe('The slow brown fox.\n');
  });

  it('types inside its own pending deletion', () => {
    const r = rangeOf(base, 'b1', 'quick');
    let state = selecting(base, r.from, r.to);
    state = suggest(state, state.tr.deleteSelection());
    // The editor's text takes the deletion mark from around it; the rewrite makes it an insertion.
    state = suggest(at(state.doc, r.from + 2), type(at(state.doc, r.from + 2), 'X'), S, { typedInsideMark: true });
    expect(suggestionMarks(state.doc)).toEqual(['delete:qu', 'insert:X', 'delete:ick']);
    expect(md(resolved(state.doc, 'accept'))).toBe('The X brown fox.\n');
  });

  it('types in an empty paragraph', () => {
    const withEmpty = schema.nodes['doc']!.create(null, [
      schema.nodes['paragraph']!.create({ id: 'p1' }, schema.text('First.')),
      schema.nodes['paragraph']!.create({ id: 'e1' }),
    ]);
    const state = at(withEmpty, 9);
    const next = suggest(state, type(state, 'New'));
    expect(suggestionMarks(next.doc)).toEqual(['insert:New']);
  });

  it('types a line break and pastes inline text and a mention as inserted', () => {
    let state = at(base, rangeOf(base, 'b1', 'fox').from);
    state = suggest(state, state.tr.replaceSelectionWith(schema.nodes['hardBreak']!.create()));
    const mention = schema.nodes['mention']!.create({ kind: 'user', id: USER, label: 'Ann' });
    state = suggest(state, state.tr.replaceSelection(new Slice(Fragment.from([schema.text('see '), mention]), 0, 0)));
    const atoms: unknown[] = [];
    state.doc.descendants((n) => {
      if (n.isInline && !n.isText) atoms.push(n.attrs['suggestion']);
      return true;
    });
    expect(atoms).toEqual([{ id: S, op: 'insert' }, { id: S, op: 'insert' }]);
    expect(suggestionMarks(state.doc)).toEqual(['insert:see ']);
  });

  it('turns a typed mention query into a mention: the query was its own insertion, so it really goes', () => {
    let state = at(base, rangeOf(base, 'b1', 'fox').from);
    state = suggest(state, type(state, '@an'));
    const end = state.selection.from;
    const mention = schema.nodes['mention']!.create({ kind: 'user', id: USER, label: 'Ann' });
    state = suggest(state, state.tr.replaceWith(end - 3, end, mention));
    expect(suggestionMarks(state.doc)).toEqual([]);
    expect(find(state.doc, (n) => n.type.name === 'mention').node.attrs['suggestion']).toEqual({ id: S, op: 'insert' });
  });

  it('carries the original transaction metadata, stored marks and scrolling', () => {
    const state = at(base, 5);
    const tr = type(state, 'x').setMeta('uiEvent', 'input').setMeta('custom', 7).scrollIntoView();
    const result = suggestTransaction(state, tr, { suggestionId: S });
    const out = (result as { tr: Transaction }).tr;
    expect(out.getMeta('uiEvent')).toBe('input');
    expect(out.getMeta('custom')).toBe(7);
    expect(out.scrolledIntoView).toBe(true);
  });
});

describe('suggestTransaction: deleting', () => {
  const base = doc('Alpha beta gamma.');

  it('Backspace keeps accepted text as deleted and moves the cursor before it, so the next one goes on', () => {
    let state = at(base, rangeOf(base, 'b1', 'beta').to);
    for (let k = 0; k < 4; k++) state = suggest(state, backspaceChar(state));
    expect(suggestionMarks(state.doc)).toEqual(['delete:beta']);
    expect(state.selection.from).toBe(rangeOf(base, 'b1', 'beta').from);
  });

  it('Delete keeps it as deleted and moves the cursor after it', () => {
    let state = at(base, rangeOf(base, 'b1', 'beta').from);
    for (let k = 0; k < 4; k++) state = suggest(state, deleteChar(state));
    expect(suggestionMarks(state.doc)).toEqual(['delete:beta']);
    expect(state.selection.from).toBe(rangeOf(base, 'b1', 'beta').to);
  });

  it('really deletes its own pending insertion', () => {
    let state = at(base, rangeOf(base, 'b1', 'gamma').from);
    state = suggest(state, type(state, 'new '));
    state = suggest(state, backspaceChar(state));
    state = suggest(state, backspaceChar(state));
    expect(suggestionMarks(state.doc)).toEqual(['insert:ne']);
    expect(state.doc.textContent).toBe('Alpha beta negamma.');
  });

  it('deletes a range of accepted text and its own insertion: the first kept, the second gone', () => {
    let state = at(base, rangeOf(base, 'b1', 'gamma').from);
    state = suggest(state, type(state, 'new '));
    const from = rangeOf(state.doc, 'b1', 'beta').from;
    state = selecting(state.doc, from, from + 'beta new '.length);
    state = suggest(state, state.tr.deleteSelection());
    expect(suggestionMarks(state.doc)).toEqual(['delete:beta ']);
    expect(state.doc.textContent).toBe('Alpha beta gamma.');
  });

  it('deletes an accepted mention and line break by their attribute', () => {
    const d = doc(`Hi @[Ann](arxtic-user:${USER})<br>there.`);
    const m = find(d, (n) => n.type.name === 'mention').pos;
    const state = selecting(d, m, m + 2);
    const next = suggest(state, state.tr.deleteSelection());
    const attrs: unknown[] = [];
    next.doc.descendants((n) => {
      if (n.isInline && !n.isText) attrs.push(n.attrs['suggestion']);
      return true;
    });
    expect(attrs).toEqual([{ id: S, op: 'delete' }, { id: S, op: 'delete' }]);
  });
});

describe('suggestTransaction: other suggestions', () => {
  /** "The quick brown fox." with another suggestion inserting " red" after "brown" and deleting "quick". */
  function withOther(): PMNode {
    const d = doc('The quick brown fox.');
    const tr = EditorState.create({ schema, doc: d }).tr;
    const q = rangeOf(d, 'b1', 'quick');
    tr.addMark(q.from, q.to, schema.marks['suggestionDelete']!.create({ suggestionId: OTHER }));
    tr.insert(rangeOf(d, 'b1', 'brown').to, schema.text(' red', [schema.marks['suggestionInsert']!.create({ suggestionId: OTHER })]));
    return tr.doc;
  }

  it('refuses typing inside another suggestion’s insertion or deletion', () => {
    const d = withOther();
    expect(refusal(at(d, rangeOf(d, 'b1', ' red').from + 2), type(at(d, rangeOf(d, 'b1', ' red').from + 2), 'x'))).toBe('inside-other-suggestion');
    expect(refusal(at(d, rangeOf(d, 'b1', 'quick').from + 2), type(at(d, rangeOf(d, 'b1', 'quick').from + 2), 'x'))).toBe('inside-other-suggestion');
  });

  it('refuses deleting its text', () => {
    const d = withOther();
    const r = rangeOf(d, 'b1', 'quick');
    expect(refusal(selecting(d, r.from, r.to), selecting(d, r.from, r.to).tr.deleteSelection())).toBe('inside-other-suggestion');
    const s = at(d, rangeOf(d, 'b1', ' red').to);
    expect(refusal(s, backspaceChar(s))).toBe('inside-other-suggestion');
  });

  it('allows typing at the edge of its insertion: that is outside it', () => {
    const d = withOther();
    const state = at(d, rangeOf(d, 'b1', ' red').to);
    const next = suggest(state, type(state, '!'));
    expect(suggestionMarks(next.doc)).toEqual(['delete:quick', 'insert: red', 'insert:!']);
  });

  it('allows typing next to it, in the same block, and both stay resolvable on their own', () => {
    const d = withOther();
    let state = at(d, rangeOf(d, 'b1', 'fox').from);
    state = suggest(state, type(state, 'big '));
    const accepted = resolved(state.doc, 'accept', OTHER);
    expect(md(resolved(accepted, 'accept'))).toBe('The  brown red big fox.\n');
    expect(md(resolved(resolved(state.doc, 'reject', OTHER), 'reject'))).toBe('The quick brown fox.\n');
  });

  it('refuses editing a block another suggestion inserts, and splitting one that holds another suggestion', () => {
    const d = doc('Kept.');
    const tr = EditorState.create({ schema, doc: d }).tr.insert(
      d.content.size,
      schema.nodes['paragraph']!.create({ id: 'x1', suggestion: { id: OTHER, op: 'insert' } }, schema.text('Theirs.')),
    );
    const s = at(tr.doc, rangeOf(tr.doc, 'x1', 'Theirs').from + 2);
    expect(refusal(s, type(s, 'x'))).toBe('inside-other-suggestion');
    const o = withOther();
    const mid = at(o, rangeOf(o, 'b1', 'fox').from);
    expect(refusal(mid, run(mid, enter))).toBe('inside-other-suggestion');
    // Enter at the end of that block adds a block and leaves it alone.
    const end = at(o, o.content.size - 1);
    const next = suggest(end, run(end, enter));
    expect(blockOps(next.doc)).toEqual(['insert:']);
  });
});

describe('suggestTransaction: blocks', () => {
  const base = doc('First paragraph.\n\nSecond paragraph.');

  it('Enter at the end adds a pending block with a fresh ID, and typing in it is ordinary text', () => {
    let state = at(base, rangeOf(base, 'b1', 'First paragraph.').to);
    state = suggest(state, run(state, enter));
    expect(blockOps(state.doc)).toEqual(['insert:']);
    const added = state.doc.child(1);
    expect(added.attrs['id']).not.toBe('b1');
    expect(state.selection.$from.parent).toBe(added);
    state = suggest(state, type(state, 'Added.'));
    expect(blockOps(state.doc)).toEqual(['insert:Added.']);
    expect(suggestionMarks(state.doc)).toEqual([]);
    expect(md(resolved(state.doc, 'accept'))).toBe('First paragraph.\n\nAdded.\n\nSecond paragraph.\n');
  });

  it('Enter at the start adds an empty pending block before, and leaves the block alone', () => {
    const state = at(base, 1);
    const next = suggest(state, run(state, enter));
    expect(blockOps(next.doc)).toEqual(['insert:']);
    expect(next.doc.child(1).attrs['id']).toBe('b1');
    expect(next.doc.child(1).attrs['suggestion']).toBeNull();
  });

  it('Enter mid-text is a structural replace: the old block deleted with its ID, the halves inserted', () => {
    const state = at(base, rangeOf(base, 'b1', 'paragraph').from);
    const next = suggest(state, run(state, enter));
    expect(blockOps(next.doc)).toEqual(['delete:First paragraph.', 'insert:First ', 'insert:paragraph.']);
    expect(next.doc.child(0).attrs['id']).toBe('b1');
    expect(new Set(ids(resolved(next.doc, 'accept'))).size).toBe(3);
    expect(next.selection.$from.parent.textContent).toBe('paragraph.');
    expect(next.selection.$from.parentOffset).toBe(0);
  });

  it('a join (Backspace at the start of a block) replaces both', () => {
    const state = at(base, rangeOf(base, 'b2', 'Second').from);
    const next = suggest(state, run(state, backspace));
    expect(blockOps(next.doc)).toEqual(['delete:First paragraph.', 'delete:Second paragraph.', 'insert:First paragraph.Second paragraph.']);
  });

  it('a formatting change replaces the block', () => {
    const r = rangeOf(base, 'b1', 'First');
    const state = selecting(base, r.from, r.to);
    const next = suggest(state, run(state, toggleMark(schema.marks['bold']!)));
    expect(blockOps(next.doc)).toEqual(['delete:First paragraph.', 'insert:First paragraph.']);
    expect(md(resolved(next.doc, 'accept'))).toBe('**First** paragraph.\n\nSecond paragraph.\n');
  });

  it('a node-attribute change (a heading level) replaces the block', () => {
    const state = at(base, 3);
    const next = suggest(state, run(state, setBlockType(schema.nodes['heading']!, { level: 2 })));
    expect(blockOps(next.doc)).toEqual(['delete:First paragraph.', 'insert:First paragraph.']);
    expect(md(resolved(next.doc, 'accept'))).toBe('## First paragraph.\n\nSecond paragraph.\n');
  });

  it('a task checked replaces its list', () => {
    const d = doc('- [ ] one\n- [ ] two');
    const item = find(d, (n) => n.type.name === 'taskItem');
    const state = at(d, item.pos + 3);
    const next = suggest(state, state.tr.setNodeMarkup(item.pos, undefined, { ...item.node.attrs, checked: true }));
    expect(blockOps(next.doc)).toEqual(['delete:onetwo', 'insert:onetwo']);
    expect(md(resolved(next.doc, 'accept'))).toBe('- [x] one\n- [ ] two\n');
  });

  it('a whiteboard drawn on replaces the board, and accepting keeps the drawing', () => {
    const scene = serializeWhiteboard(emptyWhiteboard());
    const d = doc(`Intro.\n\n\`\`\`whiteboard\n${scene}\n\`\`\``);
    const board = find(d, (n) => n.type.name === 'whiteboard');
    const drawn = serializeWhiteboard(
      applyWhiteboardOps(parseWhiteboard(scene), [{ op: 'add', items: [{ id: 'n1', k: 'note', c: 'yellow', x: 10, y: 10, w: 200, h: 120, t: 'Ship it' }] }]),
    );
    const state = at(d, 2);
    const next = suggest(state, state.tr.setNodeMarkup(board.pos, undefined, { ...board.node.attrs, scene: drawn }));
    expect(blockOps(next.doc)).toEqual(['delete:', 'insert:']);
    expect(md(resolved(next.doc, 'accept'))).toContain('"t":"Ship it"');
    expect(md(resolved(next.doc, 'reject'))).not.toContain('Ship it');
  });

  it('types in a table cell and a list item word by word', () => {
    const d = doc('| a | b |\n| --- | --- |\n| cell | x |\n\n- item one\n- item two');
    let state = at(d, rangeOf(d, buildProjection(d).blocks[0]!.id, 'cell').to);
    state = suggest(state, type(state, 's'));
    state = at(state.doc, rangeOf(state.doc, buildProjection(d).blocks[1]!.id, 'two').from);
    state = suggest(state, type(state, 'number '));
    expect(suggestionMarks(state.doc)).toEqual(['insert:s', 'insert:number ']);
    expect(blockOps(state.doc)).toEqual([]);
  });

  it('a table row added and a list item split replace their blocks', () => {
    const d = doc('| a | b |\n| --- | --- |\n| cell | x |\n\n- item one\n- item two');
    let state = at(d, rangeOf(d, buildProjection(d).blocks[0]!.id, 'cell').from);
    state = suggest(state, run(state, addRowAfter));
    expect(blockOps(state.doc).map((o) => o.split(':')[0])).toEqual(['delete', 'insert']);
    state = at(state.doc, rangeOf(state.doc, buildProjection(state.doc).blocks.find((b) => b.type === 'bulletList')!.id, 'one').from);
    state = suggest(state, run(state, splitListItem(schema.nodes['listItem']!)));
    expect(blockOps(state.doc).map((o) => o.split(':')[0])).toEqual(['delete', 'insert', 'delete', 'insert']);
    expect(md(resolved(state.doc, 'accept'))).toContain('\n- one\n- item two');
  });

  describe('an item or row that text alone does not make', () => {
    const text = (t: string) => ({ type: 'paragraph', content: t ? [{ type: 'text', text: t }] : [] });
    const image = { type: 'image', attrs: { id: 'shot', fileId: '0f8fad5b-d9cb-469f-a165-70867728950e', alt: 'The page' } };
    const steps = (...second: unknown[]) =>
      schema.nodeFromJSON({
        type: 'doc',
        content: [
          {
            type: 'orderedList',
            attrs: { id: 'steps' },
            content: [
              { type: 'listItem', content: [text('Open the page')] },
              { type: 'listItem', content: second },
            ],
          },
        ],
      });
    const items = (d: PMNode) => d.firstChild!.childCount;
    const pictures = (d: PMNode) => {
      let n = 0;
      acceptedView(d).descendants((c) => void (n += c.type.name === 'image' ? 1 : 0));
      return n;
    };

    it('keeps a step with a picture when its caption goes', () => {
      const d = steps(text('Caption'), image);
      const { from, to } = rangeOf(d, 'steps', 'Caption');
      const next = suggest(selecting(d, from, to), selecting(d, from, to).tr.deleteSelection());
      expect(suggestionMarks(next.doc)).toEqual(['delete:Caption']);
      const accepted = resolved(next.doc, 'accept');
      expect([items(accepted), pictures(accepted)]).toEqual([2, 1]);
    });

    it('keeps a step with only a picture while a caption is suggested, and when it is rejected', () => {
      const d = steps(text(''), image);
      const caption = find(d, (n) => n.isTextblock && !n.content.size).pos + 1;
      const next = suggest(at(d, caption), type(at(d, caption), 'Caption'));
      expect(pictures(next.doc)).toBe(1);
      const rejected = resolved(next.doc, 'reject');
      expect([items(rejected), pictures(rejected)]).toEqual([2, 1]);
    });

    it('replaces the list or table when an empty item is filled in or a row is cleared, so either answer keeps it', () => {
      const list = steps(text(''));
      const empty = find(list, (n) => n.isTextblock && !n.content.size).pos + 1;
      let state = suggest(at(list, empty), type(at(list, empty), 'P'));
      state = suggest(state, type(state, 'ress Save'));
      expect(blockOps(state.doc)).toEqual(['delete:Open the page', 'insert:Open the pagePress Save']);
      expect(items(resolved(state.doc, 'reject'))).toBe(2);

      const table = doc('| Plan | Price |\n| --- | --- |\n| Pro | |\n| Team | $30 |');
      const { from, to } = rangeOf(table, buildProjection(table).blocks[0]!.id, 'Pro');
      state = suggest(selecting(table, from, to), selecting(table, from, to).tr.deleteSelection());
      expect(blockOps(state.doc).map((o) => o.split(':')[0])).toEqual(['delete', 'insert']);
      expect(items(resolved(state.doc, 'accept'))).toBe(3);
    });
  });

  it('pastes blocks between blocks as pending blocks, and mid-text as a structural replace', () => {
    const pasted = new Slice(Fragment.from([doc('Pasted one.').child(0), doc('Pasted two.').child(0)]), 0, 0);
    // In an empty paragraph after the first one: the empty paragraph is replaced.
    let state = at(base, rangeOf(base, 'b1', 'First paragraph.').to);
    state = suggest(state, run(state, enter));
    state = suggest(state, state.tr.replaceSelection(pasted));
    expect(blockOps(state.doc)).toEqual(['insert:Pasted one.', 'insert:Pasted two.']);
    // In the middle of a paragraph.
    const mid = at(base, rangeOf(base, 'b2', 'paragraph').from);
    const next = suggest(mid, mid.tr.replaceSelection(pasted));
    expect(blockOps(next.doc)[0]).toBe('delete:Second paragraph.');
  });

  it('code: typing replaces the code block, then edits the new one as ordinary text', () => {
    const d = doc('```js\nconst a = 1;\n```');
    let state = at(d, 3);
    state = suggest(state, type(state, 'x'));
    expect(blockOps(state.doc)).toEqual(['delete:const a = 1;', 'insert:coxnst a = 1;']);
    state = suggest(state, type(state, 'y'));
    expect(blockOps(state.doc)).toEqual(['delete:const a = 1;', 'insert:coxynst a = 1;']);
  });

  it('refuses splitting a block it already deletes (unsupported); deleting it again changes nothing', () => {
    const d = doc(`Text.\n\n![chart](arxtic-file:${OTHER})\n\nMore.`);
    // Mark "More." deleted as a whole block, through a structural replace of it.
    let state = at(d, rangeOf(d, 'b3', 'More').from);
    state = suggest(state, run(selecting(state.doc, rangeOf(d, 'b3', 'More').from, rangeOf(d, 'b3', 'More').to), toggleMark(schema.marks['bold']!)));
    expect(blockOps(state.doc)).toEqual(['delete:More.', 'insert:More.']);
    const struck = rangeOf(state.doc, 'b3', 'More');
    expect(refusal(at(state.doc, struck.from + 2), run(at(state.doc, struck.from + 2), enter))).toBe('unsupported');
    expect(refusal(at(state.doc, struck.from), run(at(state.doc, struck.from), enter))).toBe('unsupported');
    const image = find(state.doc, (n) => n.type.name === 'image');
    const sel = EditorState.create({ schema, doc: state.doc, selection: NodeSelection.create(state.doc, image.pos) });
    const once = suggest(sel, sel.tr.deleteSelection());
    const p = find(once.doc, (n) => n.attrs['id'] === 'b3');
    const again = EditorState.create({ schema, doc: once.doc, selection: NodeSelection.create(once.doc, p.pos) });
    expect(blockOps(suggest(again, again.tr.deleteSelection()).doc)).toEqual(blockOps(once.doc));
  });

  it('deletes a whole block (a selected image) as a pending block deletion', () => {
    const d = doc(`Text.\n\n![chart](arxtic-file:${OTHER})\n\nMore.`);
    const image = find(d, (n) => n.type.name === 'image');
    const state = EditorState.create({ schema, doc: d, selection: NodeSelection.create(d, image.pos) });
    const next = suggest(state, state.tr.deleteSelection());
    expect(find(next.doc, (n) => n.type.name === 'image').node.attrs['suggestion']).toEqual({ id: S, op: 'delete' });
  });

  it('keeps comment marks on the text a structural replace moves', () => {
    const d = doc('Alpha beta gamma.');
    const r = rangeOf(d, 'b1', 'beta');
    const s0 = EditorState.create({ schema, doc: d });
    const commented = s0.apply(addCommentMark(s0, 'd0c00001-1111-4c3a-8d7e-000000000001', r.from, r.to)).doc;
    const state = at(commented, rangeOf(commented, 'b1', 'gamma').from);
    const next = suggest(state, run(state, enter));
    expect(buildProjection(resolved(next.doc, 'accept')).threads[0]!.quote).toBe('beta');
    expect(buildProjection(resolved(next.doc, 'reject')).threads[0]!.quote).toBe('beta');
  });
});

describe('suggestTransaction: live sections', () => {
  const MD = `Before.\n\n<!-- live:${SECTION} -->\n\n## Pricing\n\nStarter costs $12.\n\n<!-- /live -->\n\nAfter.`;
  const base = doc(MD);
  const section = () => find(base, (n) => n.type.name === 'liveSection');

  it('edits inside a section like anywhere else; Enter keeps the new block in the section', () => {
    let state = at(base, rangeOf(base, 'b4', '$12').from);
    state = suggest(state, type(state, 'only '));
    const p = find(state.doc, (n) => n.attrs['id'] === 'b4');
    state = at(state.doc, p.pos + p.node.nodeSize - 1);
    state = suggest(state, run(state, enter));
    expect(buildProjection(resolved(state.doc, 'accept')).sections[0]!.blocks).toHaveLength(3);
  });

  it('refuses deleting a section node, a deletion across its edge, and moving it', () => {
    const { node, pos } = section();
    const nodeSel = EditorState.create({ schema, doc: base, selection: NodeSelection.create(base, pos) });
    expect(refusal(nodeSel, nodeSel.tr.deleteSelection())).toBe('live-section-structure');
    const across = selecting(base, rangeOf(base, 'b1', 'Before').from + 2, rangeOf(base, 'b3', 'Pricing').from + 2);
    expect(refusal(across, across.tr.deleteSelection())).toBe('live-section-structure');
    const move = EditorState.create({ schema, doc: base }).tr.delete(pos, pos + node.nodeSize);
    move.insert(move.doc.content.size, node);
    expect(refusal(EditorState.create({ schema, doc: base }), move)).toBe('live-section-structure');
  });

  it('refuses wrapping blocks in a new section and unwrapping one', () => {
    const { node, pos } = section();
    const state = EditorState.create({ schema, doc: base });
    expect(refusal(state, state.tr.replaceWith(pos, pos + node.nodeSize, node.content))).toBe('live-section-structure');
    const wrap = schema.nodes['liveSection']!.create({ sectionId: OTHER, id: 'ls2' }, base.child(0));
    expect(refusal(state, state.tr.replaceWith(0, base.child(0).nodeSize, wrap))).toBe('live-section-structure');
  });
});

describe('suggestTransaction: what it leaves alone', () => {
  const base = doc('Text.');

  it('never converts a remote (y-sync$) or server transaction, or one that changes nothing', () => {
    const state = at(base, 2);
    const remote = type(state, 'x').setMeta('y-sync$', { isChangeOrigin: true });
    expect(suggestTransaction(state, remote, { suggestionId: S })).toEqual({ tr: remote });
    const server = type(state, 'x').setMeta('addToHistory', false);
    expect(suggestTransaction(state, server, { suggestionId: S })).toEqual({ tr: server });
    const selection = state.tr.setSelection(TextSelection.create(base, 3));
    expect(suggestTransaction(state, selection, { suggestionId: S })).toEqual({ tr: selection });
  });

  it('throws on a suggestion ID that is not a lower-case UUID, or a transaction of another state', () => {
    const state = at(base, 2);
    expect(() => suggestTransaction(state, type(state, 'x'), { suggestionId: 'nope' })).toThrow(TypeError);
    const other = at(doc('Else.'), 2);
    expect(() => suggestTransaction(state, type(other, 'x'), { suggestionId: S })).toThrow(TypeError);
  });

  it('leaves block hashes alone until it is accepted', () => {
    const state = at(base, 3);
    const next = suggest(state, type(state, 'x'));
    expect(blockHash(next.doc.child(0))).toBe(blockHash(base.child(0)));
  });
});

describe('suggestTransaction: seeded sequences over the suggestion corpus', () => {
  /** Positions inside textblocks, where a caret can be. */
  const carets = (d: PMNode) => {
    const out: number[] = [];
    d.descendants((n, pos) => {
      if (n.isTextblock) for (let k = 0; k <= n.content.size; k++) out.push(pos + 1 + k);
      return !n.isTextblock;
    });
    return out;
  };
  /**
   * The document without list items and table rows that hold no text (their list or table keeps one): accepting a
   * suggestion that deletes an item's whole text removes the item (C3), where the editor's own deletion leaves it
   * empty.
   */
  const withoutEmptyItems = (d: PMNode): PMNode => {
    const strip = (n: PMNode): PMNode => {
      if (n.isLeaf || n.isTextblock) return n;
      const kids: PMNode[] = [];
      n.forEach((c) => {
        if (['listItem', 'taskItem', 'tableRow'].includes(c.type.name) && !c.textContent && n.childCount > 1) return;
        kids.push(strip(c));
      });
      return n.copy(Fragment.from(kids.length ? kids : [strip(n.firstChild!)]));
    };
    return strip(d);
  };

  /** Typed text takes the marks around it, except suggestion marks (those the rewrite decides). */
  const typed = (state: EditorState, pos: number, text: string) => {
    const marks = state.doc.resolve(pos).marks().filter((m) => !m.type.name.startsWith('suggestion'));
    const tr = state.tr.insert(pos, schema.text(text, marks));
    return tr.setSelection(TextSelection.create(tr.doc, pos + text.length));
  };

  // Seed 11 by default; ARXTIC_SUGGEST_SEED=<n> runs another sequence (60 seeds passed when this was written).
  it('keeps the accepted view, and accepting gives what was typed, through 15 keystrokes on every corpus document', () => {
    const random = seeded(Number(process.env['ARXTIC_SUGGEST_SEED'] ?? 11));
    const pick = <T,>(xs: T[]) => xs[Math.floor(random() * xs.length)]!;
    let done = 0;
    let refused = 0;
    for (const { name, doc: start } of suggestionCorpus()) {
      let state = EditorState.create({ schema, doc: start });
      for (let step = 0; step < 15; step++) {
        const pos = pick(carets(state.doc));
        const $pos = state.doc.resolve(pos);
        const op = pick(['type', 'type', 'backspace', 'delete', 'enter', 'bold', 'range']);
        let tr: Transaction | null = null;
        if (op === 'type') tr = typed(state, pos, pick(['x', 'new words ', '1']));
        else if (op === 'backspace' && $pos.parentOffset > 0) tr = state.tr.delete(pos - 1, pos);
        else if (op === 'delete' && $pos.parentOffset < $pos.parent.content.size) tr = state.tr.delete(pos, pos + 1);
        else if (op === 'enter') splitBlock(at(state.doc, pos), (t) => (tr = t));
        else if (op === 'bold' && $pos.parentOffset < $pos.parent.content.size) {
          tr = state.tr.addMark(pos, Math.min(pos + 3, $pos.end()), schema.marks['bold']!.create());
        } else if (op === 'range') {
          const to = Math.min(pos + 1 + Math.floor(random() * 30), state.doc.content.size);
          tr = state.tr.delete(pos, to);
        }
        if (!tr || !(tr as Transaction).docChanged) continue;
        const t = tr as Transaction;
        const result = suggestTransaction(state, t, { suggestionId: S });
        if ('refused' in result) {
          refused++;
          continue;
        }
        const next = state.apply(result.tr);
        next.doc.check();
        expect(md(acceptedView(next.doc)), `${name}: ${op} at ${pos}`).toBe(md(acceptedView(state.doc)));
        expect(md(withoutEmptyItems(resolved(next.doc, 'accept'))), `${name}: ${op} at ${pos}`).toBe(md(withoutEmptyItems(resolved(t.doc, 'accept'))));
        expect(md(resolved(next.doc, 'reject')), `${name}: ${op} at ${pos}`).toBe(md(resolved(state.doc, 'reject')));
        state = next;
        done++;
      }
    }
    expect(done).toBeGreaterThan(300);
    expect(refused).toBeGreaterThan(10);
  }, 120_000);
});

describe('suggestTransaction through Yjs', () => {
  it('undo (y-undo) works on the suggestion marks themselves, and a second person’s edit merges', () => {
    const base = doc('Alpha beta gamma.\n\nSecond.');
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, base);
    const origin = { local: true };
    const undo = new Y.UndoManager(ydoc.getXmlFragment('default'), { trackedOrigins: new Set([origin]), captureTimeout: 0 });
    const local = (f: (state: EditorState) => Transaction) => {
      const state = at(yDocToNode(ydoc), 1);
      const result = suggestTransaction(state, f(state), { suggestionId: S }) as { tr: Transaction };
      ydoc.transact(() => writeTransactionToYDoc(ydoc, result.tr), origin);
    };
    local((s) => s.tr.insertText('new ', rangeOf(s.doc, 'b1', 'gamma').from));
    local((s) => s.tr.delete(rangeOf(s.doc, 'b1', 'Alpha').from, rangeOf(s.doc, 'b1', 'Alpha').to));
    local((s) => run(at(s.doc, rangeOf(s.doc, 'b2', 'Second.').to), enter));
    expect(suggestionMarks(yDocToNode(ydoc))).toEqual(['delete:Alpha', 'insert:new ']);
    expect(blockOps(yDocToNode(ydoc))).toEqual(['insert:']);
    // Someone else types, untracked.
    const remote = new Y.Doc();
    Y.applyUpdate(remote, Y.encodeStateAsUpdate(ydoc));
    const rs = at(yDocToNode(remote), 1);
    writeTransactionToYDoc(remote, rs.tr.insertText('!', rangeOf(rs.doc, 'b2', 'Second').to));
    Y.applyUpdate(ydoc, Y.encodeStateAsUpdate(remote, Y.encodeStateVector(ydoc)));
    undo.undo();
    expect(blockOps(yDocToNode(ydoc))).toEqual([]);
    undo.undo();
    undo.undo();
    expect(suggestionMarks(yDocToNode(ydoc))).toEqual([]);
    expect(md(yDocToNode(ydoc))).toBe('Alpha beta gamma.\n\nSecond!.\n');
    undo.redo();
    expect(suggestionMarks(yDocToNode(ydoc))).toEqual(['insert:new ']);
  });
});
