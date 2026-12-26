import { describe, expect, it } from 'vitest';
import { DOMSerializer } from '@tiptap/pm/model';
import {
  WHITEBOARD_MAX_ITEMS,
  WHITEBOARD_MAX_POINTS,
  WHITEBOARD_MAX_TEXT,
  applyWhiteboardOps,
  blockText,
  buildProjection,
  canonicalWhiteboard,
  docToMarkdown,
  emptyWhiteboard,
  markdownToDoc,
  newWhiteboardId,
  normalizeWhiteboard,
  parseWhiteboard,
  serializeWhiteboard,
  whiteboardLabel,
  whiteboardSvg,
  whiteboardText,
  wrapWhiteboardText,
  type WhiteboardItem,
} from '../src/index.js';
import { schema } from './helpers.js';

const note: WhiteboardItem = { id: 'n1', k: 'note', c: 'pink', x: 100, y: 120, w: 240, h: 160, t: 'Ship in May' };
const box: WhiteboardItem = { id: 'r1', k: 'rect', c: 'blue', s: 2, f: true, x: 10, y: 20, w: 300, h: 200 };
const pen: WhiteboardItem = { id: 'p1', k: 'pen', c: 'red', s: 1, p: [0, 0, 10, 10, 20, 5] };
const scene = (items: WhiteboardItem[], h = 900) => serializeWhiteboard({ v: 1, h, items });

