// Whiteboards (C2 `whiteboard {scene}`): a drawing kept in the document as JSON, drawn as SVG by this module alone,
// so the editor, the reader, public pages and exports draw it the same way and nothing else parses it. A scene comes
// from anywhere (any client can write the attribute, Markdown can hold any fence), so every reader goes through
// `parseWhiteboard`, which never throws and keeps only what fits: known kinds, palette colours, whole numbers on the
// board, bounded text and point counts. The SVG holds no script, link, style, image or reference to anything.
import type { DOMOutputSpec } from '@tiptap/pm/model';

/** The board's width in scene units; its height is the scene's `h`. Everything is drawn with this viewBox. */
export const WHITEBOARD_WIDTH = 1600;
export const WHITEBOARD_MIN_HEIGHT = 300;
export const WHITEBOARD_DEFAULT_HEIGHT = 900;
export const WHITEBOARD_MAX_HEIGHT = 3600;
/** Items past this many are dropped (the first ones stay). */
export const WHITEBOARD_MAX_ITEMS = 1000;
/** Characters of one text or note. */
export const WHITEBOARD_MAX_TEXT = 500;
/** Points of one pen stroke (pairs); a longer stroke keeps its first points. */
export const WHITEBOARD_MAX_POINTS = 2000;

export const WHITEBOARD_COLORS = ['ink', 'gray', 'red', 'orange', 'yellow', 'green', 'blue', 'purple'] as const;
export const WHITEBOARD_NOTE_COLORS = ['yellow', 'pink', 'green', 'blue', 'purple', 'gray'] as const;
export type WhiteboardColor = (typeof WHITEBOARD_COLORS)[number];
export type WhiteboardNoteColor = (typeof WHITEBOARD_NOTE_COLORS)[number];
/** 1 thin, 2 medium, 3 thick (strokes); 1 small, 2 medium, 3 large (text). */
export type WhiteboardSize = 1 | 2 | 3;

/** A freehand stroke, or a straight line or arrow: `p` is flat `[x0, y0, x1, y1, …]` (a line has two points). */
export interface WhiteboardStroke {
  id: string;
  k: 'pen' | 'line' | 'arrow';
  c: WhiteboardColor;
  s: WhiteboardSize;
  p: number[];
}
/** A rectangle, ellipse or diamond in the box `x, y, w, h`; `f` fills it with a tint of its colour. */
export interface WhiteboardShape {
  id: string;
  k: 'rect' | 'ellipse' | 'diamond';
  c: WhiteboardColor;
  s: WhiteboardSize;
  f: boolean;
  x: number;
  y: number;
  w: number;
  h: number;
}
/** Text with its top left at `x, y`; lines break at `\n`. */
export interface WhiteboardText {
  id: string;
  k: 'text';
  c: WhiteboardColor;
  z: WhiteboardSize;
  x: number;
  y: number;
  t: string;
}
/** A sticky note: a coloured box with wrapped text. */
export interface WhiteboardNote {
  id: string;
  k: 'note';
  c: WhiteboardNoteColor;
  x: number;
  y: number;
  w: number;
  h: number;
  t: string;
}
export type WhiteboardItem = WhiteboardStroke | WhiteboardShape | WhiteboardText | WhiteboardNote;

export interface WhiteboardScene {
  v: 1;
  /** The board's height (its width is `WHITEBOARD_WIDTH`). */
  h: number;
  /** Bottom to top. */
  items: WhiteboardItem[];
}

/** A change to a scene, as the editor makes them: applied to whatever the document holds now (`applyWhiteboardOps`). */
export type WhiteboardOp =
  | { op: 'add'; items: WhiteboardItem[] }
  /** Replaces items by `id`; an item someone else removed meanwhile stays removed. */
  | { op: 'update'; items: WhiteboardItem[] }
  | { op: 'remove'; ids: string[] }
  | { op: 'height'; h: number };

