// Block patches (C3): a section run's edits applied as suggestions, or directly. The model returns whole
// replacement blocks; this module works out what actually changed, down to the words.
import { Fragment, type Mark, type Node as PMNode, type Schema } from '@tiptap/pm/model';
import type { EditorState, Transaction } from '@tiptap/pm/state';
import { Transform } from '@tiptap/pm/transform';
import { diffArrays } from 'diff';
import { acceptedFragment, isPendingInsertedItem } from './accepted.js';
import { blockText } from './block-text.js';
import { hasBlockId, newId } from './ids.js';
import { blockToMarkdown, markdownToBlocks } from './markdown.js';
import { blockHash } from './projection.js';
import { suggestionIdsIn } from './suggestions.js';
import { normalizeText, str } from './text.js';
import { MAX_EDIT_LENGTH, alignItems, wordTokens, type AlignStep } from './tokens.js';
import { blockSuggestion, isUuid } from './types.js';

export interface PatchEdit {
  op: 'replace' | 'insert_after' | 'insert_before' | 'delete';
  /**
   * A patchable block of the scope: a direct child of the section's liveSection, or in document scope a direct child
   * of the document outside every live section (a liveSection or sectionEmbed node itself only for an insert next to it).
   */
  block: string;
  /** Required except for `delete`. */
  markdown?: string;
  /** Required for `replace` and `delete`: the block's blockHash when the patch was made. */
  baseHash?: string;
}

export interface PatchConflict {
  /** Index of the edit in `edits`. */
  edit: number;
  reason: 'hash-mismatch' | 'missing-block' | 'outside-section' | 'invalid-markdown' | 'pending-suggestion' | 'section-node';
}

export interface PatchInput {
  /** The live section the patch may change, or null for document scope: the top-level blocks outside sections (C3). */
  sectionId: string | null;
  suggestionId: string;
  mode: 'suggest' | 'direct';
  edits: PatchEdit[];
}

export interface PatchResult {
  tr: Transaction;
  /** Indexes of the edits that were applied (an edit that changes nothing counts as applied). */
  applied: number[];
  conflicts: PatchConflict[];
  /**
   * One entry per edit, in order (C3): the document blocks holding that edit's change. The target of an in-place
   * replace or a delete; the new blocks of an insert; for a structural replace, the old block (pending deletion,
   * in suggest mode) and the new ones; the list or table an insert merged into. Empty for a conflict, and for an
   * edit that changes nothing.
   */
  editBlocks: string[][];
}

const LIST_TYPES = new Set(['bulletList', 'orderedList', 'taskList']);
/** Top-level nodes a patch may insert next to but never replace or delete (`section-node`). */
const SECTION_NODES = new Set(['liveSection', 'sectionEmbed']);
const CELL_TYPES = new Set(['tableCell', 'tableHeader']);
/** Marks that never make two words differ: suggestions and comment anchors. */
const IGNORED_MARKS = new Set(['suggestionInsert', 'suggestionDelete', 'comment']);
/**
 * Attributes Markdown can't express or that are bookkeeping, so they never make two nodes differ. `id` is a
 * block's own ID, but a mention's `id` is what it points to, so it counts there.
 */
const IGNORED_ATTRS = new Set(['suggestion', 'colwidth', 'width']);

/** An edit that can't be applied: it changes nothing. */
class EditConflict extends Error {
  constructor(readonly reason: PatchConflict['reason']) {
    super(reason);
  }
}

/** A change suggestion marks can't show in place: the caller replaces the whole block instead. */
class NeedsStructural extends Error {}

interface Ctx {
  /** Each edit, and each attempt at a diff in place, works on its own Transform; it is kept only if it works. */
  tr: Transform;
  schema: Schema;
  suggest: boolean;
  suggestionId: string;
  ins: Mark;
  del: Mark;
}

/** What earlier edits of the same patch did, for later ones. */
interface PatchState {
  /** Blocks replaced or deleted: their base hash no longer describes what an edit would change. */
  touched: Set<string>;
  /** A block replaced structurally, and the last block of its replacement (an insert after it goes after that). */
  replacedBy: Map<string, string>;
  /** A block deleted directly, and the block before it (null at the section's start). */
  deletedAfter: Map<string, string | null>;
  /** The empty paragraph left in a section whose only block was deleted directly; the next insert replaces it. */
  filler: string | null;
}

interface Located {
  node: PMNode;
  pos: number;
}

