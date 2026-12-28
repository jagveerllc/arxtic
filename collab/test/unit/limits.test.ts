import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { ConnectionCounts, KeyedBuckets, messageType, TokenBucket } from '../../src/guards.js';
import { Revocations } from '../../src/revocations.js';
import {
  countElements,
  deleteDeepSubtrees,
  DocumentSizes,
  MAX_DOCUMENT_BLOCKS,
  MAX_DOCUMENT_DEPTH,
  MAX_DOCUMENT_NODES,
  MAX_STATE_BYTES,
} from '../../src/size.js';
import { countStructs, inspectUpdate } from '../../src/updates.js';

/** A Y.Doc whose fragment holds what `build` puts in it. */
function ydocWith(build: (root: Y.XmlFragment) => void): Y.Doc {
  const ydoc = new Y.Doc();
  ydoc.transact(() => build(ydoc.getXmlFragment('default')));
  return ydoc;
}
const el = (name: string, children: (Y.XmlElement | Y.XmlText)[] = []) => {
  const e = new Y.XmlElement(name);
  e.insert(0, children);
  return e;
};
const many = (n: number, make: () => Y.XmlElement) => Array.from({ length: n }, make);

describe('token bucket', () => {
  it('allows a burst, then the refill rate', () => {
    let t = 0;
    const bucket = new TokenBucket({ burst: 3, perSecond: 2 }, () => t);
    expect([bucket.take(), bucket.take(), bucket.take(), bucket.take()]).toEqual([true, true, true, false]);
    t += 500;
    expect([bucket.take(), bucket.take()]).toEqual([true, false]);
    t += 60_000;
    expect([bucket.take(), bucket.take(), bucket.take(), bucket.take()]).toEqual([true, true, true, false]);
  });
});

describe('connection counts', () => {
  it('caps connections per user and document, and per user, and releases each once', () => {
    const counts = new ConnectionCounts(3, 2);
    const a1 = counts.add('u', 'a');
    counts.add('u', 'a');
    expect(counts.refusal('u', 'a')).toBe('too many connections to this document');
    expect(counts.refusal('u', 'b')).toBeNull();
    expect(counts.refusal('someone else', 'a')).toBeNull();
    counts.add('u', 'b');
    expect(counts.refusal('u', 'c')).toBe('too many connections');
    a1();
    a1();
    expect(counts.refusal('u', 'c')).toBeNull();
    expect(counts.refusal('u', 'a')).toBeNull();
  });
});

describe('revocations', () => {
  const start = Math.floor(Date.now() / 1000);
  const subject = (issuedAtMs: number | undefined, userId = 'u', issuedAt = Math.floor((issuedAtMs ?? 0) / 1000)) => ({
    documentId: 'd',
    workspaceId: 'w',
    userId,
    issuedAt,
    ...(issuedAtMs !== undefined ? { issuedAtMs } : {}),
  });

  it("refuses tokens issued before the change, in milliseconds on the API's clock, and never one issued after it", () => {
    const r = new Revocations(start);
    const changedAt = (start + 10) * 1000 + 500;
    r.revokeDocument('d', 'u', changedAt);
    expect(r.check(subject(changedAt - 1))).toBe('revoked for this document');
    // The same second, after the change: accepted.
    expect(r.check(subject(changedAt))).toBeNull();
    expect(r.check(subject(changedAt + 1))).toBeNull();
    expect(r.check(subject(changedAt - 1, 'other'))).toBeNull();
    r.revokeWorkspaceUser('w', 'v', changedAt);
    expect(r.check(subject(changedAt - 1, 'v'))).toBe('revoked for this workspace');
    expect(r.check(subject(changedAt + 1, 'v'))).toBeNull();
  });

  it('falls back to whole seconds for a token without iat_ms: refused up to the second of the change', () => {
    const r = new Revocations(start);
    const changedAt = (start + 10) * 1000 + 500;
    r.revokeDocument('d', undefined, changedAt);
    expect(r.check(subject(undefined, 'u', start + 10))).toBe('revoked for this document');
    expect(r.check(subject(undefined, 'u', start + 11))).toBeNull();
  });

  it('keeps the startup cutoff in seconds, compared strictly', () => {
    const r = new Revocations(start);
    expect(r.check(subject(start * 1000, 'x'))).toBeNull();
    expect(r.check(subject(start * 1000 - 1, 'x'))).toBe('issued before this service started');
  });
});