describe('whiteboard scenes (C2)', () => {
  it('keeps what fits and drops the rest, never throwing', () => {
    expect(parseWhiteboard('not json')).toEqual(emptyWhiteboard());
    expect(parseWhiteboard(42)).toEqual(emptyWhiteboard());
    expect(normalizeWhiteboard([1, 2])).toEqual(emptyWhiteboard());

    const kept = normalizeWhiteboard({
      v: 7,
      h: 99999,
      items: [
        { id: 'a', k: 'script', x: 0 },
        { id: 'BAD ID', k: 'rect', c: 'chartreuse', s: 9, f: 'yes', x: -50, y: 10.6, w: 99999, h: 4 },
        { id: 'b', k: 'text', c: 'green', z: 3, x: 5, y: 5, t: '   ' },
        { id: 'c', k: 'text', c: 'green', z: 3, x: 5, y: 5, t: 'Hi\u0007 there‮\t!\r\nNext  ' },
        { id: 'c', k: 'line', p: [0, 0, 5000, -3, 9, 9] },
        { id: 'd', k: 'pen', p: [1, 2] },
        { id: 'e', k: 'note', x: 1, y: 1, w: 50, h: 50, c: 'red' },
        'nope',
      ],
    });
    expect(kept.v).toBe(1);
    expect(kept.h).toBe(3600);
    expect(kept.items).toEqual([
      { id: 'n1', k: 'rect', c: 'ink', s: 2, f: false, x: 0, y: 11, w: 1600, h: 8 },
      { id: 'c', k: 'text', c: 'green', z: 3, x: 5, y: 5, t: 'Hi there !\nNext' },
      { id: 'n4x0', k: 'line', c: 'ink', s: 2, p: [0, 0, 1600, 0] },
      { id: 'e', k: 'note', c: 'yellow', x: 1, y: 1, w: 50, h: 50, t: '' },
    ]);
    expect(normalizeWhiteboard({ h: 10 }).h).toBe(300);
  });

  it('gives an item a free ID whatever IDs the others have', () => {
    const taken = ['n2', 'n2x2', 'n2x0', 'n2x1'];
    const items = [taken[0], taken[1], 'BAD', taken[2], taken[3], 'n2', ''].map((id) => ({ ...note, id }));
    const ids = normalizeWhiteboard({ items }).items.map((i) => i.id);
    expect(ids).toHaveLength(items.length);
    expect(new Set(ids).size).toBe(ids.length);
  });

  it('caps items, points and text', () => {
    const many = Array.from({ length: WHITEBOARD_MAX_ITEMS + 5 }, (_, i) => ({ ...note, id: `x${i}` }));
    expect(normalizeWhiteboard({ items: many }).items).toHaveLength(WHITEBOARD_MAX_ITEMS);
    const long = Array.from({ length: WHITEBOARD_MAX_POINTS * 2 + 10 }, (_, i) => i % 800);
    const stroke = normalizeWhiteboard({ items: [{ id: 'p', k: 'pen', p: long }] }).items[0] as { p: number[] };
    expect(stroke.p).toHaveLength(WHITEBOARD_MAX_POINTS * 2);
    const text = normalizeWhiteboard({ items: [{ ...note, t: '😀'.repeat(WHITEBOARD_MAX_TEXT + 3) }] }).items[0] as { t: string };
    expect(Array.from(text.t)).toHaveLength(WHITEBOARD_MAX_TEXT);
  });

  it('writes one text for one drawing', () => {
    const shuffled = JSON.stringify({ items: [{ t: 'Ship in May', h: 160, w: 240, y: 120, x: 100, c: 'pink', k: 'note', id: 'n1' }], h: 900, v: 1 });
    expect(canonicalWhiteboard(shuffled)).toBe(scene([note]));
    expect(canonicalWhiteboard(canonicalWhiteboard(shuffled))).toBe(scene([note]));
  });

  it('applies the editor changes to what the document holds now', () => {
    const base = parseWhiteboard(scene([box, note]));
    const moved = { ...note, x: 400 } as WhiteboardItem;
    expect(applyWhiteboardOps(base, [{ op: 'update', items: [moved] }]).items).toEqual([box, moved]);
    // Someone else removed it meanwhile: an update doesn't bring it back.
    expect(applyWhiteboardOps(base, [{ op: 'remove', ids: ['n1'] }, { op: 'update', items: [moved] }]).items).toEqual([box]);
    // Adding again by ID moves it to the top.
    expect(applyWhiteboardOps(base, [{ op: 'add', items: [box] }]).items.map((i) => i.id)).toEqual(['n1', 'r1']);
    expect(applyWhiteboardOps(base, [{ op: 'add', items: [pen] }, { op: 'height', h: 1200 }])).toEqual({ v: 1, h: 1200, items: [box, note, pen] });
    // Shrinking the board keeps items on it.
    expect(applyWhiteboardOps(base, [{ op: 'height', h: 300 }]).items[1]).toMatchObject({ y: 120, h: 160 });
  });

  it('makes short random IDs', () => {
    const ids = new Set(Array.from({ length: 50 }, () => newWhiteboardId()));
    expect(ids.size).toBe(50);
    for (const id of ids) expect(id).toMatch(/^[a-z0-9]{10}$/);
  });

  it('says its words for search and screen readers', () => {
    const s = parseWhiteboard(scene([box, note, { id: 't', k: 'text', c: 'ink', z: 1, x: 1, y: 1, t: 'Risks\nand  costs' }]));
    expect(whiteboardText(s)).toBe('Ship in May Risks and costs');
    expect(whiteboardLabel(s)).toBe('Whiteboard: Ship in May Risks and costs');
    expect(whiteboardLabel(parseWhiteboard(scene([box])))).toBe('Whiteboard drawing');
    expect(whiteboardLabel(emptyWhiteboard())).toBe('Empty whiteboard');
  });

  it('wraps note text into its box', () => {
    expect(wrapWhiteboardText('one two three four', 9, 5)).toEqual(['one two', 'three', 'four']);
    expect(wrapWhiteboardText('abcdefghijkl', 5, 5)).toEqual(['abcde', 'fghij', 'kl']);
    expect(wrapWhiteboardText('a\n\nb', 5, 5)).toEqual(['a', '', 'b']);
    expect(wrapWhiteboardText('one two three four', 9, 2)).toEqual(['one two', 'three…']);
  });

  it('draws SVG with nothing that loads or runs', () => {
    const spec = whiteboardSvg(parseWhiteboard(scene([box, note, pen, { id: 'a', k: 'arrow', c: 'green', s: 3, p: [0, 0, 100, 0] }])));
    const json = JSON.stringify(spec);
    expect(json).not.toMatch(/script|href|style|url\(|foreignObject|<|on[a-z]+":/i);
    const [tag, attrs] = spec as [string, Record<string, unknown>];
    expect(tag).toBe('http://www.w3.org/2000/svg svg');
    expect(attrs).toMatchObject({ viewBox: '0 0 1600 900', role: 'img', 'aria-label': 'Whiteboard: Ship in May' });
    expect(json).toContain('"data-item":"r1"');
    expect(json).toContain('"points":"100,0 ');
  });
});

describe('the whiteboard node (C2)', () => {
  const fence = (body: string) => `\`\`\`whiteboard\n${body}\n\`\`\``;

  it('reads and writes ```whiteboard fences, keeping only what fits', () => {
    const doc = markdownToDoc(`# Plan\n\n${fence(JSON.stringify({ h: 600, items: [note, { k: 'bogus' }] }))}\n\nAfter`);
    const node = doc.content!.find((n) => n.type === 'whiteboard')!;
    expect(node.attrs!['scene']).toBe(scene([note], 600));
    const back = docToMarkdown(schema.nodeFromJSON(doc));
    expect(back).toContain(fence(scene([note], 600)));
    expect(back).toContain('After');

    expect(markdownToDoc(fence('{oops')).content![0]).toMatchObject({ type: 'whiteboard', attrs: { scene: scene([]) } });
    expect(markdownToDoc('```json\n{}\n```').content![0]!.type).toBe('codeBlock');
  });

  it('is searchable by its words and hashed by its scene', () => {
    const doc = schema.nodeFromJSON(markdownToDoc(fence(scene([note]))));
    const block = doc.child(0);
    expect(blockText(block)).toBe('Ship in May');
    const projection = buildProjection(doc);
    expect(projection.blocks[0]).toMatchObject({ type: 'whiteboard', text: 'Ship in May' });
    const moved = schema.nodeFromJSON(markdownToDoc(fence(scene([{ ...note, x: 101 } as WhiteboardItem]))));
    expect(buildProjection(moved).blocks[0]!.hash).not.toBe(projection.blocks[0]!.hash);
  });

  it('copies as a figure with the scene and its drawing', () => {
    const node = schema.nodes['whiteboard']!.create({ scene: scene([note]) });
    const spec = node.type.spec.toDOM!(node) as [string, Record<string, string>, unknown];
    expect(spec[0]).toBe('figure');
    expect(spec[1]['data-whiteboard']).toBe(scene([note]));
    expect((spec[2] as [string])[0]).toBe('http://www.w3.org/2000/svg svg');
    // A scene written straight into the attribute is drawn as it may be kept.
    const raw = schema.nodes['whiteboard']!.create({ scene: '{"items":[{"k":"note","x":1,"y":1,"w":40,"h":40,"t":"x","c":"evil"}]}' });
    expect((raw.type.spec.toDOM!(raw) as [string, Record<string, string>])[1]['data-whiteboard']).toContain('"c":"yellow"');
    expect(DOMSerializer).toBeDefined();
  });
});
