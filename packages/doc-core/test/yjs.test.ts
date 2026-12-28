import type { Node as PMNode } from '@tiptap/pm/model';
import type { Transaction } from '@tiptap/pm/state';
import { describe, expect, it, vi } from 'vitest';
import { initProseMirrorDoc } from '@tiptap/y-tiptap';
import * as Y from 'yjs';
import { YFIELD, assignYBlockIds, buildProjection, docToMarkdown, fitsYBlock, mergeWhiteboards, parseWhiteboard, writeNodeToYDoc, writeTransactionToYDoc, yDocToNode } from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, rangeOf, schema, stateOf } from './helpers.js';
import { scaledBudget } from './yardstick.js';

const MD = `# Pricing

<!-- live:${SECTION} -->

The Starter plan costs **$12** per month for 3 seats.

| Plan | Price |
| --- | --- |
| Starter | $12 |

<!-- /live -->
`;

/** The strings an update creates (Yjs ContentString items). */
function insertedStrings(update: Uint8Array): string[] {
  return Y.decodeUpdate(update)
    .structs.map((s) => (s as unknown as { content?: { str?: string } }).content?.str)
    .filter((s): s is string => typeof s === 'string');
}

function ydocOf(node: PMNode): Y.Doc {
  const ydoc = new Y.Doc();
  writeNodeToYDoc(ydoc, node);
  return ydoc;
}

/** Captures the update that `write` produces. */
function updateOf(ydoc: Y.Doc, write: () => void): Uint8Array {
  const sv = Y.encodeStateVector(ydoc);
  write();
  return Y.encodeStateAsUpdate(ydoc, sv);
}

/** What applyBlockPatch does for "$12 to $15, 3 to 5" in suggest mode: four steps. */
function priceChange(base: PMNode, blockId: string): Transaction {
  const tr = stateOf(base).tr;
  const ins = schema.marks['suggestionInsert']!.create({ suggestionId: SUGGESTION });
  const del = schema.marks['suggestionDelete']!.create({ suggestionId: SUGGESTION });
  const seats = rangeOf(base, blockId, '3 seats');
  tr.addMark(seats.from, seats.from + 1, del);
  tr.insert(seats.from + 1, schema.text('5', [ins]));
  const price = rangeOf(base, blockId, '12');
  tr.addMark(price.from, price.to, del);
  tr.insert(price.to, schema.text('15', [schema.marks['bold']!.create(), ins]));
  return tr;
}