const ID = /^[a-z0-9]{1,16}$/;
/** Control characters (except line feeds), lone surrogates and the bidi overrides go; tabs become spaces. */
// eslint-disable-next-line no-control-regex
const UNSAFE_TEXT = /[\u0000-\u0008\u000b-\u001f\u007f-\u009f‪-‮⁦-⁩]|[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/g;

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);
const clamp = (n: number, min: number, max: number) => Math.min(max, Math.max(min, n));
const whole = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? Math.round(v) : undefined);
const size = (v: unknown): WhiteboardSize => (v === 1 || v === 3 ? v : 2);
const color = (v: unknown): WhiteboardColor => (WHITEBOARD_COLORS.includes(v as never) ? (v as WhiteboardColor) : 'ink');
const noteColor = (v: unknown): WhiteboardNoteColor =>
  WHITEBOARD_NOTE_COLORS.includes(v as never) ? (v as WhiteboardNoteColor) : 'yellow';

function cleanText(v: unknown): string {
  if (typeof v !== 'string') return '';
  const text = v.replace(/\r\n?/g, '\n').replace(/\t/g, ' ').replace(UNSAFE_TEXT, '');
  return Array.from(text).slice(0, WHITEBOARD_MAX_TEXT).join('').trimEnd();
}

/** An empty board. */
export function emptyWhiteboard(): WhiteboardScene {
  return { v: 1, h: WHITEBOARD_DEFAULT_HEIGHT, items: [] };
}

/** A new item ID: 10 random base-36 characters. */
export function newWhiteboardId(): string {
  const bytes = new Uint8Array(10);
  globalThis.crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => (b % 36).toString(36)).join('');
}

/** A box on a board of height `boardH`: at least 8 units each way, inside the board. */
function box(raw: Record<string, unknown>, boardH: number): { x: number; y: number; w: number; h: number } | undefined {
  const x = whole(raw['x']);
  const y = whole(raw['y']);
  const w = whole(raw['w']);
  const h = whole(raw['h']);
  if (x === undefined || y === undefined || w === undefined || h === undefined) return undefined;
  const bx = clamp(x, 0, WHITEBOARD_WIDTH - 8);
  const by = clamp(y, 0, boardH - 8);
  return { x: bx, y: by, w: clamp(w, 8, WHITEBOARD_WIDTH - bx), h: clamp(h, 8, boardH - by) };
}

function points(raw: unknown, boardH: number, max: number): number[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  const out: number[] = [];
  for (let i = 0; i + 1 < raw.length && out.length < max * 2; i += 2) {
    const x = whole(raw[i]);
    const y = whole(raw[i + 1]);
    if (x === undefined || y === undefined) return undefined;
    out.push(clamp(x, 0, WHITEBOARD_WIDTH), clamp(y, 0, boardH));
  }
  return out.length >= 4 ? out : undefined;
}

/** One item as it may be kept, or undefined; `id` is checked by the caller. */
function item(raw: Record<string, unknown>, id: string, boardH: number): WhiteboardItem | undefined {
  switch (raw['k']) {
    case 'pen':
    case 'line':
    case 'arrow': {
      const k = raw['k'];
      const p = points(raw['p'], boardH, k === 'pen' ? WHITEBOARD_MAX_POINTS : 2);
      return p ? { id, k, c: color(raw['c']), s: size(raw['s']), p } : undefined;
    }
    case 'rect':
    case 'ellipse':
    case 'diamond': {
      const b = box(raw, boardH);
      return b ? { id, k: raw['k'], c: color(raw['c']), s: size(raw['s']), f: raw['f'] === true, ...b } : undefined;
    }
    case 'text': {
      const x = whole(raw['x']);
      const y = whole(raw['y']);
      const t = cleanText(raw['t']);
      if (x === undefined || y === undefined || !t.trim()) return undefined;
      return { id, k: 'text', c: color(raw['c']), z: size(raw['z']), x: clamp(x, 0, WHITEBOARD_WIDTH - 8), y: clamp(y, 0, boardH - 8), t };
    }
    case 'note': {
      const b = box(raw, boardH);
      return b ? { id, k: 'note', c: noteColor(raw['c']), ...b, t: cleanText(raw['t']) } : undefined;
    }
    default:
      return undefined;
  }
}