/**
 * Applies a patch to one live section, or in document scope (`sectionId: null`, for the assistant and agents) to the
 * top-level blocks outside live sections, where an insert next to a liveSection or sectionEmbed node is allowed but
 * replacing or deleting one is a `section-node` conflict, and a block inside a section is `outside-section`. Each edit is checked
 * and applied in order; an edit that can't be applied is a conflict and changes nothing. In `suggest` mode the changes become suggestion marks and `suggestion`
 * attributes carrying `suggestionId`; in `direct` mode they're applied as they are. The transaction has
 * `addToHistory: false`.
 */
export function applyBlockPatch(state: EditorState, input: PatchInput): PatchResult {
  if (input.mode !== 'suggest' && input.mode !== 'direct') throw new TypeError(`Unknown patch mode "${String(input.mode)}"`);
  // Suggestion IDs are lower-case UUIDs (C2): any other would be invisible to every reader of the document.
  if (!isUuid(input.suggestionId)) throw new TypeError('suggestionId must be a lower-case UUID');
  const { schema } = state;
  const tr = state.tr.setMeta('addToHistory', false);
  const base = {
    schema,
    suggest: input.mode === 'suggest',
    suggestionId: input.suggestionId,
    ins: schema.marks['suggestionInsert']!.create({ suggestionId: input.suggestionId }),
    del: schema.marks['suggestionDelete']!.create({ suggestionId: input.suggestionId }),
  };
  const patch: PatchState = { touched: new Set(), replacedBy: new Map(), deletedAfter: new Map(), filler: null };
  const applied: number[] = [];
  const conflicts: PatchConflict[] = [];
  const editBlocks: string[][] = [];
  input.edits.forEach((edit, index) => {
    if (!['replace', 'insert_after', 'insert_before', 'delete'].includes(edit.op)) {
      throw new TypeError(`Unknown patch op "${String(edit.op)}"`);
    }
    const sub = new Transform(tr.doc);
    try {
      const blocks = applyEdit({ ...base, tr: sub }, patch, input.sectionId, edit);
      for (const step of sub.steps) tr.step(step);
      applied.push(index);
      editBlocks.push([...new Set(blocks)]);
    } catch (e) {
      if (!(e instanceof EditConflict)) throw e;
      conflicts.push({ edit: index, reason: e.reason });
      editBlocks.push([]);
    }
  });
  return { tr, applied, conflicts, editBlocks };
}

/** Applies one edit; returns the blocks holding its change (see {@link PatchResult.editBlocks}). */
function applyEdit(ctx: Ctx, patch: PatchState, sectionId: string | null, edit: PatchEdit): string[] {
  const { tr } = ctx;
  // The scope's container: the section, or the document itself (its content starts at 0, so "pos" is -1).
  const section = sectionId === null ? { node: tr.doc, pos: -1 } : findSection(tr.doc, sectionId);
  if (!section) throw new EditConflict('missing-block');
  const target = findChild(section, edit.block);
  if (!target) {
    // An insert next to a block this patch deleted directly goes where that block was.
    if (patch.deletedAfter.has(edit.block) && edit.op !== 'replace' && edit.op !== 'delete') {
      const blocks = parse(ctx, edit.markdown);
      insertWhereDeleted(ctx, patch, section, patch.deletedAfter.get(edit.block)!, blocks);
      return idsOf(blocks);
    }
    // A nested block (a list item, a cell) isn't patchable either; only blocks elsewhere (in document scope: inside a
    // live section) are outside.
    const outside =
      sectionId === null ? inLiveSection(tr.doc, edit.block) : !blockExists(section.node, edit.block) && blockExists(tr.doc, edit.block);
    throw new EditConflict(outside ? 'outside-section' : 'missing-block');
  }
  // A block that another suggestion inserts isn't part of the scope's accepted content.
  const own = blockSuggestion(target.node.attrs);
  if (own?.op === 'insert' && own.id !== ctx.suggestionId) throw new EditConflict('missing-block');
  // In document scope, a live section's node, or an embedded section (C42.1), can have blocks inserted next to it,
  // but is never replaced or deleted: people remove it in the editor.
  if (SECTION_NODES.has(target.node.type.name) && (edit.op === 'replace' || edit.op === 'delete')) throw new EditConflict('section-node');

  if (edit.op === 'replace' || edit.op === 'delete') {
    if (patch.touched.has(edit.block) || !edit.baseHash || edit.baseHash !== blockHash(target.node)) {
      throw new EditConflict('hash-mismatch');
    }
    // Suggestions never overlap: a block that holds another one is resolved first.
    if (suggestionIdsIn(target.node).some((id) => id !== ctx.suggestionId)) throw new EditConflict('pending-suggestion');
  }
  let blocks: string[] = [];
  switch (edit.op) {
    case 'delete':
      deleteBlock(ctx, patch, section, target);
      blocks = [edit.block];
      break;
    case 'insert_before':
    case 'insert_after':
      blocks = insertBlocks(ctx, patch, section, target, parse(ctx, edit.markdown), edit.op === 'insert_before', edit.markdown ?? '');
      break;
    case 'replace':
      blocks = replaceBlock(ctx, patch, target, parse(ctx, edit.markdown));
      break;
  }
  if (edit.op === 'replace' || edit.op === 'delete') patch.touched.add(edit.block);
  return blocks;
}