describe('Yjs bridge', () => {
  const base = doc(MD);
  const paragraph = find(base, (n) => n.type.name === 'paragraph' && n.textContent.startsWith('The Starter')).node.attrs['id'] as string;

  it('round-trips a document, attributes included', () => {
    const ydoc = ydocOf(base);
    const back = yDocToNode(ydoc);
    expect(back.eq(base)).toBe(true);
    expect(ydoc.getXmlFragment(YFIELD).length).toBe(base.childCount);
  });

  it('reads an empty Y.Doc as a document with one empty paragraph', () => {
    const empty = yDocToNode(new Y.Doc());
    empty.check();
    expect(empty.childCount).toBe(1);
    expect(empty.firstChild!.type.name).toBe('paragraph');
  });

  it('writes a transaction step by step to the same document', () => {
    const ydoc = ydocOf(base);
    const tr = priceChange(yDocToNode(ydoc), paragraph);
    writeTransactionToYDoc(ydoc, tr);
    expect(yDocToNode(ydoc).eq(tr.doc)).toBe(true);
  });

  it('re-creates only the changed tokens, unlike a single pass', () => {
    const tr = priceChange(base, paragraph);

    const stepwise = ydocOf(base);
    const stepUpdate = updateOf(stepwise, () => writeTransactionToYDoc(stepwise, tr));
    // Only the new words are created; the rest are format markers carrying the suggestion ID.
    expect(insertedStrings(stepUpdate).sort()).toEqual(['15', '5']);

    const onePass = ydocOf(base);
    const onePassUpdate = updateOf(onePass, () => writeNodeToYDoc(onePass, tr.doc));
    expect(insertedStrings(onePassUpdate).join('')).toContain(' per month for ');
    expect(stepUpdate.byteLength).toBeLessThan(onePassUpdate.byteLength);
    expect(yDocToNode(onePass).eq(yDocToNode(stepwise))).toBe(true);
  });

  it("keeps a concurrent edit in the untouched words where the person typed it", () => {
    const server = ydocOf(base);
    const client = new Y.Doc();
    Y.applyUpdate(client, Y.encodeStateAsUpdate(server));

    // The client types "only " before "per month" while the server writes its patch.
    const clientNode = yDocToNode(client);
    const at = rangeOf(clientNode, paragraph, 'per month').from;
    const clientTr = stateOf(clientNode).tr.insertText('only ', at);
    const clientUpdate = updateOf(client, () => writeTransactionToYDoc(client, clientTr));
    const serverUpdate = updateOf(server, () => writeTransactionToYDoc(server, priceChange(yDocToNode(server), paragraph)));

    Y.applyUpdate(server, clientUpdate);
    Y.applyUpdate(client, serverUpdate);
    const merged = yDocToNode(server);
    expect(yDocToNode(client).eq(merged)).toBe(true);
    expect(find(merged, (n) => n.attrs['id'] === paragraph).node.textContent).toBe(
      'The Starter plan costs $1215 only per month for 35 seats.',
    );
  });

  it('writes structural changes: inserted and deleted blocks, attributes', () => {
    const ydoc = ydocOf(base);
    const node = yDocToNode(ydoc);
    const tr = stateOf(node).tr;
    const table = find(node, (n) => n.type.name === 'table');
    tr.setNodeAttribute(table.pos, 'suggestion', { id: SUGGESTION, op: 'delete' });
    tr.insert(
      table.pos + table.node.nodeSize,
      schema.nodes['paragraph']!.create({ id: 'new', suggestion: { id: SUGGESTION, op: 'insert' } }, schema.text('Added')),
    );
    tr.delete(0, node.firstChild!.nodeSize);
    writeTransactionToYDoc(ydoc, tr);
    const back = yDocToNode(ydoc);
    expect(back.eq(tr.doc)).toBe(true);
    expect(buildProjection(back).suggestions).toEqual([{ id: SUGGESTION, blocks: [table.node.attrs['id'], 'new'] }]);
  });

  it('writes nothing for a transaction without steps, or for an unchanged document', () => {
    const ydoc = ydocOf(base);
    const updates: Uint8Array[] = [];
    ydoc.on('update', (u: Uint8Array) => updates.push(u));
    writeTransactionToYDoc(ydoc, stateOf(yDocToNode(ydoc)).tr);
    expect(updates).toHaveLength(0);
    // Object-valued attributes (`suggestion`) and suggestion marks don't churn when rewritten.
    writeTransactionToYDoc(ydoc, priceChange(yDocToNode(ydoc), paragraph));
    expect(updates).toHaveLength(1);
    writeNodeToYDoc(ydoc, yDocToNode(ydoc));
    expect(updates).toHaveLength(1);
  });

  it('writes a run of mark and attribute steps in one pass, and each text or structure step in its own', () => {
    const ydoc = ydocOf(base);
    const node = yDocToNode(ydoc);
    const tr = stateOf(node).tr;
    // An attribute step per top-level block, a text step, then two mark steps.
    node.forEach((_, offset) => {
      tr.setNodeAttribute(offset, 'suggestion', { id: SUGGESTION, op: 'delete' });
    });
    const price = rangeOf(tr.doc, paragraph, '12');
    tr.insertText('0', price.to);
    tr.addMark(price.from, price.to, schema.marks['italic']!.create());
    tr.addMark(price.from, price.to + 1, schema.marks['underline']!.create());
    expect(node.childCount).toBeGreaterThan(1);
    expect(tr.steps.map((s) => s.constructor.name)).toEqual([...Array(node.childCount).fill('AttrStep'), 'ReplaceStep', 'AddMarkStep', 'AddMarkStep']);

    const root = ydoc.getXmlFragment(YFIELD);
    const toArray = vi.spyOn(Y.XmlFragment.prototype, 'toArray');
    try {
      const update = updateOf(ydoc, () => writeTransactionToYDoc(ydoc, tr));
      const passes = toArray.mock.contexts.filter((c) => c === root).length;
      expect(passes).toBe(3);
      expect(yDocToNode(ydoc).eq(tr.doc)).toBe(true);
      // The new character is the only text created.
      expect(insertedStrings(update)).toEqual(['0']);
    } finally {
      toArray.mockRestore();
    }
  });

  it('writes thousands of attribute steps in a single pass', () => {
    const many = schema.nodes['doc']!.create(
      null,
      Array.from({ length: 2000 }, (_, i) => schema.nodes['paragraph']!.create({ id: `p${i}` }, schema.text(`text ${i}`))),
    );
    const ydoc = ydocOf(many);
    const tr = stateOf(yDocToNode(ydoc)).tr;
    many.forEach((_, offset) => {
      tr.setNodeAttribute(offset, 'suggestion', { id: SUGGESTION, op: 'insert' });
    });
    const started = performance.now();
    writeTransactionToYDoc(ydoc, tr);
    // A pass per step took about 1 s for 2,000 steps, and grows with the square of the count.
    expect(performance.now() - started).toBeLessThan(scaledBudget(500));
    expect(yDocToNode(ydoc).eq(tr.doc)).toBe(true);
  });

  it("runs inside the caller's transaction, as one update", () => {
    const ydoc = ydocOf(base);
    const updates: Uint8Array[] = [];
    ydoc.on('update', (u: Uint8Array) => updates.push(u));
    ydoc.transact(() => {
      const tr = priceChange(yDocToNode(ydoc), paragraph);
      writeTransactionToYDoc(ydoc, tr);
    }, 'server');
    expect(updates).toHaveLength(1);
  });
});

