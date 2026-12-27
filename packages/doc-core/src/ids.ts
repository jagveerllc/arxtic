import type { Node as PMNode } from '@tiptap/pm/model';
import { BLOCK_ID_TYPES, blockSuggestion } from './types.js';

const ID_TYPES: ReadonlySet<string> = new Set(BLOCK_ID_TYPES);

/** Block IDs are UUIDs; anything else that is short and URL-safe is accepted too (for example, test fixtures). */
const VALID_ID = /^[A-Za-z0-9_-]{1,64}$/;

/** Whether a value is usable as a block ID as it stands (assignBlockIds replaces anything else). */
export const isValidBlockId = (value: unknown): value is string => typeof value === 'string' && VALID_ID.test(value);

/**
 * A new block ID: a UUID v4. `crypto.randomUUID` exists in Node and in browsers on secure origins only, so on
 * `http://<LAN address>` it falls back to `crypto.getRandomValues`, which every browser has.
 */
export function newId(): string {
  const c = globalThis.crypto;
  if (typeof c.randomUUID === 'function') return c.randomUUID();
  const b = c.getRandomValues(new Uint8Array(16));
  b[6] = (b[6]! & 0x0f) | 0x40;
  b[8] = (b[8]! & 0x3f) | 0x80;
  const h = Array.from(b, (x) => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/** Whether nodes of this type carry an `id` attribute. */
export const hasBlockId = (typeName: string): boolean => ID_TYPES.has(typeName);

export interface AssignBlockIdsOptions {
  /**
   * The most blocks to give a new ID; the rest keep what they have until a later call. A server repairing what a
   * client wrote caps each repair this way, so one update can't make it rewrite an unbounded number of blocks.
   */
  limit?: number;
}

/**
 * Returns `node` with an ID on every block that should have one. Missing, malformed and duplicate IDs (a pasted
 * or copied block keeps its original's ID) get a new one. Of blocks with the same ID the first keeps it, and one that
 * a pending suggestion adds keeps it only when no accepted block has it. Returns the same node when nothing changes.
 * UniqueID does this inside an editor; this is for documents and blocks built on the server, where no editor runs. Two
 * passes over the document, whatever the number of repairs.
 */
export function assignBlockIds(node: PMNode, generate: () => string = newId, opts: AssignBlockIdsOptions = {}): PMNode {
  const isAdded = (n: PMNode) => blockSuggestion(n.attrs)?.op === 'insert';
  const accepted = new Set<string>();
  const collect = (n: PMNode): boolean => {
    if (n.isText || isAdded(n)) return false;
    const id: unknown = n.attrs['id'];
    if (ID_TYPES.has(n.type.name) && isValidBlockId(id)) accepted.add(id);
    return true;
  };
  if (collect(node)) node.descendants(collect);
  const seen = new Set<string>();
  let left = opts.limit ?? Infinity;
  const visit = (n: PMNode, inAdded: boolean): PMNode => {
    if (n.isText) return n;
    const added = inAdded || isAdded(n);
    let attrs = n.attrs;
    if (ID_TYPES.has(n.type.name)) {
      const id: unknown = attrs['id'];
      const current = isValidBlockId(id) ? id : null;
      if ((current === null || seen.has(current) || (added && accepted.has(current))) && left > 0) {
        left--;
        let fresh = generate();
        while (seen.has(fresh) || accepted.has(fresh)) fresh = generate();
        attrs = { ...attrs, id: fresh };
        seen.add(fresh);
      } else if (current !== null) {
        seen.add(current);
      }
    }
    let changed = attrs !== n.attrs;
    const children: PMNode[] = [];
    n.content.forEach((child) => {
      const next = visit(child, added);
      if (next !== child) changed = true;
      children.push(next);
    });
    return changed ? n.type.create(attrs, children, n.marks) : n;
  };
  return visit(node, false);
}
