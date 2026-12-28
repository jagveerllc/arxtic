// Untrusted documents in, valid documents out. Any client can write anything into a Y.Doc (unknown nodes and
// marks, text at the top, a section inside a section, an attribute that is an object), and JSON can come from
// anywhere. These functions never throw and never mutate their input: they rebuild a document that fits the
// schema, keeping as much content as they can.
import { Fragment, Mark, type ContentMatch, type MarkType, type Node as PMNode, type NodeType, type Schema } from '@tiptap/pm/model';
import { XmlElement, XmlText, type XmlFragment } from 'yjs';
import { isAllowedHref } from './text.js';
import { CALLOUT_TONES, MENTION_KINDS, blockSuggestion, isUuid } from './types.js';
import { mentionText } from './values.js';

type Json = Record<string, unknown>;

/**
 * Nesting deeper than this is flattened: its text is kept, its structure dropped. The collab service refuses
 * updates that would nest deeper, so it never has to write this flattening back (deleting a deep subtree overflows
 * Yjs's stack).
 */
export const MAX_DEPTH = 64;

/** A UUID as stored: lower-cased if it was upper-case; undefined if it isn't one. */
const lowerUuid = (v: unknown): string | undefined => (typeof v === 'string' && isUuid(v.toLowerCase()) ? v.toLowerCase() : undefined);

const isObject = (v: unknown): v is Json => typeof v === 'object' && v !== null && !Array.isArray(v);
const own = (o: object, key: string) => Object.prototype.hasOwnProperty.call(o, key);

/** An attribute value checked against what the schema expects; undefined means "use the default". */
function coerce(name: string, value: unknown, fallback: unknown): unknown {
  switch (name) {
    case 'suggestion':
      // An upper-case UUID is lower-cased; any other ID drops the suggestion (C2, "IDs must be UUIDs").
      return blockSuggestion({ suggestion: isObject(value) ? { ...value, id: lowerUuid(value['id']) } : value }) ?? null;
    case 'sectionId':
    case 'suggestionId':
    case 'threadId':
      return lowerUuid(value) ?? null;
    case 'level':
      return typeof value === 'number' && Number.isFinite(value) ? Math.min(3, Math.max(1, Math.round(value))) : undefined;
    case 'start':
      return typeof value === 'number' && Number.isFinite(value) ? Math.max(0, Math.trunc(value)) : undefined;
    case 'checked':
      return typeof value === 'boolean' ? value : undefined;
    case 'colspan':
    case 'rowspan':
      return typeof value === 'number' && Number.isInteger(value) && value >= 1 && value <= 1000 ? value : undefined;
    case 'colwidth':
      return value === null || (Array.isArray(value) && value.every((n) => typeof n === 'number' && Number.isFinite(n) && n > 0))
        ? (value as number[] | null)?.slice() ?? null
        : undefined;
    case 'align':
      return value === null || value === 'left' || value === 'center' || value === 'right' ? value : undefined;
    case 'width':
      return value === null || (typeof value === 'number' && Number.isFinite(value) && value > 0) ? value : undefined;
    case 'tone':
      return CALLOUT_TONES.includes(value as never) ? value : undefined;
    case 'kind':
      return MENTION_KINDS.includes(value as never) ? value : undefined;
    default:
      // Strings, or null where null is the default. Never an object: it could break every String() downstream.
      return typeof value === 'string' || (value === null && fallback === null) ? value : undefined;
  }
}

/** The attributes the schema knows, read as own properties only (no `__proto__` tricks). */
function attrsFor(spec: Record<string, { default?: unknown }> | undefined, raw: unknown): Json {
  const out: Json = {};
  if (!isObject(raw) || !spec) return out;
  for (const name of Object.keys(spec)) {
    if (!own(raw, name)) continue;
    const value = coerce(name, raw[name], spec[name]?.default);
    if (value !== undefined) out[name] = value;
  }
  return out;
}

function marksFrom(raw: unknown, schema: Schema): readonly Mark[] {
  if (!Array.isArray(raw)) return Mark.none;
  let set: readonly Mark[] = Mark.none;
  for (const m of raw) {
    if (!isObject(m) || typeof m['type'] !== 'string' || !own(schema.marks, m['type'])) continue;
    const type: MarkType = schema.marks[m['type']]!;
    const attrs = attrsFor(type.spec.attrs as Record<string, { default?: unknown }> | undefined, m['attrs']);
    if (type.name === 'link' && !isAllowedHref(attrs['href'])) continue;
    // A suggestion or comment mark whose ID isn't a UUID goes; its text stays as it is.
    if ((type.name === 'suggestionInsert' || type.name === 'suggestionDelete') && !isUuid(attrs['suggestionId'])) continue;
    if (type.name === 'comment' && !isUuid(attrs['threadId'])) continue;
    // One mark per type (except comments, which may overlap): addToSet keeps the last.
    set = type.create(attrs).addToSet(set);
  }
  return set;
}