describe('assignYBlockIds', () => {
  it('sets missing, malformed and duplicate IDs on the elements themselves, and changes nothing else', () => {
    const ydoc = new Y.Doc();
    const fragment = ydoc.getXmlFragment(YFIELD);
    const p = (id?: string) => {
      const e = new Y.XmlElement('paragraph');
      if (id !== undefined) e.setAttribute('id', id);
      e.insert(0, [new Y.XmlText('x')]);
      return e;
    };
    const unknown = new Y.XmlElement('script');
    unknown.insert(0, [p('inner')]);
    ydoc.transact(() => fragment.insert(0, [p('a'), p('a'), p(), p('bad id'), unknown, new Y.XmlText('stray')]));
    const before = Y.encodeStateVector(ydoc);
    let n = 0;
    let count = 0;
    ydoc.transact(() => (count = assignYBlockIds(ydoc, { generate: () => `n${++n}` })));
    expect(count).toBe(3);
    const ids = fragment.toArray().slice(0, 4).map((e) => (e as Y.XmlElement).getAttribute('id'));
    expect(ids).toEqual(['a', 'n1', 'n2', 'n3']);
    // Only attributes: the unknown element, its child and the stray text are still there (no structural repair).
    expect(fragment.length).toBe(6);
    expect(unknown.length).toBe(1);
    const created = Y.decodeUpdate(Y.encodeStateAsUpdate(ydoc, before)).structs;
    // One attribute value per repair, and no new element or text.
    expect(created).toHaveLength(3);
    expect(created.every((s) => s instanceof Y.Item && s.content instanceof Y.ContentAny)).toBe(true);
    expect(assignYBlockIds(ydoc)).toBe(0);
  });

  it('caps the repairs', () => {
    const ydoc = new Y.Doc();
    ydoc.transact(() => ydoc.getXmlFragment(YFIELD).insert(0, Array.from({ length: 30 }, () => new Y.XmlElement('paragraph'))));
    let count = 0;
    ydoc.transact(() => (count = assignYBlockIds(ydoc, { limit: 20 })));
    expect(count).toBe(20);
    ydoc.transact(() => (count = assignYBlockIds(ydoc)));
    expect(count).toBe(10);
  });

  it('walks a 20,000-deep nest without recursion', () => {
    const ydoc = new Y.Doc();
    ydoc.transact(() => {
      let parent: Y.XmlFragment | Y.XmlElement = ydoc.getXmlFragment(YFIELD);
      for (let k = 0; k < 20_000; k++) {
        const child = new Y.XmlElement('blockquote');
        if (k < 19_995) child.setAttribute('id', `b${k}`);
        parent.insert(0, [child]);
        parent = child;
      }
    });
    let count = 0;
    ydoc.transact(() => (count = assignYBlockIds(ydoc)));
    expect(count).toBe(5);
  });
});