/** Patch Markdown as blocks; empty or invalid Markdown is a conflict. */
function parse(ctx: Ctx, markdown: string | undefined): PMNode[] {
  let blocks: PMNode[];
  try {
    blocks = markdownToBlocks(markdown ?? '').map((json) => ctx.schema.nodeFromJSON(json));
  } catch {
    throw new EditConflict('invalid-markdown');
  }
  if (!blocks.length) throw new EditConflict('invalid-markdown');
  return blocks;
}

// ---- Finding blocks ---------------------------------------------------------------------------------------

function findSection(doc: PMNode, sectionId: string): Located | null {
  let found: Located | null = null;
  doc.forEach((child, offset) => {
    if (!found && child.type.name === 'liveSection' && child.attrs['sectionId'] === sectionId) found = { node: child, pos: offset };
  });
  return found;
}

function findChild(section: Located, id: string): Located | null {
  let found: Located | null = null;
  section.node.forEach((child, offset) => {
    if (!found && child.attrs['id'] === id) found = { node: child, pos: section.pos + 1 + offset };
  });
  return found;
}

/** Whether a block with this ID is inside a live section (at any depth). */
function inLiveSection(doc: PMNode, id: string): boolean {
  let hit = false;
  doc.forEach((child) => {
    if (!hit && child.type.name === 'liveSection' && blockExists(child, id)) hit = true;
  });
  return hit;
}

function blockExists(doc: PMNode, id: string): boolean {
  let hit = false;
  doc.descendants((n) => {
    if (hasBlockId(n.type.name) && n.attrs['id'] === id) hit = true;
    return !hit;
  });
  return hit;
}

// ---- Block-level ops --------------------------------------------------------------------------------------

const withSuggestion = (node: PMNode, s: { id: string; op: 'insert' | 'delete' }) =>
  node.type.create({ ...node.attrs, suggestion: s }, node.content, node.marks);

const inserted = (ctx: Ctx, blocks: PMNode[]) =>
  ctx.suggest ? blocks.map((b) => withSuggestion(b, { id: ctx.suggestionId, op: 'insert' })) : blocks;

function deleteBlock(ctx: Ctx, patch: PatchState, section: Located, target: Located): void {
  const { tr } = ctx;
  const end = target.pos + target.node.nodeSize;
  if (ctx.suggest) {
    tr.setNodeAttribute(target.pos, 'suggestion', { id: ctx.suggestionId, op: 'delete' });
    return;
  }
  let previous: string | null = null;
  section.node.forEach((child, offset) => {
    if (section.pos + 1 + offset < target.pos) previous = str(child.attrs['id']);
  });
  patch.deletedAfter.set(str(target.node.attrs['id']), previous);
  // A section holds at least one block: an empty paragraph, until something is inserted.
  if (section.node.childCount === 1) {
    patch.filler = newId();
    tr.replaceWith(target.pos, end, ctx.schema.nodes['paragraph']!.create({ id: patch.filler }));
  } else tr.delete(target.pos, end);
}

/**
 * An insert next to a block deleted earlier in this (direct) patch: after the block that preceded it, or in
 * place of the empty paragraph that kept the section non-empty (as accepting the same suggestion would leave it).
 */
function insertWhereDeleted(ctx: Ctx, patch: PatchState, section: Located, before: string | null, blocks: PMNode[]): void {
  const filler = patch.filler ? findChild(section, patch.filler) : null;
  if (filler && section.node.childCount === 1 && filler.node.content.size === 0) {
    ctx.tr.replaceWith(filler.pos, filler.pos + filler.node.nodeSize, inserted(ctx, blocks));
    patch.filler = null;
    return;
  }
  const prev = before ? findChild(section, before) : null;
  ctx.tr.insert(prev ? prev.pos + prev.node.nodeSize : section.pos + 1, inserted(ctx, blocks));
}

/** Inserts next to `target`; returns the new blocks, or the list or table they merged into. */
function insertBlocks(ctx: Ctx, patch: PatchState, section: Located, target: Located, blocks: PMNode[], before: boolean, markdown: string): string[] {
  const id = str(target.node.attrs['id']);
  // After a block this patch replaced, an insert goes after its replacement, as it would in direct mode.
  const last = !before && patch.replacedBy.has(id) ? findChild(section, patch.replacedBy.get(id)!) : null;
  const replaced = patch.replacedBy.has(id);
  if (!replaced && mergeIntoNeighbour(ctx, target, blocks, before, markdown)) return [id];
  const at = before ? target.pos : last ? last.pos + last.node.nodeSize : target.pos + target.node.nodeSize;
  ctx.tr.insert(at, inserted(ctx, blocks));
  return idsOf(blocks);
}