/** A Y.Doc holding blockquotes nested `depth` deep around a paragraph, built in one transaction (as one update). */
function deepNest(depth: number): Y.Doc {
  return ydocWith((root) => {
    let parent: Y.XmlFragment | Y.XmlElement = root;
    for (let k = 0; k < depth; k++) {
      const child = new Y.XmlElement('blockquote');
      parent.insert(0, [child]);
      parent = child;
    }
    parent.insert(0, [el('paragraph')]);
  });
}

describe('update inspection', () => {
  const updateOf = (doc: Y.Doc, change: (root: Y.XmlFragment) => void) => {
    const sv = Y.encodeStateVector(doc);
    doc.transact(() => change(doc.getXmlFragment('default')));
    return Y.encodeStateAsUpdate(doc, sv);
  };

  it('counts the structs, elements and blocks an update brings, and how deep it nests', () => {
    const server = new Y.Doc();
    const client = new Y.Doc();
    const update = updateOf(client, (root) =>
      root.insert(0, [
        ...many(3, () => el('paragraph', [new Y.XmlText('x')])),
        el('liveSection', [el('paragraph'), el('paragraph')]),
        el('bulletList', [el('listItem', [el('paragraph')])]),
      ]),
    );
    // 9 elements; blocks: 3 paragraphs, 2 in the section, the list and its item. Texts are types, not elements.
    expect(inspectUpdate(server, update)).toMatchObject({ elements: 9, blocks: 7, depth: 3 });
    Y.applyUpdate(server, update);
    // Building on what the server has: a paragraph inside the section's first paragraph's parent.
    const section = client.getXmlFragment('default').get(3) as Y.XmlElement;
    const more = updateOf(client, () => section.insert(0, [el('blockquote', [el('paragraph')])]));
    expect(inspectUpdate(server, more)).toMatchObject({ elements: 2, blocks: 1, depth: 3 });
    // Sent again once applied (a reply to a stale SyncStep1), it brings nothing.
    Y.applyUpdate(server, more);
    expect(inspectUpdate(server, more)).toMatchObject({ structs: 0, elements: 0, blocks: 0, depth: 0 });
  });

  it('finds the depth of a nest in one update, and on top of the document, without recursion', () => {
    const server = new Y.Doc();
    const client = new Y.Doc();
    const outer = updateOf(client, (root) => root.insert(0, [el('blockquote')]));
    Y.applyUpdate(server, outer);
    let deepest = client.getXmlFragment('default').get(0) as Y.XmlElement;
    const nest = updateOf(client, () => {
      for (let k = 0; k < 10_000; k++) {
        const child = new Y.XmlElement('blockquote');
        deepest.insert(0, [child]);
        deepest = child;
      }
    });
    expect(inspectUpdate(server, nest)!.depth).toBeGreaterThan(MAX_DOCUMENT_DEPTH);
    // Exactly the cap is allowed; one more level isn't.
    const fresh = new Y.Doc();
    let parent: Y.XmlFragment | Y.XmlElement = fresh.getXmlFragment('default');
    const atCap = updateOf(fresh, () => {
      for (let k = 0; k < MAX_DOCUMENT_DEPTH; k++) {
        const child = new Y.XmlElement('blockquote');
        parent.insert(0, [child]);
        parent = child;
      }
    });
    expect(inspectUpdate(new Y.Doc(), atCap)!.depth).toBe(MAX_DOCUMENT_DEPTH);
  });

  it('counts in updates held back for a missing dependency, which may apply with this one', () => {
    const server = new Y.Doc();
    const client = new Y.Doc();
    const top = updateOf(client, (root) => root.insert(0, [el('blockquote')]));
    let deepest = client.getXmlFragment('default').get(0) as Y.XmlElement;
    const below = updateOf(client, () => {
      for (let k = 0; k < 100; k++) {
        const child = new Y.XmlElement('blockquote');
        deepest.insert(0, [child]);
        deepest = child;
      }
    });
    // The deep part first: the server can't place it, and holds it back.
    Y.applyUpdate(server, below);
    expect(server.store.pendingStructs).not.toBeNull();
    expect(inspectUpdate(server, top)!.depth).toBeGreaterThan(MAX_DOCUMENT_DEPTH);
  });

  it('counts one struct per character Yjs cannot merge, and resolves a long run of neighbours', () => {
    const server = new Y.Doc();
    const client = new Y.Doc();
    const setup = updateOf(client, (root) => root.insert(0, [el('paragraph', [new Y.XmlText('')])]));
    Y.applyUpdate(server, setup);
    const text = (client.getXmlFragment('default').get(0) as Y.XmlElement).get(0) as Y.XmlText;
    const reversed = updateOf(client, () => {
      for (let i = 0; i < 5000; i++) text.insert(0, 'a');
    });
    expect(inspectUpdate(server, reversed)!.structs).toBe(5000);
    const pasted = updateOf(client, (root) => root.insert(root.length, many(50_000, () => el('paragraph'))));
    expect(inspectUpdate(server, pasted)).toMatchObject({ elements: 50_000, blocks: 50_000, depth: 1 });
    expect(countStructs(server)).toBeLessThan(10);
  });

  it('returns null for what it cannot decode, also when only the end is missing', () => {
    expect(inspectUpdate(new Y.Doc(), new Uint8Array([200, 1, 2]))).toBeNull();
    const client = new Y.Doc();
    updateOf(client, (root) => root.insert(0, [el('paragraph', [new Y.XmlText('Hello.')])]));
    const removal = updateOf(client, (root) => {
      root.insert(1, [el('paragraph')]);
      root.delete(0, 1);
    });
    expect(inspectUpdate(client, removal)).not.toBeNull();
    expect(inspectUpdate(client, removal.slice(0, -1))).toBeNull();
  });

  describe('the kinds of values', () => {
    const base = new Y.Doc();
    base.getXmlFragment('default').insert(0, [el('paragraph', [new Y.XmlText('Hello.')])]);
    const shapeOf = (change: (text: Y.XmlText, block: Y.XmlElement) => void) => {
      const client = new Y.Doc();
      Y.applyUpdate(client, Y.encodeStateAsUpdate(base));
      const update = updateOf(client, (root) => {
        const block = root.get(0) as Y.XmlElement;
        change(block.get(0) as Y.XmlText, block);
      });
      const shape = inspectUpdate(base, update)!;
      expect([...shape.clients]).toEqual([client.clientID]);
      return shape;
    };
    const prototypeKey = (value: unknown) => Object.fromEntries([['__proto__', value]]) as Record<string, never>;

    it("finds an editor's own plain", () => {
      const shape = shapeOf((text, block) => {
        text.insert(2, 'new ', { bold: {}, link: { href: 'https://x.example', title: null } });
        text.delete(0, 1);
        block.setAttribute('colwidth', [100, 200] as never);
        // The update names an attribute only for its first value.
        for (const op of ['insert', 'delete']) block.setAttribute('suggestion', { id: 'x', op } as never);
        block.insert(1, [el('hardBreak'), new Y.XmlText('More.')]);
      });
      expect(shape).toMatchObject({ plain: true, malformedText: false });
    });

    it.each<[string, (text: Y.XmlText, block: Y.XmlElement) => void]>([
      ['an embed in text', (text) => text.insertEmbed(0, { a: 1 })],
      ['a map in an element', (_, block) => (block as unknown as Y.Array<unknown>).insert(0, [new Y.Map()])],
      ['a fragment in an element', (_, block) => block.insert(0, [new Y.XmlFragment() as never])],
      ['a value in an element', (_, block) => (block as unknown as Y.Array<unknown>).insert(0, ['text'])],
      ['a shared type as an attribute', (_, block) => block.setAttribute('id', new Y.Text('x') as never)],
      ['a shared type as an attribute that was set', (_, block) => ['x', new Y.Text('x')].forEach((value) => block.setAttribute('id', value as never))],
      ['bytes as an attribute', (_, block) => block.setAttribute('id', new Uint8Array(2) as never)],
      ['a BigInt in an attribute', (_, block) => block.setAttribute('suggestion', { id: 1n } as never)],
    ])('finds %s not plain', (_, change) => {
      expect(shapeOf(change).plain).toBe(false);
    });

    it.each<[string, (text: Y.XmlText, block: Y.XmlElement) => void]>([
      ['a format', (text) => text.format(0, 2, prototypeKey({ link: { href: 'https://x.example' } }))],
      ['the value of a format', (text) => text.format(0, 2, { link: prototypeKey({ href: 'https://x.example' }) })],
      ['an attribute', (_, block) => block.setAttribute('__proto__', { id: 'x' } as never)],
      ['the value of an attribute', (_, block) => block.setAttribute('suggestion', { of: prototypeKey({ id: 'x' }) } as never)],
    ])('refuses a __proto__ key as or in %s', (_, change) => {
      expect(shapeOf(change).malformedText).toBe(true);
    });
  });
});