/** The inline content of a node: its own inline children, or those of its descendants. */
function inlineOf(node: PMNode): PMNode[] {
  if (node.isInline) return [node];
  const out: PMNode[] = [];
  node.forEach((c) => out.push(...inlineOf(c)));
  return out;
}

/** Inline content as plain text, for nodes that hold only text (code blocks, summaries). */
function asText(nodes: PMNode[], schema: Schema, code: boolean): PMNode[] {
  const out: PMNode[] = [];
  for (const n of nodes) {
    const text = n.isText
      ? (n.text ?? '')
      : n.type.name === 'mention'
        ? mentionText(n.attrs)
        : n.type.name === 'hardBreak'
          ? code ? '\n' : ' '
          : '';
    if (text) out.push(code ? schema.text(text) : schema.text(text, n.marks));
  }
  return out;
}

/**
 * Where `child` can go from `match`: wrapped (a paragraph in a list item, a cell in a row), possibly after the
 * required nodes before it (an empty summary before a details' content). Null if it can't.
 */
function place(match: ContentMatch, child: PMNode): { nodes: PMNode[]; match: ContentMatch } | null {
  const filler: PMNode[] = [];
  let m: ContentMatch | null = match;
  for (let k = 0; m && k < 3; k++) {
    const wrapping = m.findWrapping(child.type);
    const wrapped = wrapping?.reduceRight<PMNode | null>((inner, t) => (inner ? t.createAndFill(null, inner) : null), child);
    const next = wrapped ? m.matchType(wrapped.type) : null;
    if (wrapped && next) return { nodes: [...filler, wrapped], match: next };
    // Fill the next required node with its defaults and try again after it.
    const type = m.defaultType;
    const node = type?.createAndFill();
    if (!type || !node) return null;
    filler.push(node);
    m = m.matchType(type);
  }
  return null;
}

/** Fits children into a container's content expression, wrapping, unwrapping or dropping what doesn't fit. */
function fit(type: NodeType, attrs: Json, children: PMNode[], schema: Schema): PMNode {
  if (type.isTextblock) {
    const inline = children.flatMap(inlineOf);
    const textOnly = !type.contentMatch.matchType(schema.nodes['hardBreak']!);
    // Code holds plain text; other text-only blocks (summaries) keep their marks.
    const content = (textOnly ? asText(inline, schema, type.spec.code === true) : inline).map((n) =>
      n.mark(n.marks.filter((m) => type.allowsMarkType(m.type))),
    );
    return type.createAndFill(attrs, Fragment.from(content)) ?? type.create(attrs);
  }
  const paragraph = schema.nodes['paragraph']!;
  const queue: PMNode[] = [];
  let run: PMNode[] = [];
  const flush = () => {
    if (run.length) queue.push(paragraph.create(null, run));
    run = [];
  };
  for (const child of children) {
    // A section anywhere but at the top is unwrapped.
    if (child.type.name === 'liveSection' && type !== schema.topNodeType) {
      flush();
      child.forEach((c) => queue.push(c));
    } else if (child.isInline) run.push(child);
    else {
      flush();
      queue.push(child);
    }
  }
  flush();

  let match = type.contentMatch;
  const out: PMNode[] = [];
  // The children still to place, as a stack (the next one last), so that taking the next and putting a container's
  // children back are O(1) however wide the node is.
  const pending = queue.reverse();
  while (pending.length) {
    const child = pending.pop()!;
    const next = match.matchType(child.type);
    if (next) {
      out.push(child);
      match = next;
      continue;
    }
    const placed = place(match, child);
    if (placed) {
      for (const node of placed.nodes) out.push(node);
      match = placed.match;
    } else if (!child.isLeaf && !child.isTextblock && child.childCount) {
      // A container that doesn't fit gives up its children.
      for (let k = child.childCount - 1; k >= 0; k--) pending.push(child.child(k));
    } else if (child.isTextblock && child.type !== paragraph && child.content.size) {
      pending.push(paragraph.create(null, inlineOf(child)));
    }
    // Anything else is dropped.
  }
  return type.createAndFill(attrs, Fragment.from(out)) ?? type.createAndFill(attrs) ?? type.create(attrs);
}

function nodesFrom(raw: unknown, schema: Schema, depth: number): PMNode[] {
  if (!isObject(raw) || typeof raw['type'] !== 'string') return [];
  const name = raw['type'];
  if (name === 'text') {
    const text = raw['text'];
    return typeof text === 'string' && text ? [schema.text(text, marksFrom(raw['marks'], schema))] : [];
  }
  const children = depth < MAX_DEPTH && Array.isArray(raw['content']) ? raw['content'].flatMap((c) => nodesFrom(c, schema, depth + 1)) : [];
  const type = own(schema.nodes, name) ? schema.nodes[name] : undefined;
  // An unknown node (or a nested doc) gives up its children.
  if (!type || type === schema.topNodeType || type.name === 'text') return children;
  const attrs = attrsFor(type.spec.attrs as Record<string, { default?: unknown }> | undefined, raw['attrs']);
  // An embed whose section ID isn't a UUID refers to nothing: it goes (C42.1). One anywhere but at the top is dropped
  // by fit, as it fits nowhere else.
  if (type.name === 'sectionEmbed' && !isUuid(attrs['sectionId'])) return [];
  if (type.isLeaf) return [type.create(attrs, null, type.isInline ? marksFrom(raw['marks'], schema) : undefined)];
  // A section whose ID isn't a UUID is unwrapped: its content stays, as plain blocks.
  if (type.name === 'liveSection' && !isUuid(attrs['sectionId'])) return children;
  return [fit(type, attrs, children, schema)];
}