const idsOf = (blocks: PMNode[]): string[] => blocks.map((b) => str(b.attrs['id'])).filter((id) => id.length > 0);

/**
 * New list items inserted next to a list of the same kind join that list, and new table rows next to a table
 * with the same columns join it below its header: that is how Add new items adds entries. Only into a block
 * that holds no pending suggestion of another kind (a block pending deletion would lose them on accept). Returns
 * false when the blocks don't fit the neighbour, so they are inserted as blocks of their own.
 */
function mergeIntoNeighbour(ctx: Ctx, target: Located, blocks: PMNode[], before: boolean, markdown: string): boolean {
  const anchor = target.node;
  if (blockSuggestion(anchor.attrs) || suggestionIdsIn(anchor).some((id) => id !== ctx.suggestionId)) return false;
  const contentStart = target.pos + 1;
  const contentEnd = target.pos + anchor.nodeSize - 1;
  if (LIST_TYPES.has(anchor.type.name)) {
    const [list] = blocks;
    if (blocks.length !== 1 || list!.type !== anchor.type) return false;
    const items = children(list!);
    if (!checkInsertable(ctx, items)) return false;
    insertNested(ctx, before ? contentStart : contentEnd, items);
    return true;
  }
  if (anchor.type.name !== 'table') return false;
  const columns = tableColumns(anchor);
  if (columns === null) return false;
  const anchorRows = children(anchor);
  const headerRow = anchorRows[0] && isHeaderRow(anchorRows[0]) ? anchorRows[0] : null;
  let rows: PMNode[] | null = null;
  const table = blocks.length === 1 && blocks[0]!.type === anchor.type ? blocks[0]! : null;
  if (table) {
    // A whole table joins only when its header is the anchor's.
    const [head, ...body] = children(table);
    if (!headerRow || tableColumns(table) !== columns || rowText(ctx, head!) !== rowText(ctx, headerRow)) return false;
    rows = body;
  } else if (/^\s*\|/.test(markdown)) {
    rows = bareRows(ctx, markdown, columns);
  }
  if (!rows) return false;
  if (!rows.length) throw new EditConflict('invalid-markdown');
  // Rows below a header are body rows.
  rows = rows.map((row) => (headerRow && isHeaderRow(row) ? asBodyRow(ctx, row) : row));
  if (!checkInsertable(ctx, rows)) return false;
  insertNested(ctx, before ? (headerRow ? contentStart + headerRow.nodeSize : contentStart) : contentEnd, rows);
  return true;
}

/** Bare rows ("| Scale | $60 |", not a GFM table on their own), read under a placeholder header; null unless every row has `columns` cells. */
function bareRows(ctx: Ctx, markdown: string, columns: number): PMNode[] | null {
  const lines = markdown.trim().split('\n');
  const cells = (line: string) => line.trim().replace(/^\|/, '').replace(/(?<!\\)\|$/, '').split(/(?<!\\)\|/).length;
  if (!lines.every((line) => /^\s*\|/.test(line) && cells(line) === columns)) return null;
  const header = `|${' x |'.repeat(columns)}\n|${' --- |'.repeat(columns)}\n`;
  try {
    const parsed = markdownToBlocks(header + markdown).map((json) => ctx.schema.nodeFromJSON(json));
    if (parsed.length !== 1 || parsed[0]!.type.name !== 'table') return null;
    return children(parsed[0]!).slice(1);
  } catch {
    return null;
  }
}

/**
 * Whether nested nodes can be inserted as a suggestion: each needs text to carry the marks. An empty item is a
 * conflict (it can't be a suggestion); one that holds code or a picture (which can't carry marks) goes in as a block
 * instead.
 */
function checkInsertable(ctx: Ctx, nodes: PMNode[]): boolean {
  for (const n of nodes) {
    if (!hasInline(n)) throw new EditConflict('invalid-markdown');
    if (ctx.suggest && !markable(n, ctx)) return false;
  }
  return true;
}

const isHeaderRow = (row: PMNode) => row.childCount > 0 && children(row).every((c) => c.type.name === 'tableHeader');
const rowText = (ctx: Ctx, row: PMNode) => normalizeText(blockText(acc(ctx, row)));

