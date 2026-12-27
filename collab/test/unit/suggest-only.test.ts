// What a person who can only suggest may change (C20.3): the check on each of their updates.
import { randomUUID } from 'node:crypto';
import { beforeEach, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { splitBlock } from '@tiptap/pm/commands';
import { EditorState, TextSelection, type Transaction } from '@tiptap/pm/state';
import { assignBlockIds, getArxticSchema, markdownToDoc, suggestTransaction, writeNodeToYDoc, writeTransactionToYDoc, yDocToNode } from '@arxtic/doc-core';
import { SuggestOnly } from '../../src/suggest-only.js';

const schema = getArxticSchema();
const ADA = randomUUID();
const HERS = randomUUID();
const OTHERS = randomUUID();
const isHers = (id: unknown) => id === HERS;
const insertedBy = (suggestionId: string) => ({ suggestionInsert: { suggestionId } });
const deletedBy = (suggestionId: string) => ({ suggestionDelete: { suggestionId } });

const SECTION = '7c9e6679-7425-40de-944b-e07fc1f90ae7';
const TEXT = `# Plans

The starter plan costs **$12** a month.

<!-- live:${SECTION} -->

Prices were checked in May.

- one item
- two items

<!-- /live -->

| Plan | Price |
| --- | --- |
| Starter | $12 |

~~~
npm start
~~~

- [ ] ask Ada

The end.
`;

/** One person's copy of the document, and what they changed in it since `updates` was last taken. */
class Person {
  readonly ydoc = new Y.Doc();
  private readonly pending: Uint8Array[] = [];

  constructor(server: Y.Doc) {
    this.receive(server);
    this.ydoc.on('update', (update: Uint8Array, origin: unknown) => {
      if (origin !== 'server') this.pending.push(update);
    });
  }

  receive(server: Y.Doc): void {
    Y.applyUpdate(this.ydoc, Y.encodeStateAsUpdate(server, Y.encodeStateVector(this.ydoc)), 'server');
  }

  updates(): Uint8Array[] {
    return this.pending.splice(0);
  }

  /** The Y.XmlElement of the `n`th block at the top. */
  block(n: number): Y.XmlElement {
    return this.ydoc.getXmlFragment('default').get(n) as Y.XmlElement;
  }

  text(n: number): Y.XmlText {
    return this.block(n).get(0) as Y.XmlText;
  }
}

describe('SuggestOnly', () => {
  let server: Y.Doc;
  let ada: Person;
  let check: SuggestOnly;

  beforeEach(() => {
    server = new Y.Doc();
    writeNodeToYDoc(server, assignBlockIds(schema.nodeFromJSON(markdownToDoc(TEXT))));
    ada = new Person(server);
    check = new SuggestOnly(server);
    server.on('update', (update: Uint8Array) => check.follow(update));
  });

  /** Ada's changes, as the service takes them: checked, then applied. */
  const send = (): boolean => {
    for (const update of ada.updates()) {
      if (!check.allows(update, ADA, isHers)) return false;
      Y.applyUpdate(server, update);
    }
    return true;
  };
  const add = (block: Y.XmlElement) => ada.ydoc.getXmlFragment('default').insert(0, [block]);
  const wrapped = (name: string, attributes: Record<string, unknown>) => {
    const block = new Y.XmlElement(name);
    for (const [key, value] of Object.entries(attributes)) block.setAttribute(key, value as string);
    block.insert(0, [paragraph('Buy now.', {})]);
    return block;
  };
  const paragraph = (text: string, attributes: Record<string, unknown>, format: Record<string, unknown> = {}) => {
    const p = new Y.XmlElement('paragraph');
    const t = new Y.XmlText();
    p.insert(0, [t]);
    t.insert(0, text, format);
    p.setAttribute('id', randomUUID());
    for (const [key, value] of Object.entries(attributes)) p.setAttribute(key, value as string);
    return p;
  };

  it.each<[string, () => void]>([
    ['text under her suggestion', () => ada.text(1).insert(4, 'new ', insertedBy(HERS))],
    ['a block her suggestion adds', () => ada.ydoc.getXmlFragment('default').insert(1, [paragraph('A new one.', { suggestion: { id: HERS, op: 'insert' } })])],
    ['text marked for removal', () => ada.text(1).format(4, 7, deletedBy(HERS))],
    ['a block marked for removal', () => ada.block(1).setAttribute('suggestion', { id: HERS, op: 'delete' } as never)],
  ])('lets %s through, and taking it back', (_, change) => {
    const before = yDocToNode(server).toJSON();
    const undo = new Y.UndoManager(ada.ydoc.getXmlFragment('default'));
    change();
    expect(send()).toBe(true);
    undo.undo();
    expect(send()).toBe(true);
    expect(yDocToNode(server).toJSON()).toEqual(before);
    undo.redo();
    expect(send()).toBe(true);
  });

  it.each<[string, () => void]>([
    ['typing', () => ada.text(1).insert(4, 'x')],
    ['deleting text', () => ada.text(1).delete(0, 4)],
    ['formatting', () => ada.text(1).format(4, 7, { bold: {} })],
    ['deleting a block', () => ada.ydoc.getXmlFragment('default').delete(1, 1)],
    ['a new block', () => ada.ydoc.getXmlFragment('default').push([paragraph('Hello.', {})])],
    ['a new block that only holds her text', () => ada.ydoc.getXmlFragment('default').push([paragraph('Hello.', {}, insertedBy(HERS))])],
    ['a block attribute', () => ada.block(0).setAttribute('level', 2 as never)],
    ["a block's ID", () => ada.block(1).setAttribute('id', randomUUID())],
    ['text that was there, claimed as hers', () => ada.text(1).format(4, 7, insertedBy(HERS))],
    ['a block that was there, claimed as hers', () => ada.block(1).setAttribute('suggestion', { id: HERS, op: 'insert' } as never)],
    ["text under someone else's suggestion", () => ada.text(1).insert(4, 'x', insertedBy(OTHERS))],
    ['a removal in someone else\'s name', () => ada.text(1).format(4, 7, deletedBy(OTHERS))],
    ['a comment', () => ada.text(1).format(4, 7, { 'comment--AbCdEf12': { threadId: randomUUID() } })],
    ['anything beside the content', () => ada.ydoc.getMap('other').set('a', 1)],
    // What the document doesn't hold as it was written loses its suggestion: it would read as accepted text.
    ['text of hers in a code block', () => ada.text(4).insert(0, 'rm -rf ', insertedBy(HERS))],
    ['an element the document has no name for', () => add(wrapped('aside', { suggestion: { id: HERS, op: 'insert' } }))],
    ['a list item outside a list', () => add(wrapped('listItem', { suggestion: { id: HERS, op: 'insert' } }))],
    ['a list item in a list', () => (ada.block(2).get(1) as Y.XmlElement).insert(0, [wrapped('listItem', { suggestion: { id: HERS, op: 'insert' } })])],
    ['a live section without a valid ID', () => add(wrapped('liveSection', { sectionId: 'x', suggestion: { id: HERS, op: 'insert' } }))],
    ['a live section', () => add(wrapped('liveSection', { sectionId: randomUUID(), suggestion: { id: HERS, op: 'insert' } }))],
    ['a live section with the ID of another', () => add(wrapped('liveSection', { sectionId: SECTION, suggestion: { id: HERS, op: 'insert' } }))],
    ['an embed that names no section', () => add(wrapped('sectionEmbed', { sectionId: 'x', suggestion: { id: HERS, op: 'insert' } }))],
  ])('refuses %s', (_, change) => {
    change();
    expect(send()).toBe(false);
  });

  it("refuses accepting her own suggestion, and changing someone else's", () => {
    ada.text(1).insert(4, 'hers ', insertedBy(HERS));
    expect(send()).toBe(true);
    server.transact(() => ((server.getXmlFragment('default').get(1) as Y.XmlElement).get(0) as Y.XmlText).insert(0, 'theirs ', insertedBy(OTHERS)));
    ada.receive(server);
    const marked = ada.text(1).toDelta().map((d: { insert: string }) => d.insert);
    expect(marked.slice(0, 3)).toEqual(['theirs ', 'The ', 'hers ']);
    for (const change of [() => ada.text(1).format(11, 5, { suggestionInsert: null }), () => ada.text(1).delete(0, 3), () => ada.text(1).format(0, 7, insertedBy(HERS))]) {
      ada = new Person(server);
      check = new SuggestOnly(server);
      change();
      expect(send()).toBe(false);
    }
  });

  it('refuses an update that builds on what the service never got', () => {
    ada.text(1).insert(0, 'kept back', insertedBy(HERS));
    ada.updates();
    ada.text(1).insert(4, ' more', insertedBy(HERS));
    expect(send()).toBe(false);
  });

  it('lets everything the web app writes in suggesting mode through, while someone else edits', () => {
    // Seed 7 by default; ARXTIC_SUGGEST_SEED=<n> runs another sequence.
    let seed = Number(process.env['ARXTIC_SUGGEST_SEED'] ?? 7);
    const random = () => ((seed = (seed * 48271) % 2147483647) - 1) / 2147483646;
    const pick = <T>(xs: T[]) => xs[Math.floor(random() * xs.length)]!;
    /** A change someone makes at a random place, as the editor does. */
    const keystroke = (state: EditorState): Transaction | null => {
      const carets: number[] = [];
      state.doc.descendants((n, pos) => {
        if (n.isTextblock) for (let k = 0; k <= n.content.size; k++) carets.push(pos + 1 + k);
        return !n.isTextblock;
      });
      const pos = pick(carets);
      const $pos = state.doc.resolve(pos);
      switch (pick(['type', 'type', 'type', 'backspace', 'enter', 'bold', 'range'])) {
        case 'type':
          return state.tr.insert(pos, schema.text(pick(['x', 'new words ']), $pos.marks().filter((m) => !m.type.name.startsWith('suggestion'))));
        case 'backspace':
          return $pos.parentOffset > 0 ? state.tr.delete(pos - 1, pos) : null;
        case 'enter': {
          let tr: Transaction | null = null;
          splitBlock(state.apply(state.tr.setSelection(TextSelection.create(state.doc, pos))), (t) => (tr = t));
          return tr;
        }
        case 'bold':
          return $pos.parentOffset < $pos.parent.content.size ? state.tr.addMark(pos, Math.min(pos + 3, $pos.end()), schema.marks['bold']!.create()) : null;
        default:
          return state.tr.delete(pos, Math.min(pos + 1 + Math.floor(random() * 30), state.doc.content.size));
      }
    };
    const eve = new Person(server);
    let suggested = 0;
    for (let step = 0; step < 400; step++) {
      const state = EditorState.create({ schema, doc: yDocToNode(ada.ydoc) });
      const tr = keystroke(state);
      const result = tr?.docChanged ? suggestTransaction(state, tr, { suggestionId: HERS }) : null;
      if (result && 'tr' in result) {
        writeTransactionToYDoc(ada.ydoc, result.tr);
        suggested++;
      }
      // Eve edits before she sees it, in one step of four.
      if (step % 4 === 0) {
        const edit = keystroke(EditorState.create({ schema, doc: yDocToNode(eve.ydoc) }));
        if (edit?.docChanged) writeTransactionToYDoc(eve.ydoc, edit);
      }
      expect(send(), `step ${step}`).toBe(true);
      for (const update of eve.updates()) Y.applyUpdate(server, update);
      ada.receive(server);
      eve.receive(server);
    }
    expect(suggested).toBeGreaterThan(200);
  });
});
