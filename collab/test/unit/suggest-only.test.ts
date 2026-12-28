// What a person who can only suggest may change (C20.3): the check on each of their updates.
import { randomUUID } from 'node:crypto';
import { beforeEach, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { splitBlock } from '@tiptap/pm/commands';
import { EditorState, TextSelection, type Transaction } from '@tiptap/pm/state';
import { applyWhiteboardOps, assignBlockIds, emptyWhiteboard, getArxticSchema, markdownToDoc, serializeWhiteboard, suggestTransaction, writeNodeToYDoc, writeTransactionToYDoc, yDocToNode } from '@arxtic/doc-core';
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
  /** An element of hers around others. */
  const holding = (name: string, ...content: (Y.XmlElement | Y.XmlText)[]) => {
    const element = new Y.XmlElement(name);
    element.setAttribute('suggestion', { id: HERS, op: 'insert' } as never);
    element.insert(0, content);
    return element;
  };
  const withAttribute = (element: Y.XmlElement, key: string, value: unknown) => {
    element.setAttribute(key, value as string);
    return element;
  };
  const wrappedEmbed = () => withAttribute(holding('sectionEmbed'), 'sectionId', randomUUID());
  const section = (sectionId: string) => wrapped('liveSection', { sectionId, suggestion: { id: HERS, op: 'insert' } });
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
    ['a line break her suggestion adds', () => ada.block(1).insert(1, [holding('hardBreak')])],
    ['a table her suggestion adds', () => ada.ydoc.getXmlFragment('default').insert(1, [holding('table', holding('tableRow', holding('tableCell', holding('paragraph'))))])],
    ['an embed her suggestion adds', () => ada.ydoc.getXmlFragment('default').insert(1, [wrappedEmbed()])],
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
    ['empty text where the document has no text', () => ada.block(2).insert(0, [new Y.XmlText()])],
    ['a list item in a list', () => (ada.block(2).get(1) as Y.XmlElement).insert(0, [wrapped('listItem', { suggestion: { id: HERS, op: 'insert' } })])],
    ['a live section without a valid ID', () => add(wrapped('liveSection', { sectionId: 'x', suggestion: { id: HERS, op: 'insert' } }))],
    ['a live section', () => add(wrapped('liveSection', { sectionId: randomUUID(), suggestion: { id: HERS, op: 'insert' } }))],
    ['a live section with the ID of another', () => add(wrapped('liveSection', { sectionId: SECTION, suggestion: { id: HERS, op: 'insert' } }))],
    ['an embed that names no section', () => add(wrapped('sectionEmbed', { sectionId: 'x', suggestion: { id: HERS, op: 'insert' } }))],
    ['a live section in an element of hers', () => add(holding('aside', section(SECTION)))],
    ['a live section in a document of hers', () => add(holding('doc', section(SECTION)))],
    ['a live section in a live section', () => ada.block(2).insert(0, [holding('aside', section(randomUUID()))])],
    // An editor shows a block only when the schema holds it just as it is written.
    ['an element of hers with no name in the document, around her own block', () => add(holding('aside', holding('paragraph')))],
    ['an element of hers that no document has at its top', () => add(holding('detailsContent', holding('paragraph')))],
    ['an embed in a live section', () => ada.block(2).insert(0, [wrappedEmbed()])],
    ['a rule in a paragraph', () => ada.block(1).insert(1, [holding('horizontalRule')])],
    ['a rule in a code block', () => ada.block(4).insert(1, [holding('horizontalRule')])],
    ['text of hers with a mark the document has no name for', () => ada.text(1).insert(4, 'x', { ...insertedBy(HERS), blink: {} })],
    ['an attribute of hers that is no value of its kind', () => add(withAttribute(holding('orderedList', holding('listItem', holding('paragraph'))), 'start', { toString: 1 }))],
    ['a table cell of hers that is a million columns wide', () => add(holding('table', holding('tableRow', withAttribute(holding('tableCell', holding('paragraph')), 'colspan', 1e6))))],
    ['a removal of a block in a block', () => ((ada.block(2).get(1) as Y.XmlElement).get(0) as Y.XmlElement).setAttribute('suggestion', { id: HERS, op: 'delete' } as never)],
    ['an attribute of text', () => ada.text(1).setAttribute('x', 'y')],
    ['something else than text, as text of hers', () => ada.text(1).insertEmbed(4, { a: 1 }, insertedBy(HERS))],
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

  it('lets her go on next to a block that did not fit before', () => {
    server.transact(() => (server.getXmlFragment('default').get(4) as Y.XmlElement).insert(1, [new Y.XmlElement('horizontalRule')]));
    ada.receive(server);
    ada.text(1).insert(4, 'new ', insertedBy(HERS));
    ada.block(4).setAttribute('suggestion', { id: HERS, op: 'delete' } as never);
    expect(send()).toBe(true);
  });

  it("refuses a whiteboard's scene that loses against the current one but would be merged into it", () => {
    const scene = (id: string, t: string) => serializeWhiteboard(applyWhiteboardOps(emptyWhiteboard(), [{ op: 'add', items: [{ id, k: 'text', c: 'ink', z: 1, x: 1, y: 1, t }] }]));
    const board = new Y.XmlElement('whiteboard');
    board.setAttribute('scene', scene('a', 'Ours'));
    server.getXmlFragment('default').insert(1, [board]);
    ada = new Person(server);
    // Yjs keeps the value of the higher client ID; without `gc`, the other one is sent too.
    ada.ydoc.clientID = 1;
    ada.ydoc.gc = false;
    ada.ydoc.transact((tr) => new Y.Item(Y.createID(1, 0), null, null, null, null, ada.block(1) as never, 'scene', new Y.ContentAny([scene('b', 'Hers')])).integrate(tr, 0));
    expect(ada.block(1).getAttribute('scene')).toBe(board.getAttribute('scene'));
    expect(send()).toBe(false);
  });

  describe("the editor's records of what a structural change moved", () => {
    const MOVES = '__tiptap_position_migrations:root:default';
    /** A suggestion of Ada's with a record as y-tiptap writes one: the first characters of a text are now in another. */
    const move = (edit: (record: Record<string, unknown>) => void = () => undefined, key?: string) =>
      ada.ydoc.transact(() => {
        const from = (ada.text(1)._start as Y.Item).id;
        ada.ydoc.getXmlFragment('default').insert(1, [paragraph('A new one.', { suggestion: { id: HERS, op: 'insert' } })]);
        const { clientID: client, store } = ada.ydoc;
        const to = ada.text(1);
        const clock = Y.getState(store, client);
        const record: Record<string, unknown> = {
          version: 1,
          client,
          clock,
          seen: [...Y.decodeStateVector(Y.encodeStateVector(ada.ydoc))],
          transfers: [
            { source: { client: from.client, clock: from.clock, length: 4 }, target: { client, clock: (to._start as Y.Item).id.clock, type: { client, clock: to._item!.id.clock } } },
            { source: { client: from.client, clock: from.clock, length: 1, boundary: 'start' }, target: { client, clock: ada.block(1)._item!.id.clock, type: null, tname: 'default', assoc: -1, boundary: 'start' } },
            { source: { client: from.client, clock: from.clock + 4, length: 2 }, target: null },
          ],
        };
        edit(record);
        ada.ydoc.getMap(MOVES).set(key ?? `${client}:${clock}`, record);
      });
    const transfer = (change: { source?: object; target?: object }) => (record: Record<string, unknown>) => {
      const [first, ...rest] = record['transfers'] as { source: object; target: object }[];
      record['transfers'] = [{ source: { ...first!.source, ...change.source }, target: { ...first!.target, ...change.target } }, ...rest];
    };

    it('lets them through, also a second one', () => {
      move();
      expect(send()).toBe(true);
      move();
      expect(send()).toBe(true);
    });

    it.each<[string, () => void]>([
      ['no record', () => ada.ydoc.getMap(MOVES).set(`${ada.ydoc.clientID}:0`, 5)],
      ['one under another name', () => move(undefined, '1:0')],
      ['one of another client', () => move((record) => (record['client'] = 1))],
      ['one without a list', () => move((record) => (record['transfers'] = 1))],
      ['one that has seen something else', () => move((record) => (record['seen'] = [5]))],
      ['one that has seen what the document does not have', () => move((record) => (record['seen'] = [[1, 1e9]]))],
      ['one that has seen a client twice', () => move((record) => (record['seen'] = [...(record['seen'] as unknown[]), ...(record['seen'] as unknown[])]))],
      ['one with more in it', () => move((record) => (record['more'] = 1))],
      ['characters the document does not have', () => move(transfer({ source: { length: 1e9 } }))],
      ['a place the document does not have', () => move(transfer({ target: { clock: 1e9 } }))],
      ['a place outside the content', () => move(transfer({ target: { tname: 'other' } }))],
      ['the same characters again and again', () => move((record) => (record['transfers'] = Array.from({ length: 1000 }, () => (record['transfers'] as unknown[])[0])))],
    ])('refuses %s', (_, change) => {
      change();
      expect(send()).toBe(false);
    });

    it('refuses one with a second value, which is the one editors read', () => {
      const { clientID: client, store } = ada.ydoc;
      const clock = Y.getState(store, client);
      const record = { version: 1, client, clock, seen: [], transfers: [] };
      const map = ada.ydoc.getMap(MOVES);
      ada.ydoc.transact((tr) => new Y.Item(Y.createID(client, clock), null, null, null, null, map as never, `${client}:${clock}`, new Y.ContentAny([record, 5])).integrate(tr, 0));
      expect(map.get(`${client}:${clock}`)).toBe(5);
      expect(send()).toBe(false);
    });

    it('refuses more of them than an editor can go through', () => {
      const id = (ada.text(1)._start as Y.Item).id;
      const record = (length: number) => {
        const { clientID: client, store } = ada.ydoc;
        const clock = Y.getState(store, client);
        ada.ydoc.getMap(MOVES).set(`${client}:${clock}`, { version: 1, client, clock, seen: [], transfers: [{ source: { client: id.client, clock: id.clock, length }, target: null }] });
      };
      ada.ydoc.transact(() => Array.from({ length: 5000 }, () => record(1)));
      expect(send()).toBe(true);
      record(1);
      expect(send()).toBe(false);
    });

    it('checks thousands of them in one update in a short time', () => {
      const id = (ada.text(1)._start as Y.Item).id;
      const { clientID: client, store } = ada.ydoc;
      ada.ydoc.transact(() => {
        for (let i = 0; i < 5000; i++) {
          const clock = Y.getState(store, client);
          const source = { client: id.client, clock: id.clock + (i % 4), length: 1 };
          ada.ydoc.getMap(MOVES).set(`${client}:${clock}`, { version: 1, client, clock, seen: [], transfers: [{ source, target: null }] });
        }
      });
      const start = performance.now();
      expect(send()).toBe(true);
      // About 50 ms. Comparing each with all the others took half a minute, and nobody could write meanwhile.
      expect(performance.now() - start).toBeLessThan(5000);
    });

    it('counts the ones other people write and take away', () => {
      const id = (ada.text(1)._start as Y.Item).id;
      const record = (doc: Y.Doc) => {
        const { clientID: client, store } = doc;
        const clock = Y.getState(store, client);
        const source = { client: id.client, clock: id.clock, length: 1 };
        doc.getMap(MOVES).set(`${client}:${clock}`, { version: 1, client, clock, seen: [], transfers: [{ source, target: null }] });
        return `${client}:${clock}`;
      };
      const edit = (change: () => void) => {
        server.transact(change);
        ada.receive(server);
      };
      record(ada.ydoc);
      expect(send()).toBe(true);
      let last = '';
      edit(() => Array.from({ length: 4999 }, () => (last = record(server))));
      edit(() => server.getMap(MOVES).delete(last));
      record(ada.ydoc);
      expect(send()).toBe(true);
      record(ada.ydoc);
      expect(send()).toBe(false);
    });

    it('refuses replacing or removing one', () => {
      move();
      expect(send()).toBe(true);
      const key = [...ada.ydoc.getMap(MOVES).keys()][0]!;
      ada.ydoc.getMap(MOVES).delete(key);
      expect(send()).toBe(false);
    });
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