function asBodyRow(ctx: Ctx, row: PMNode): PMNode {
  const cell = ctx.schema.nodes['tableCell']!;
  return row.type.create(
    row.attrs,
    children(row).map((c) => (c.type.name === 'tableHeader' ? cell.create(c.attrs, c.content, c.marks) : c)),
  );
}

/** Replaces `target`; returns the blocks holding the change (none when nothing changes). */
function replaceBlock(ctx: Ctx, patch: PatchState, target: Located, blocks: PMNode[]): string[] {
  const [first, ...rest] = blocks as [PMNode, ...PMNode[]];
  const old = acc(ctx, target.node);
  if (!rest.length && first.type === old.type && normalizeText(blockToMarkdown(first)) === normalizeText(blockToMarkdown(old))) {
    return []; // Nothing changes.
  }
  if (!rest.length && canDiff(ctx, old, first)) {
    // In place, word by word; a change the marks can't show falls back to a structural replace.
    const attempt = new Transform(ctx.tr.doc);
    try {
      diffInto({ ...ctx, tr: attempt }, target.node, target.pos, first);
      for (const step of attempt.steps) ctx.tr.step(step);
      return [str(target.node.attrs['id'])];
    } catch (e) {
      if (!(e instanceof NeedsStructural)) throw e;
    }
  }
  return structuralReplace(ctx, patch, target, blocks);
}

/**
 * The old block replaced as a whole: marked deleted with the new blocks inserted after it, or replaced directly.
 * Returns the old block and the new ones.
 */
function structuralReplace(ctx: Ctx, patch: PatchState, target: Located, blocks: PMNode[]): string[] {
  const [first, ...rest] = blocks as [PMNode, ...PMNode[]];
  const id = str(target.node.attrs['id']);
  const end = target.pos + target.node.nodeSize;
  if (ctx.suggest) {
    ctx.tr.insert(end, inserted(ctx, blocks));
    ctx.tr.setNodeAttribute(target.pos, 'suggestion', { id: ctx.suggestionId, op: 'delete' });
    patch.replacedBy.set(id, str(blocks[blocks.length - 1]!.attrs['id']));
    return [id, ...idsOf(blocks)];
  }
  // The first new block takes the old block's ID.
  const kept = first.type.create({ ...first.attrs, id }, first.content, first.marks);
  ctx.tr.replaceWith(target.pos, end, [kept, ...rest]);
  patch.replacedBy.set(id, rest.length ? str(rest[rest.length - 1]!.attrs['id']) : id);
  return [id, ...idsOf(rest)];
}

// ---- Structure ----------------------------------------------------------------------------------------------

const children = (node: PMNode): PMNode[] => {
  const out: PMNode[] = [];
  node.forEach((c) => out.push(c));
  return out;
};

/** The accepted view of one node (its pending insertions dropped). */
function acc(ctx: Ctx, node: PMNode): PMNode {
  return acceptedFragment(Fragment.from(node), ctx.schema).firstChild ?? node;
}

function attrsKey(node: PMNode): string {
  const block = hasBlockId(node.type.name);
  const entries = Object.entries(node.attrs)
    .filter(([k]) => !IGNORED_ATTRS.has(k) && !(k === 'id' && block))
    .sort(([a], [b]) => (a < b ? -1 : 1));
  return JSON.stringify(entries);
}

const markKey = (marks: readonly Mark[]) =>
  marks
    .filter((m) => !IGNORED_MARKS.has(m.type.name))
    .map((m) => `${m.type.name}${JSON.stringify(m.attrs)}`)
    .sort()
    .join('|');

/**
 * What a node says, ignoring IDs, suggestions and what Markdown can't hold: two nodes with the same key read the
 * same. A table cell's paragraphs count as lines, so a cell of two paragraphs equals one paragraph with a line
 * break (which is how its Markdown reads back).
 */
function contentKey(node: PMNode): string {
  if (node.isText) return `t${markKey(node.marks)}:${node.text}`;
  if (node.type.name === 'hardBreak') return '\n';
  if (node.isLeaf) return `a${node.type.name}${attrsKey(node)}${markKey(node.marks)}`;
  if (CELL_TYPES.has(node.type.name)) {
    return `${node.type.name}${attrsKey(node)}[${children(node).map((c) => (c.isTextblock ? inlineKey(c) : contentKey(c))).join('\n')}]`;
  }
  if (node.isTextblock) return `${node.type.name}${attrsKey(node)}[${inlineKey(node)}]`;
  return `${node.type.name}${attrsKey(node)}(${children(node).map(contentKey).join(',')})`;
}