describe('inline atoms carry suggestions as attributes', () => {
  it('round-trip a suggested mention and line break through Yjs, and leave the accepted view', () => {
    const p = schema.nodes['paragraph']!.create({ id: 'p1' }, [
      schema.text('Ask '),
      schema.nodes['mention']!.create({ kind: 'user', id: 'u1', label: 'Ada', suggestion: { id: SUGGESTION, op: 'insert' } }),
      schema.nodes['hardBreak']!.create({ suggestion: { id: SUGGESTION, op: 'delete' } }),
      schema.text('today'),
    ]);
    const d = schema.nodes['doc']!.create(null, [schema.nodes['liveSection']!.create({ id: 's', sectionId: SECTION }, [p])]);
    const ydoc = ydocOf(d);
    const back = yDocToNode(ydoc);
    expect(back.eq(d)).toBe(true);
    const projection = buildProjection(back);
    expect(projection.suggestions).toEqual([{ id: SUGGESTION, blocks: ['p1'] }]);
    expect(projection.blocks[0]!.markdown).toBe('Ask <br>today');
    expect(projection.blocks[0]!.pendingSuggestionIds).toEqual([SUGGESTION]);
  });
});

describe('yDocToNode on hostile Yjs content', () => {
  /** A Y.Doc built by hand, as any client could write it. */
  function hostile(build: (root: Y.XmlFragment) => void): Y.Doc {
    const ydoc = new Y.Doc();
    build(ydoc.getXmlFragment(YFIELD));
    return ydoc;
  }
  const element = (name: string, attrs: Record<string, unknown> = {}, children: (Y.XmlElement | Y.XmlText)[] = []) => {
    const el = new Y.XmlElement(name);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v as string);
    el.insert(0, children);
    return el;
  };
  const text = (s: string, format?: Record<string, unknown>) => {
    const t = new Y.XmlText();
    t.insert(0, s, format as Record<string, unknown> | undefined);
    return t;
  };

  /** Reads without throwing or changing the Y.Doc, and the result projects and exports. */
  function read(ydoc: Y.Doc): PMNode {
    const before = Y.encodeStateAsUpdate(ydoc);
    const node = yDocToNode(ydoc);
    expect(Y.encodeStateAsUpdate(ydoc)).toEqual(before);
    node.check();
    expect(() => buildProjection(node)).not.toThrow();
    expect(() => docToMarkdown(node)).not.toThrow();
    return node;
  }

  it('puts text at the top into a paragraph', () => {
    const node = read(hostile((root) => root.insert(0, [text('stray'), element('paragraph', {}, [text('kept')])])));
    expect(node.childCount).toBe(2);
    expect(node.child(0).type.name).toBe('paragraph');
    expect(node.child(0).textContent).toBe('stray');
  });

  it('drops unknown marks and unsafe links', () => {
    const node = read(
      hostile((root) =>
        root.insert(0, [element('paragraph', {}, [text('a', { evil: { x: 1 }, bold: {} }), text('b', { link: { href: 'javascript:alert(1)' } })])]),
      ),
    );
    expect(node.firstChild!.content.toJSON()).toEqual([{ type: 'text', text: 'a', marks: [{ type: 'bold' }] }, { type: 'text', text: 'b' }]);
  });

  it('unwraps a nested live section and unknown nodes', () => {
    const node = read(
      hostile((root) =>
        root.insert(0, [
          element('liveSection', { sectionId: SECTION }, [
            element('liveSection', { sectionId: SECTION }, [element('paragraph', {}, [text('inner')])]),
            element('script', {}, [element('paragraph', {}, [text('from script')])]),
          ]),
        ]),
      ),
    );
    expect(buildProjection(node).sections).toEqual([{ sectionId: SECTION, block: '', blocks: [] }]);
    expect(node.firstChild!.childCount).toBe(2);
    expect(node.firstChild!.textContent).toBe('innerfrom script');
  });

  it('coerces attributes by type: objects, wrong types and __proto__', () => {
    const node = read(
      hostile((root) =>
        root.insert(0, [
          element('liveSection', { sectionId: { toString: 1 }, id: 's1' }, [element('heading', { level: '2', id: 'h1' }, [text('H')])]),
          element('heading', { level: 99, id: { evil: true } }, [text('Deep')]),
          element('image', { fileId: { x: 1 }, alt: 7, width: 'wide' }),
          element('paragraph', { __proto__: { level: 9 }, suggestion: { id: 5, op: 'insert' } }, [element('mention', { kind: 'admin', id: 'u1', label: 'Root' })]),
          element('codeBlock', { language: ['js'] }, [text('x'), element('mention', { label: 'Ada' })]),
        ]),
      ),
    );
    // The section's ID isn't a UUID, so the section is unwrapped and its heading is a plain block.
    const [unwrapped, heading, image, paragraph, code] = [0, 1, 2, 3, 4].map((i) => node.child(i));
    expect(unwrapped!.type.name).toBe('heading');
    expect(unwrapped!.attrs['level']).toBe(1);
    expect(heading!.attrs).toMatchObject({ level: 3, id: null });
    expect(image!.attrs).toMatchObject({ fileId: null, alt: null, width: null });
    expect(paragraph!.attrs['suggestion']).toBeNull();
    expect(paragraph!.firstChild!.attrs['kind']).toBe('user');
    expect(code!.textContent).toBe('x@Ada');
    expect(docToMarkdown(node)).not.toContain('[object');
  });

  it('fits content into its container: lists, tables, paragraphs in paragraphs', () => {
    const node = read(
      hostile((root) =>
        root.insert(0, [
          element('bulletList', {}, [element('paragraph', {}, [text('loose item')])]),
          element('table', {}, [element('paragraph', {}, [text('cell')])]),
          element('paragraph', {}, [element('paragraph', {}, [text('nested')])]),
          element('details', {}, [text('no summary')]),
        ]),
      ),
    );
    expect(node.child(0).firstChild!.type.name).toBe('listItem');
    expect(node.child(0).textContent).toBe('loose item');
    expect(node.child(1).textContent).toBe('cell');
    expect(node.child(2).textContent).toBe('nested');
    expect(node.child(3).textContent).toBe('no summary');
  });

  it('reads a very wide Y.Doc in linear time', () => {
    const wide = hostile((root) => {
      const items = Array.from({ length: 150_000 }, () => element('paragraph'));
      for (let i = 0; i < items.length; i += 10_000) root.insert(root.length, items.slice(i, i + 10_000));
    });
    const started = performance.now();
    expect(yDocToNode(wide).childCount).toBe(150_000);
    // It took about 3 s when the repair shifted its queue of children one at a time; now about 0.2 s.
    expect(performance.now() - started).toBeLessThan(scaledBudget(2000));
  });

  it('reads an empty or deeply nested Y.Doc', () => {
    expect(read(new Y.Doc()).childCount).toBe(1);
    const deep = hostile((root) => {
      let inner = element('paragraph', {}, [text('bottom')]);
      for (let k = 0; k < 300; k++) inner = element('blockquote', {}, [inner]);
      root.insert(0, [inner]);
    });
    expect(read(deep).childCount).toBe(1);
  });
});