describe('message types and keyed limits', () => {
  it('reads the type after the document name', () => {
    const name = new TextEncoder().encode('doc:x');
    expect(messageType(new Uint8Array([name.length, ...name, 1, 9, 9]))).toEqual({ type: 1, at: name.length + 1 });
    expect(messageType(new Uint8Array([200]))).toBeNull();
  });

  it('limits per key, and forgets idle keys', () => {
    let t = 0;
    const buckets = new KeyedBuckets({ burst: 2, perSecond: 1 }, () => t);
    expect([buckets.take('a'), buckets.take('a'), buckets.take('a'), buckets.take('b')]).toEqual([true, true, false, true]);
    t += 10_000;
    expect(buckets.take('a')).toBe(true);
  });
});

describe('document size', () => {
  it('counts blocks as conversions do (top level, live section children, list items, table rows) and every element', () => {
    const ydoc = ydocWith((root) =>
      root.insert(0, [
        el('paragraph', [new Y.XmlText('a'), el('hardBreak'), el('mention')]),
        el('liveSection', [el('heading'), el('paragraph')]),
        el('bulletList', [el('listItem', [el('paragraph')]), el('listItem', [el('paragraph')])]),
        el('table', [el('tableRow', [el('tableCell', [el('paragraph')])])]),
        el('blockquote', [el('liveSection', [el('paragraph')])]),
      ]),
    );
    // paragraph, heading, paragraph (section), bulletList, 2 listItems, table, tableRow, blockquote; the text in
    // the section's paragraph under the blockquote is the deepest type.
    expect(countElements(ydoc)).toEqual({ blocks: 9, nodes: 18, depth: 4 });
  });

  it('walks deep nesting without recursion, and stops just past a cap', () => {
    const deep = deepNest(20_000);
    expect(countElements(deep)).toEqual({ blocks: 1, nodes: MAX_DOCUMENT_DEPTH, depth: MAX_DOCUMENT_DEPTH + 1 });
    const wide = ydocWith((root) => root.insert(0, many(MAX_DOCUMENT_BLOCKS + 50, () => el('paragraph'))));
    expect(countElements(wide).blocks).toBe(MAX_DOCUMENT_BLOCKS + 1);
    const inline = ydocWith((root) => root.insert(0, [el('paragraph', many(MAX_DOCUMENT_NODES + 50, () => el('hardBreak')))]));
    expect(countElements(inline)).toEqual({ blocks: 1, nodes: MAX_DOCUMENT_NODES + 1, depth: 2 });
  });

  it('deletes what is nested past the cap bottom-up, where deleting it at once overflows Yjs', () => {
    const nested = deepNest(10_000);
    expect(deleteDeepSubtrees(nested, MAX_DOCUMENT_DEPTH, 'test')).toBe(10_001 - MAX_DOCUMENT_DEPTH);
    expect(countElements(nested).depth).toBe(MAX_DOCUMENT_DEPTH);
    // The rest deletes as usual, and the document still takes updates.
    const updates: Uint8Array[] = [];
    nested.on('update', (u: Uint8Array) => updates.push(u));
    nested.transact(() => nested.getXmlFragment('default').delete(0, 1));
    nested.transact(() => nested.getXmlFragment('default').insert(0, [el('paragraph')]));
    expect(updates).toHaveLength(2);
  });

  it('admits updates that stay within the caps, and measures exactly before refusing', () => {
    const sizes = new DocumentSizes();
    const ydoc = ydocWith((root) => root.insert(0, many(MAX_DOCUMENT_BLOCKS - 10, () => el('paragraph'))));
    sizes.measure('d', ydoc);
    const client = new Y.Doc();
    Y.applyUpdate(client, Y.encodeStateAsUpdate(ydoc));
    const updateOf = (change: (root: Y.XmlFragment) => void) => {
      const sv = Y.encodeStateVector(client);
      client.transact(() => change(client.getXmlFragment('default')));
      return Y.encodeStateAsUpdate(client, sv);
    };
    const fits = updateOf((root) => root.insert(root.length, many(10, () => el('paragraph'))));
    expect(sizes.admit('d', ydoc, inspectUpdate(ydoc, fits)!, fits.byteLength)).toBeNull();
    Y.applyUpdate(ydoc, fits);
    sizes.noteUpdate('d', ydoc, fits.byteLength);
    const past = updateOf((root) => root.insert(root.length, many(11, () => el('paragraph'))));
    expect(sizes.admit('d', ydoc, inspectUpdate(ydoc, past)!, past.byteLength)).toBe(`more than ${MAX_DOCUMENT_BLOCKS} blocks`);
  });

  it('notices from updates alone when a document crosses a cap, and when it is back under at a store', () => {
    const sizes = new DocumentSizes();
    const ydoc = new Y.Doc();
    const updates: Uint8Array[] = [];
    ydoc.on('update', (u: Uint8Array) => updates.push(u));
    expect(sizes.measure('d', ydoc)).toBeNull();
    const fragment = ydoc.getXmlFragment('default');
    // Typing-sized updates far from the caps change nothing.
    ydoc.transact(() => fragment.insert(0, [el('paragraph', [new Y.XmlText('hello')])]));
    expect(sizes.noteUpdate('d', ydoc, updates.at(-1)!.byteLength)).toBeNull();
    // One update that puts it past the block cap.
    ydoc.transact(() => fragment.insert(fragment.length, many(MAX_DOCUMENT_BLOCKS, () => el('paragraph'))));
    const over = sizes.noteUpdate('d', ydoc, updates.at(-1)!.byteLength);
    expect(over).toMatchObject({ over: `more than ${MAX_DOCUMENT_BLOCKS} blocks`, size: { blocks: MAX_DOCUMENT_BLOCKS + 1 } });
    expect(sizes.overCap('d')).toBe(over!.over);
    // Still over at the store; then a change deletes most of it.
    expect(sizes.measure('d', ydoc)).toBeNull();
    ydoc.transact(() => fragment.delete(1, MAX_DOCUMENT_BLOCKS - 10));
    expect(sizes.measure('d', ydoc)).toMatchObject({ over: null, size: { blocks: 11 } });
    expect(sizes.overCap('d')).toBeNull();
  });

  it('measures the state exactly once the updates could add up past the byte cap', () => {
    const sizes = new DocumentSizes();
    const ydoc = new Y.Doc();
    sizes.measure('d', ydoc);
    // Reported updates larger than the document really grew: the bound passes the cap, the exact size doesn't.
    expect(sizes.noteUpdate('d', ydoc, MAX_STATE_BYTES + 1)).toBeNull();
    expect(sizes.overCap('d')).toBeNull();
    const text = new Y.XmlText();
    ydoc.transact(() => ydoc.getXmlFragment('default').insert(0, [el('paragraph', [text])]));
    ydoc.transact(() => text.insert(0, 'x'.repeat(MAX_STATE_BYTES)));
    expect(sizes.noteUpdate('d', ydoc, MAX_STATE_BYTES)).toMatchObject({ over: `more than ${MAX_STATE_BYTES} bytes of state` });
  });
});