/** A textblock's inline content, with adjacent text of the same marks joined. */
function inlineKey(block: PMNode): string {
  const parts: string[] = [];
  let run = '';
  let runMarks: string | null = null;
  block.forEach((c) => {
    if (c.isText && markKey(c.marks) === runMarks) run += c.text;
    else {
      if (runMarks !== null) parts.push(`t${runMarks}:${run}`);
      if (c.isText) {
        run = c.text ?? '';
        runMarks = markKey(c.marks);
      } else {
        runMarks = null;
        parts.push(contentKey(c));
      }
    }
  });
  if (runMarks !== null) parts.push(`t${runMarks}:${run}`);
  return parts.join('');
}

/** Columns of a table without merged cells whose rows all have the same number of cells, else null. */
function tableColumns(table: PMNode): number | null {
  let columns: number | null = null;
  for (const row of children(table)) {
    if (children(row).some((c) => c.attrs['colspan'] !== 1 || c.attrs['rowspan'] !== 1)) return null;
    if (columns === null) columns = row.childCount;
    else if (columns !== row.childCount) return null;
  }
  return columns;
}

/** A table's column alignments, from its first row. */
const alignment = (table: PMNode) => (table.firstChild ? children(table.firstChild).map((c) => str(c.attrs['align'])).join(',') : '');

/** Whether a node has inline content (text or an atom) to carry suggestion marks. */
function hasInline(node: PMNode): boolean {
  let found = false;
  node.descendants((n) => {
    if (n.isInline) found = true;
    return !found;
  });
  return found;
}

/** Whether all of a node's content can carry suggestion marks (code can't, nor a picture or another block atom). */
function markable(node: PMNode, ctx: Ctx): boolean {
  let ok = true;
  node.descendants((n) => {
    if ((n.isBlock && n.isAtom) || (n.isTextblock && n.content.size && !n.type.allowsMarkType(ctx.ins.type))) ok = false;
    return ok;
  });
  return ok;
}

/**
 * Whether `next` can be shown as changes inside `prev` (its accepted view): content that reads the same, or the
 * same type and attributes with a structure the diff can follow. Lists and tables with the same columns and
 * alignment align their items or rows; other containers need the same children.
 */
function canDiff(ctx: Ctx, prev: PMNode, next: PMNode): boolean {
  if (contentKey(prev) === contentKey(next)) return true;
  if (prev.type !== next.type || attrsKey(prev) !== attrsKey(next)) return false;
  // Suggestion marks need a textblock that allows marks (code blocks don't).
  if (prev.isTextblock) return !ctx.suggest || (prev.type.allowsMarkType(ctx.ins.type) && prev.type.allowsMarkType(ctx.del.type));
  if (prev.isLeaf) return true;
  if (LIST_TYPES.has(prev.type.name)) return true;
  if (prev.type.name === 'table') {
    const columns = tableColumns(prev);
    return columns !== null && columns === tableColumns(next) && alignment(prev) === alignment(next);
  }
  if (prev.childCount !== next.childCount) return false;
  for (let k = 0; k < prev.childCount; k++) if (!canDiff(ctx, prev.child(k), next.child(k))) return false;
  return true;
}

/** Applies `next` as changes inside `prev`, which is at `pos` in the transform's document. */
function diffInto(ctx: Ctx, prev: PMNode, pos: number, next: PMNode): void {
  // A node that reads the same is left alone (a cell of two paragraphs and its one-paragraph Markdown, say).
  if (contentKey(acc(ctx, prev)) === contentKey(next)) return;
  if (prev.isTextblock) return inlineDiff(ctx, prev, pos, next);
  if (prev.isLeaf) return;
  // Lists align their items, tables their rows (cell by cell only when rows pair one to one).
  if (LIST_TYPES.has(prev.type.name) || prev.type.name === 'table') return alignChildren(ctx, prev, pos, next);
  if (prev.childCount !== next.childCount) throw new NeedsStructural();
  const offsets: number[] = [];
  prev.forEach((_c, offset) => offsets.push(offset));
  for (let k = prev.childCount - 1; k >= 0; k--) {
    const child = prev.child(k);
    if (!canDiff(ctx, acc(ctx, child), next.child(k))) throw new NeedsStructural();
    diffInto(ctx, child, pos + 1 + offsets[k]!, next.child(k));
  }
}

/** The children that are part of the accepted content (not items or rows another suggestion inserts). */
function liveChildren(node: PMNode): { node: PMNode; offset: number }[] {
  const out: { node: PMNode; offset: number }[] = [];
  node.forEach((child, offset) => {
    if (!isPendingInsertedItem(child)) out.push({ node: child, offset });
  });
  return out;
}

/** Item text for alignment: the normalized accepted text, with a task item's state. */
function itemKey(ctx: Ctx, node: PMNode): string {
  const text = normalizeText(blockText(acc(ctx, node)));
  return node.type.name === 'taskItem' ? `${node.attrs['checked'] ? '[x]' : '[ ]'} ${text}` : text;
}