describe('mergeWhiteboards', () => {
  const note = (id: string, x = 0, t = id) => ({ id, k: 'note' as const, c: 'yellow' as const, x, y: 0, w: 100, h: 100, t });
  const sceneOf = (...items: ReturnType<typeof note>[]) => JSON.stringify({ v: 1, h: 900, items });
  const board = (ydoc: Y.Doc) => ydoc.getXmlFragment(YFIELD).get(0) as Y.XmlElement;
  const items = (ydoc: Y.Doc) => parseWhiteboard(board(ydoc).getAttribute('scene')).items.map((i) => `${i.id}@${'x' in i ? i.x : 0}`);
  const sync = (from: Y.Doc, to: Y.Doc) => Y.applyUpdate(to, Y.encodeStateAsUpdate(from, Y.encodeStateVector(to)));

  /** The server's document and two people's copies of it, whose writes win in either order. */
  function shared(first: number, second: number) {
    const server = new Y.Doc();
    const element = new Y.XmlElement('whiteboard');
    element.setAttribute('scene', sceneOf(note('base')));
    server.getXmlFragment(YFIELD).insert(0, [element]);
    server.on('afterTransaction', (transaction: Y.Transaction) => {
      if (!transaction.local) mergeWhiteboards(transaction, 'merge');
    });
    const people = [first, second].map((clientID) => {
      const copy = new Y.Doc();
      copy.clientID = clientID;
      sync(server, copy);
      return copy;
    });
    return { server, ada: people[0]!, bob: people[1]! };
  }

  it.each([
    [1, 2],
    [2, 1],
  ])('keeps what two people drew at once, whichever scene Yjs keeps (%i, %i)', (first, second) => {
    const { server, ada, bob } = shared(first, second);
    board(ada).setAttribute('scene', sceneOf(note('base'), note('ada1')));
    board(ada).setAttribute('scene', sceneOf(note('base'), note('ada1'), note('ada2')));
    board(bob).setAttribute('scene', sceneOf(note('base'), note('bob')));
    sync(ada, server);
    sync(bob, server);
    expect(items(server).sort()).toEqual(['ada1@0', 'ada2@0', 'base@0', 'bob@0']);
    for (const person of [ada, bob]) {
      sync(server, person);
      expect(items(person)).toEqual(items(server));
    }
  });

  it('leaves a scene written over another one alone: what was erased stays erased', () => {
    const { server, ada, bob } = shared(1, 2);
    board(ada).setAttribute('scene', sceneOf(note('ada')));
    sync(ada, server);
    sync(server, bob);
    board(bob).setAttribute('scene', sceneOf(note('bob', 5)));
    board(bob).setAttribute('scene', sceneOf(note('bob', 9)));
    sync(bob, server);
    expect(items(server)).toEqual(['bob@9']);
  });

  it('reads anything a client writes as a scene', () => {
    const { server, ada, bob } = shared(1, 2);
    board(ada).setAttribute('scene', { not: 'text' } as unknown as string);
    board(bob).setAttribute('scene', '{"items":7');
    sync(ada, server);
    sync(bob, server);
    expect(items(server)).toEqual([]);
  });
});