/**
 * A scene as it may be kept, from anything (parsed JSON, an attribute, a model's output). Never throws: unknown
 * kinds, items without the numbers they need and text that is only spaces are dropped; colours outside the palette
 * become ink (yellow for notes); numbers are rounded and kept on the board; IDs that aren't short lower-case words, or
 * repeat, are replaced by `n<index>`.
 */
export function normalizeWhiteboard(value: unknown): WhiteboardScene {
  if (!isObject(value)) return emptyWhiteboard();
  const h = clamp(whole(value['h']) ?? WHITEBOARD_DEFAULT_HEIGHT, WHITEBOARD_MIN_HEIGHT, WHITEBOARD_MAX_HEIGHT);
  const items: WhiteboardItem[] = [];
  const seen = new Set<string>();
  const raw = Array.isArray(value['items']) ? value['items'] : [];
  for (let i = 0; i < raw.length && items.length < WHITEBOARD_MAX_ITEMS; i++) {
    const entry: unknown = raw[i];
    if (!isObject(entry)) continue;
    let id = typeof entry['id'] === 'string' && ID.test(entry['id']) ? entry['id'] : `n${i}`;
    for (let k = 0; seen.has(id); k++) id = `n${i}x${k}`;
    const kept = item(entry, id, h);
    if (!kept) continue;
    seen.add(id);
    items.push(kept);
  }
  return { v: 1, h, items };
}

/** A scene from its JSON text; anything that isn't JSON is an empty board. */
export function parseWhiteboard(source: unknown): WhiteboardScene {
  if (typeof source !== 'string' || !source.trim()) return emptyWhiteboard();
  try {
    return normalizeWhiteboard(JSON.parse(source));
  } catch {
    return emptyWhiteboard();
  }
}

/** The scene's JSON with every key in one order, so the same drawing is always the same text (and block hash). */
export function serializeWhiteboard(scene: WhiteboardScene): string {
  const items = scene.items.map((i) => {
    switch (i.k) {
      case 'pen':
      case 'line':
      case 'arrow':
        return { id: i.id, k: i.k, c: i.c, s: i.s, p: i.p };
      case 'rect':
      case 'ellipse':
      case 'diamond':
        return { id: i.id, k: i.k, c: i.c, s: i.s, f: i.f, x: i.x, y: i.y, w: i.w, h: i.h };
      case 'text':
        return { id: i.id, k: i.k, c: i.c, z: i.z, x: i.x, y: i.y, t: i.t };
      case 'note':
        return { id: i.id, k: i.k, c: i.c, x: i.x, y: i.y, w: i.w, h: i.h, t: i.t };
    }
  });
  return JSON.stringify({ v: 1, h: scene.h, items });
}

/** `serializeWhiteboard(parseWhiteboard(source))`: the kept form of any scene text. */
export function canonicalWhiteboard(source: unknown): string {
  return serializeWhiteboard(parseWhiteboard(source));
}

/** Applies the editor's changes, in order, to the scene the document holds now; the result is normalized. */
export function applyWhiteboardOps(scene: WhiteboardScene, ops: readonly WhiteboardOp[]): WhiteboardScene {
  let h = scene.h;
  let items = scene.items.slice();
  for (const op of ops) {
    switch (op.op) {
      case 'add': {
        const ids = new Set(op.items.map((i) => i.id));
        items = [...items.filter((i) => !ids.has(i.id)), ...op.items];
        break;
      }
      case 'update': {
        const next = new Map(op.items.map((i) => [i.id, i]));
        items = items.map((i) => next.get(i.id) ?? i);
        break;
      }
      case 'remove': {
        const ids = new Set(op.ids);
        items = items.filter((i) => !ids.has(i.id));
        break;
      }
      case 'height':
        h = op.h;
        break;
    }
  }
  return normalizeWhiteboard({ v: 1, h, items });
}

/** What a scene says in words, for search, the AI and screen readers: its texts and notes, top to bottom. */
export function whiteboardText(scene: WhiteboardScene): string {
  return scene.items
    .filter((i): i is WhiteboardText | WhiteboardNote => i.k === 'text' || i.k === 'note')
    .map((i) => i.t.replace(/\s+/g, ' ').trim())
    .filter(Boolean)
    .join(' ');
}