/**
 * Aligns the items of a list or the rows of a table (C3: longest common subsequence on item text, then pairing
 * by similarity) and applies the result: paired items are diffed, the rest removed or added. In suggest mode,
 * an item that is or becomes empty, or one with a picture that is added or removed, can't be shown by marks, so the
 * block is replaced as a whole instead.
 */
function alignChildren(ctx: Ctx, prev: PMNode, pos: number, next: PMNode): void {
  const olds = liveChildren(prev);
  const news = children(next);
  const raw = alignItems(
    olds.map((o) => itemKey(ctx, o.node)),
    news.map((n) => itemKey(ctx, n)),
  );
  // A pair the diff can't follow is a removal and an addition.
  const steps: AlignStep[] = raw.flatMap((s) =>
    s.old !== undefined && s.new !== undefined && !canDiff(ctx, acc(ctx, olds[s.old]!.node), news[s.new]!)
      ? [{ old: s.old }, { new: s.new }]
      : [s],
  );
  if (ctx.suggest) {
    for (const s of steps) {
      const old = s.old !== undefined ? acc(ctx, olds[s.old]!.node) : null;
      const neu = s.new !== undefined ? news[s.new]! : null;
      // Filling an empty item, emptying one, or adding or removing one without text (or with code) can't be marked.
      if (old && neu ? hasInline(old) !== hasInline(neu) : !hasInline((old ?? neu)!) || !markable((old ?? neu)!, ctx)) {
        throw new NeedsStructural();
      }
    }
  }
  const contentEnd = pos + prev.nodeSize - 1;
  // An added item goes before the next old item (or at the end).
  const insertAt: number[] = new Array(steps.length);
  let nextOld = contentEnd;
  for (let k = steps.length - 1; k >= 0; k--) {
    const s = steps[k]!;
    insertAt[k] = nextOld;
    if (s.old !== undefined) nextOld = pos + 1 + olds[s.old]!.offset;
  }
  for (let k = steps.length - 1; k >= 0; k--) {
    const s = steps[k]!;
    if (s.old !== undefined) {
      const o = olds[s.old]!;
      const at = pos + 1 + o.offset;
      if (s.new !== undefined) diffInto(ctx, o.node, at, news[s.new]!);
      else removeNested(ctx, o.node, at);
    } else {
      insertNested(ctx, insertAt[k]!, [news[s.new!]!]);
    }
  }
}

/** Marks every inline node of `node` as inserted: text with the mark, atoms with the attribute (C2). */
function markInserted(node: PMNode, ctx: Ctx): PMNode {
  if (node.isText) return node.mark(ctx.ins.addToSet(node.marks));
  if (node.isInline) return node.type.create({ ...node.attrs, suggestion: { id: ctx.suggestionId, op: 'insert' } }, null, node.marks);
  return node.copy(Fragment.from(children(node).map((c) => markInserted(c, ctx))));
}

/** Inserts nested nodes (list items, table rows): marked as inserted when suggesting. */
function insertNested(ctx: Ctx, at: number, nodes: PMNode[]): void {
  ctx.tr.insert(at, ctx.suggest ? nodes.map((n) => markInserted(n, ctx)) : nodes);
}

/** Removes a nested node (a list item, a table row): its text and atoms marked as deleted when suggesting. */
function removeNested(ctx: Ctx, node: PMNode, pos: number): void {
  if (!ctx.suggest) {
    ctx.tr.delete(pos, pos + node.nodeSize);
    return;
  }
  // Text gets the mark; atoms only the attribute (C2: never a suggestion mark on an inline atom).
  node.descendants((n, rel) => {
    const at = pos + 1 + rel;
    if (n.isText) ctx.tr.addMark(at, at + n.nodeSize, ctx.del);
    else if (n.isInline) ctx.tr.setNodeAttribute(at, 'suggestion', { id: ctx.suggestionId, op: 'delete' });
    return true;
  });
}

// ---- Word-level diff inside a textblock ---------------------------------------------------------------------

interface Token {
  key: string;
  /** Absolute positions in the transform's document (relative to the block for new tokens). */
  from: number;
  to: number;
  text: string | null;
  node: PMNode | null;
  marks: readonly Mark[];
  /** Already proposed for deletion by another suggestion. */
  pendingDelete: boolean;
}

/**
 * The tokens of a textblock's accepted content: text and atoms of a pending insertion are left out; those of a
 * pending deletion count, without the mark. Tokens compare text and marks. Adjacent text nodes that differ only in
 * marks that never count (a comment's edge inside a word) are read as one run, so the word stays one token and an
 * edit elsewhere in the block leaves it, and its comment, alone.
 */