/**
 * A valid document from untrusted ProseMirror JSON: unknown nodes are unwrapped and unknown marks dropped,
 * nested sections unwrapped, embeds anywhere but at the top dropped, stray text put in paragraphs, attributes checked by type (anything unexpected takes
 * its default), and content fitted to the schema. Never throws.
 */
export function repairDoc(json: unknown, schema: Schema): PMNode {
  try {
    const content = isObject(json) && Array.isArray(json['content']) ? json['content'] : [];
    const children = content.flatMap((c) => nodesFrom(c, schema, 1));
    return fit(schema.topNodeType, {}, children, schema);
  } catch {
    return schema.topNodeType.createAndFill()!;
  }
}

/** y-prosemirror names a mark that may overlap itself `<name>--<hash>`. */
const markName = (attr: string) => /^(.*)--[a-zA-Z0-9+/=]{8}$/.exec(attr)?.[1] ?? attr;

/** The JSON of one Y type, read defensively (a bad item is skipped, never thrown). */
function readY(item: unknown, schema: Schema, depth: number): Json[] {
  try {
    if (item instanceof XmlText) {
      return item.toDelta().flatMap((d: { insert?: unknown; attributes?: unknown }) => {
        if (typeof d.insert !== 'string' || !d.insert) return [];
        const attributes = isObject(d.attributes) ? d.attributes : {};
        const marks = Object.keys(attributes).map((key) => {
          const value = attributes[key];
          return { type: markName(key), attrs: isObject(value) ? value : {} };
        });
        return [{ type: 'text', text: d.insert, marks }];
      });
    }
    if (item instanceof XmlElement) {
      const name = item.nodeName;
      const type = own(schema.nodes, name) ? schema.nodes[name] : undefined;
      const attrs: Json = {};
      // Only the attributes the schema knows, by name: never a `__proto__` key.
      for (const key of Object.keys(type?.spec.attrs ?? {})) {
        const value: unknown = item.getAttribute(key);
        if (value !== undefined) attrs[key] = value;
      }
      const content = depth < MAX_DEPTH ? item.toArray().flatMap((c) => readY(c, schema, depth + 1)) : [];
      return [{ type: name, attrs, content }];
    }
  } catch {
    // Skipped.
  }
  return [];
}

/** Reads a Y.XmlFragment into a valid document, without changing it. Never throws. */
export function readYFragment(fragment: XmlFragment, schema: Schema): PMNode {
  let content: Json[];
  try {
    content = fragment.toArray().flatMap((c) => readY(c, schema, 1));
  } catch {
    content = [];
  }
  return repairDoc({ type: 'doc', content }, schema);
}

/** The node an element is as it is written, as y-tiptap makes it for an editor. Throws when the schema doesn't hold it. */
function writtenNode(element: XmlElement, schema: Schema): PMNode {
  const content = element.toArray().flatMap((child): PMNode | PMNode[] => {
    if (child instanceof XmlElement) return writtenNode(child, schema);
    if (!(child instanceof XmlText) || !schema.nodes[element.nodeName]?.inlineContent) throw new TypeError('Nothing an editor writes here');
    return child.toDelta().map((d: { insert?: unknown; attributes?: Json }) => {
      if (typeof d.insert !== 'string') throw new TypeError('Not text');
      return schema.text(d.insert, Object.entries(d.attributes ?? {}).map(([key, attrs]) => schema.mark(markName(key), attrs as Json)));
    });
  });
  return schema.node(element.nodeName, element.getAttributes(), content);
}

/**
 * Whether an element of the document, standing in `parent`, is as it is written what it is read as (`read`, from
 * readYBlock), with nothing to repair. An editor (y-tiptap) shows elements as they are written, and removes those the
 * schema doesn't hold.
 */
export function fitsYBlock(element: XmlElement, parent: NodeType, read = readYBlock(element, parent.schema)): boolean {
  try {
    const written = writtenNode(element, parent.schema);
    return parent.contentMatch.matchType(written.type) !== null && read.length === 1 && read[0]!.eq(written);
  } catch {
    return false;
  }
}

/** The blocks an element at the top of the document is read as (readYFragment), whatever stands beside it. */
export function readYBlock(element: XmlElement, schema: Schema): readonly PMNode[] {
  return repairDoc({ type: 'doc', content: readY(element, schema, 1) }, schema).content.content;
}