/** The SVG's accessible name: "Whiteboard", with its words when it has some (at most 300 characters). */
export function whiteboardLabel(scene: WhiteboardScene): string {
  const text = whiteboardText(scene);
  if (!text) return scene.items.length ? 'Whiteboard drawing' : 'Empty whiteboard';
  const label = `Whiteboard: ${text}`;
  return label.length > 300 ? `${label.slice(0, 299)}…` : label;
}

// ---- Drawing ----------------------------------------------------------------------------------------------------

/** Colours for exports and anywhere without the app's styles; the app restyles `wb-c-*` classes for its themes. */
export const WHITEBOARD_HEX: Record<WhiteboardColor, string> = {
  ink: '#1f2937',
  gray: '#6b7280',
  red: '#dc2626',
  orange: '#ea580c',
  yellow: '#ca8a04',
  green: '#16a34a',
  blue: '#2563eb',
  purple: '#9333ea',
};
export const WHITEBOARD_NOTE_HEX: Record<WhiteboardNoteColor, string> = {
  yellow: '#fef08a',
  pink: '#fbcfe8',
  green: '#bbf7d0',
  blue: '#bfdbfe',
  purple: '#e9d5ff',
  gray: '#e5e7eb',
};
/** Stroke widths and font sizes by size, in scene units. */
export const WHITEBOARD_STROKE = { 1: 3, 2: 6, 3: 12 } as const;
export const WHITEBOARD_FONT = { 1: 24, 2: 36, 3: 56 } as const;
const NOTE_FONT = 22;
const NOTE_PAD = 14;
const LINE_HEIGHT = 1.25;
const FONT_FAMILY = 'Inter, system-ui, -apple-system, Segoe UI, Roboto, sans-serif';

const SVG = 'http://www.w3.org/2000/svg';
const el = (tag: string, attrs: Record<string, string | number>, ...children: (DOMOutputSpec | string)[]): DOMOutputSpec =>
  [`${SVG} ${tag}`, attrs, ...children] as DOMOutputSpec;

/** `text` broken into lines of at most `perLine` characters (words kept whole when they fit), at most `maxLines`. */
export function wrapWhiteboardText(text: string, perLine: number, maxLines: number): string[] {
  const width = Math.max(1, perLine);
  const out: string[] = [];
  for (const paragraph of text.split('\n')) {
    let line = '';
    for (const word of paragraph.split(/ +/)) {
      const chars = Array.from(word);
      let at = 0;
      for (; chars.length - at > width; at += width) {
        if (line) {
          out.push(line);
          line = '';
        }
        out.push(chars.slice(at, at + width).join(''));
      }
      const rest = at ? chars.slice(at).join('') : word;
      if (!line) line = rest;
      else if (Array.from(`${line} ${rest}`).length <= width) line = `${line} ${rest}`;
      else {
        out.push(line);
        line = rest;
      }
    }
    out.push(line);
  }
  if (out.length <= maxLines) return out;
  const kept = out.slice(0, Math.max(0, maxLines));
  if (kept.length) kept[kept.length - 1] = `${Array.from(kept[kept.length - 1]!).slice(0, width - 1).join('')}…`;
  return kept;
}

function textLines(lines: string[], x: number, y: number, fontSize: number, attrs: Record<string, string | number>): DOMOutputSpec {
  const spans = lines.map((line, i) =>
    el('tspan', { x, y: Math.round(y + fontSize * (0.9 + i * LINE_HEIGHT)) }, line || ' '),
  );
  return el('text', { ...attrs, 'font-size': fontSize, 'font-family': FONT_FAMILY }, ...spans);
}

function arrowHead(p: number[], width: number): string {
  const [x1, y1, x2, y2] = p as [number, number, number, number];
  const angle = Math.atan2(y2 - y1, x2 - x1);
  const length = 14 + width * 2.5;
  const spread = Math.PI / 7;
  const at = (a: number) => `${Math.round(x2 - length * Math.cos(a))},${Math.round(y2 - length * Math.sin(a))}`;
  return `${x2},${y2} ${at(angle - spread)} ${at(angle + spread)}`;
}