describe('fitsYBlock', () => {
  const element = (name: string, ...content: (Y.XmlElement | Y.XmlText)[]) => {
    const e = new Y.XmlElement(name);
    e.insert(0, content);
    return e;
  };
  const text = (value = 'words', format = {}) => {
    const t = new Y.XmlText();
    t.insert(0, value, format);
    return t;
  };
  const link = { href: 'https://x.example' };

  it.each<[string, Y.XmlElement, boolean]>([
    ['a paragraph', element('paragraph', text(), element('hardBreak'), text('more', { bold: {}, 'comment--AbCdEf12': { threadId: SECTION }, link })), true],
    ['an empty paragraph', element('paragraph'), true],
    ['a list', element('bulletList', element('listItem', element('paragraph', text()), element('bulletList', element('listItem', element('paragraph'))))), true],
    ['a table', element('table', element('tableRow', element('tableHeader', element('paragraph')), element('tableCell', element('paragraph')))), true],
    ['a rule', element('horizontalRule'), true],
    ['an unknown element', element('aside', element('paragraph', text())), false],
    ['an unknown element in a quote', element('blockquote', element('paragraph', text()), element('aside')), false],
    ['a block in a paragraph', element('paragraph', text(), element('horizontalRule')), false],
    ['an unknown mark', element('paragraph', text(), text('more', { blink: {} })), false],
    ['a mark in code', element('codeBlock', text('npm start', { bold: {} })), false],
    ['a list without items', element('bulletList'), false],
    ['text in a list', element('bulletList', text()), false],
    ['a live section in a quote', element('blockquote', element('liveSection', element('paragraph'))), false],
  ])('%s: what it says is what an editor keeps', (_, block, fits) => {
    const ydoc = new Y.Doc();
    const fragment = ydoc.getXmlFragment(YFIELD);
    fragment.insert(0, [block]);
    expect(fitsYBlock(block, schema.topNodeType)).toBe(fits);
    let removed = false;
    ydoc.on('update', () => (removed = true));
    initProseMirrorDoc(fragment, schema);
    expect(removed).toBe(!fits);
  });

  it('is false for what is read as something else', () => {
    const block = element('paragraph', text('more', { link: { href: 'javascript:1' } }));
    new Y.Doc().getXmlFragment(YFIELD).insert(0, [block]);
    expect(fitsYBlock(block, schema.topNodeType)).toBe(false);
  });

  it('asks where the block stands', () => {
    const ydoc = new Y.Doc();
    const embed = element('sectionEmbed');
    embed.setAttribute('sectionId', SECTION);
    const item = element('listItem', element('paragraph'));
    ydoc.getXmlFragment(YFIELD).insert(0, [embed, item]);
    expect([embed, item].map((e) => fitsYBlock(e, schema.topNodeType))).toEqual([true, false]);
    expect(fitsYBlock(embed, schema.nodes['liveSection']!)).toBe(false);
  });
});