function tokensOf(block: PMNode, contentStart: number): Token[] {
  const tokens: Token[] = [];
  let run: { text: string; from: number; marks: readonly Mark[]; key: string; pendingDelete: boolean } | null = null;
  const flush = () => {
    if (!run) return;
    let at = 0;
    for (const word of wordTokens(run.text)) {
      tokens.push({ key: `${word}\u0000${run.key}`, from: run.from + at, to: run.from + at + word.length, text: word, node: null, marks: run.marks, pendingDelete: run.pendingDelete });
      at += word.length;
    }
    run = null;
  };
  block.forEach((child, offset) => {
    const s = blockSuggestion(child.attrs);
    if (child.marks.some((m) => m.type.name === 'suggestionInsert') || s?.op === 'insert') return flush();
    const pendingDelete = child.marks.some((m) => m.type.name === 'suggestionDelete') || s?.op === 'delete';
    const marks = child.marks.filter((m) => !IGNORED_MARKS.has(m.type.name));
    const base = contentStart + offset;
    if (child.isText) {
      const key = markKey(marks);
      if (run && run.key === key && run.pendingDelete === pendingDelete && run.from + run.text.length === base) run.text += child.text ?? '';
      else {
        flush();
        run = { text: child.text ?? '', from: base, marks, key, pendingDelete };
      }
    } else {
      flush();
      tokens.push({
        key: `\u0001${child.type.name}${attrsKey(child)}\u0000${markKey(marks)}`,
        from: base,
        to: base + child.nodeSize,
        text: null,
        node: child,
        marks,
        pendingDelete,
      });
    }
  });
  flush();
  return tokens;
}

type InlineOp =
  | { kind: 'range'; from: number; to: number }
  | { kind: 'atom'; at: number }
  | { kind: 'insert'; at: number; nodes: PMNode[] };

/** Word-level parts; past MAX_EDIT_LENGTH changes (a wholesale rewrite), the whole text is one change. */
function parts(a: Token[], b: Token[]) {
  const keysA = a.map((t) => t.key);
  const keysB = b.map((t) => t.key);
  return (
    diffArrays(keysA, keysB, { maxEditLength: MAX_EDIT_LENGTH }) ?? [
      { value: keysA, count: keysA.length, removed: true, added: false },
      { value: keysB, count: keysB.length, removed: false, added: true },
    ]
  );
}

function inlineDiff(ctx: Ctx, prev: PMNode, pos: number, next: PMNode): void {
  const { tr, schema } = ctx;
  const a = tokensOf(prev, pos + 1);
  const b = tokensOf(next, 0);
  const ops: InlineOp[] = [];
  let i = 0;
  let j = 0;
  for (const part of parts(a, b)) {
    const n = part.count ?? part.value.length;
    if (part.removed) {
      for (const t of a.slice(i, i + n)) {
        if (ctx.suggest && t.pendingDelete) continue;
        // A deleted atom is marked by its attribute (Yjs drops marks on inline elements).
        if (ctx.suggest && t.node) {
          ops.push({ kind: 'atom', at: t.from });
          continue;
        }
        const last = ops[ops.length - 1];
        if (last?.kind === 'range' && last.to === t.from) last.to = t.to;
        else ops.push({ kind: 'range', from: t.from, to: t.to });
      }
      i += n;
    } else if (part.added) {
      const at = i > 0 ? a[i - 1]!.to : (a[0]?.from ?? pos + 1);
      const nodes = b.slice(j, j + n).map((t) => {
        if (t.text !== null) return schema.text(t.text, ctx.suggest ? ctx.ins.addToSet(t.marks) : t.marks);
        const attrs = ctx.suggest ? { ...t.node!.attrs, suggestion: { id: ctx.suggestionId, op: 'insert' } } : t.node!.attrs;
        return t.node!.type.create(attrs, null, t.marks);
      });
      ops.push({ kind: 'insert', at, nodes });
      j += n;
    } else {
      i += n;
      j += n;
    }
  }
  // From the end of the block; at one position, the deletion first (an insertion goes after the text it replaces).
  const key = (op: InlineOp) => (op.kind === 'range' ? op.from : op.at);
  ops.sort((x, y) => key(y) - key(x) || (x.kind === 'insert' ? 1 : 0) - (y.kind === 'insert' ? 1 : 0));
  for (const op of ops) {
    if (op.kind === 'insert') tr.insert(op.at, op.nodes);
    else if (op.kind === 'atom') tr.setNodeAttribute(op.at, 'suggestion', { id: ctx.suggestionId, op: 'delete' });
    else if (ctx.suggest) tr.addMark(op.from, op.to, ctx.del);
    else tr.delete(op.from, op.to);
  }
}