/** One item's SVG, with the class names the app styles and the attributes an export needs. */
export function whiteboardItemSvg(i: WhiteboardItem): DOMOutputSpec {
  switch (i.k) {
    case 'pen':
    case 'line':
    case 'arrow': {
      const width = WHITEBOARD_STROKE[i.s];
      const stroke = { class: `wb-stroke wb-c-${i.c}`, stroke: WHITEBOARD_HEX[i.c], 'stroke-width': width, 'stroke-linecap': 'round', 'stroke-linejoin': 'round', fill: 'none' };
      const d = `M${i.p.slice(0, 2).join(' ')}${i.p.length > 2 ? ` L${i.p.slice(2).join(' ')}` : ''}`;
      if (i.k !== 'arrow') return el('path', { ...stroke, d, 'data-item': i.id });
      return el(
        'g',
        { 'data-item': i.id },
        el('path', { ...stroke, d }),
        el('polygon', { class: `wb-fill wb-c-${i.c}`, fill: WHITEBOARD_HEX[i.c], points: arrowHead(i.p, width) }),
      );
    }
    case 'rect':
    case 'ellipse':
    case 'diamond': {
      const attrs = {
        class: `wb-stroke wb-c-${i.c}${i.f ? ' wb-filled' : ''}`,
        stroke: WHITEBOARD_HEX[i.c],
        'stroke-width': WHITEBOARD_STROKE[i.s],
        'stroke-linejoin': 'round',
        fill: i.f ? WHITEBOARD_HEX[i.c] : 'none',
        'fill-opacity': i.f ? 0.18 : 1,
        'data-item': i.id,
      };
      if (i.k === 'rect') return el('rect', { ...attrs, x: i.x, y: i.y, width: i.w, height: i.h, rx: 10 });
      if (i.k === 'ellipse') {
        return el('ellipse', { ...attrs, cx: i.x + i.w / 2, cy: i.y + i.h / 2, rx: i.w / 2, ry: i.h / 2 });
      }
      const cx = i.x + i.w / 2;
      const cy = i.y + i.h / 2;
      return el('polygon', { ...attrs, points: `${cx},${i.y} ${i.x + i.w},${cy} ${cx},${i.y + i.h} ${i.x},${cy}` });
    }
    case 'text': {
      const fontSize = WHITEBOARD_FONT[i.z];
      return el(
        'g',
        { 'data-item': i.id },
        textLines(i.t.split('\n'), i.x, i.y, fontSize, { class: `wb-text wb-c-${i.c}`, fill: WHITEBOARD_HEX[i.c] }),
      );
    }
    case 'note': {
      const perLine = Math.floor((i.w - NOTE_PAD * 2) / (NOTE_FONT * 0.55));
      const maxLines = Math.floor((i.h - NOTE_PAD * 2) / (NOTE_FONT * LINE_HEIGHT));
      return el(
        'g',
        { 'data-item': i.id },
        el('rect', {
          class: `wb-note wb-n-${i.c}`,
          fill: WHITEBOARD_NOTE_HEX[i.c],
          x: i.x,
          y: i.y,
          width: i.w,
          height: i.h,
          rx: 6,
        }),
        textLines(wrapWhiteboardText(i.t, perLine, maxLines), i.x + NOTE_PAD, i.y + NOTE_PAD - 4, NOTE_FONT, {
          class: 'wb-note-text',
          fill: '#1f2937',
        }),
      );
    }
  }
}

/** The whole board as an SVG element spec (`viewBox 0 0 1600 h`), named for screen readers. */
export function whiteboardSvg(scene: WhiteboardScene): DOMOutputSpec {
  return el(
    'svg',
    {
      class: 'whiteboard-svg',
      viewBox: `0 0 ${WHITEBOARD_WIDTH} ${scene.h}`,
      role: 'img',
      'aria-label': whiteboardLabel(scene),
    },
    el('rect', { class: 'wb-bg', x: 0, y: 0, width: WHITEBOARD_WIDTH, height: scene.h, fill: '#ffffff' }),
    ...scene.items.map(whiteboardItemSvg),
  );
}
