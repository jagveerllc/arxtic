// The C5 projection: what the API, the worker, search and the AI read instead of the Yjs state.
import type { Node as PMNode } from '@tiptap/pm/model';
import { acceptedView } from './accepted.js';
import { blockText } from './block-text.js';
import { isPlaceholderBlock } from './deletion.js';
import { hasBlockId } from './ids.js';
import { blockToMarkdown } from './markdown.js';
import { listCommentThreads, type CommentThreadListing } from './comments.js';
import { suggestionChanges, type SuggestionChange } from './changes.js';
import { listSuggestions, suggestionIdsIn, type SuggestionListing } from './suggestions.js';
import { canonicalJson, dropEnd, normalizeText, sha256Hex, str } from './text.js';
import { isUuid } from './types.js';
import { isValue, mentionText } from './values.js';

export interface ProjectionBlock {
  id: string;
  type: string;
  /** The live section the block belongs to, or null outside sections. */
  sectionId: string | null;
  /** Normalized accepted text. */
  text: string;
  /** Accepted Markdown. */
  markdown: string;
  /** blockHash of the block. */
  hash: string;
  /** Pending suggestions inside the block (its own block suggestion and its marks). */
  pendingSuggestionIds: string[];
  /** On a `sectionEmbed` block only: the section it shows (C42.1). Its `text` is empty and its `sectionId` null. */
  embedSectionId?: string;
}

/** A `sectionEmbed` of the accepted view (C42.1): its block ID and the section it shows. */
export interface ProjectionEmbed {
  block: string;
  sectionId: string;
}

/** A live value outside live sections, as the accepted view shows it (C42.8): its block, its section and what it says. */
export interface ProjectionValue {
  block: string;
  sectionId: string;
  text: string;
}

export interface ProjectionSection {
  sectionId: string;
  /** The liveSection node's own ID. */
  block: string;
  /** Its patchable blocks, in order. */
  blocks: string[];
  /** What it says when that is one short text, which other documents can then show as a live value (C42.8). */
  value?: string;
}

/** A user mention in the accepted view (C19.6): who, and the patchable block it is in. */
export interface ProjectionMention {
  id: string;
  block: string;
}

export interface Projection {
  v: 1;
  /** Hex sha256 of the canonical JSON of the full document (suggestions included). */
  stateHash: string;
  outline: { block: string; level: number; text: string }[];
  sections: ProjectionSection[];
  blocks: ProjectionBlock[];
  suggestions: SuggestionListing[];
  /** What the pending suggestions change, as people read it, in document order. */
  changes: SuggestionChange[];
  duplicateSectionIds: string[];
  /** Block IDs used more than once (clients can duplicate them); the server repairs them with assignBlockIds. */
  duplicateBlockIds: string[];
  wordCount: number;
  /** Comment threads with marks in the full document (C19.2): the API tells Anchored threads from Detached ones by it. */
  threads: CommentThreadListing[];
  /** User mentions in the accepted view, once per user and block (C19.6, for the mention sweep). */
  mentions: ProjectionMention[];
  /** File IDs of the accepted view's images, lower-case, once each, in document order (C22, C24). */
  files: string[];
  /** The accepted view's embedded sections, in document order (C42.1). The same section may be embedded twice. */
  embeds: ProjectionEmbed[];
  /** The live values the API keeps current (C42.8), in document order. */
  values: ProjectionValue[];
}

/** The longest text a live value may have. */
export const MAX_VALUE_LENGTH = 100;

/** A section's value: the text of its only paragraph, headings aside, when it is filled in and short. */
function sectionValue(section: PMNode): string | undefined {
  const blocks: PMNode[] = [];
  section.forEach((b) => (b.type.name === 'heading' ? undefined : blocks.push(b)));
  const [only] = blocks;
  if (blocks.length !== 1 || only?.type.name !== 'paragraph' || isPlaceholderBlock(only)) return undefined;
  const text = only.textBetween(0, only.content.size, ' ', (n) => (n.type.name === 'mention' ? mentionText(n.attrs) : ' '));
  const value = text.replace(/\s+/g, ' ').trim();
  return value && value.length <= MAX_VALUE_LENGTH ? value : undefined;
}

/** Blocks' Markdown by node: nodes are immutable, and unchanged blocks keep their identity across transactions. */
const markdownCache = new WeakMap<PMNode, string>();

function acceptedMarkdown(block: PMNode): string {
  let markdown = markdownCache.get(block);
  if (markdown === undefined) {
    markdown = blockToMarkdown(block);
    markdownCache.set(block, markdown);
  }
  return markdown;
}

/** Blocks whose whitespace is content: their hash keeps it. */
const CODE_TYPES = new Set(['codeBlock', 'mermaid', 'whiteboard']);

const hashOf = (type: string, markdown: string) =>
  sha256Hex(
    `${type}\n${CODE_TYPES.has(type) ? dropEnd(markdown.replace(/\r\n?/g, '\n'), '\n') : normalizeText(markdown)}`,
  );

/**
 * Lowercase hex sha256 of `${type}\n${normalizeText(accepted Markdown)}` (C3). Pending suggestions don't change
 * it, and neither does whitespace (so table padding doesn't), except in code blocks and diagrams, where only
 * line endings and trailing newlines are normalized.
 */
export function blockHash(block: PMNode): string {
  return hashOf(block.type.name, acceptedMarkdown(block));
}

/** The hash of the full document (suggestions included): `stateHash` of the projection. */
export function docHash(doc: PMNode): string {
  return sha256Hex(canonicalJson(doc.toJSON()));
}

/**
 * Builds the C5 projection. Everything but `stateHash`, `suggestions`, `changes`, `pendingSuggestionIds` and `threads` describes
 * the accepted view: blocks with a pending `op = insert` suggestion (an embed included) are left out of `blocks` and
 * `embeds`, and appear only in `suggestions[].blocks`.
 */
export function buildProjection(doc: PMNode): Projection {
  const pending = new Map<string, string[]>();
  const collect = (b: PMNode) => {
    const id = b.attrs['id'];
    if (typeof id === 'string') pending.set(id, suggestionIdsIn(b));
  };
  doc.forEach((c) => (c.type.name === 'liveSection' ? c.forEach(collect) : collect(c)));

  const blocks: ProjectionBlock[] = [];
  const sections: ProjectionSection[] = [];
  const outline: Projection['outline'] = [];
  const seenSections = new Set<string>();
  const duplicates = new Set<string>();
  const mentions: ProjectionMention[] = [];
  const mentioned = new Set<string>();
  const files = new Set<string>();
  const embeds: ProjectionEmbed[] = [];
  const values: ProjectionValue[] = [];
  let wordCount = 0;

  /** The user mentions, live values and image files of an accepted block. */
  const collectRefs = (b: PMNode, id: string, sectionId: string | null) => {
    const visit = (n: PMNode) => {
      if (n.type.name === 'mention') {
        const user = n.attrs['id'];
        if (n.attrs['kind'] === 'user' && isUuid(user) && !mentioned.has(`${user}\n${id}`)) {
          mentioned.add(`${user}\n${id}`);
          mentions.push({ id: user, block: id });
        }
        if (!sectionId && isValue(n)) values.push({ block: id, sectionId: str(user), text: str(n.attrs['label']) });
      } else if (n.type.name === 'image') {
        const file = str(n.attrs['fileId']).toLowerCase();
        if (isUuid(file)) files.add(file);
      }
    };
    visit(b);
    b.descendants((n) => {
      visit(n);
      return true;
    });
  };

  const addBlock = (b: PMNode, sectionId: string | null): string | null => {
    // A block without an ID (the filler paragraph of an all-pending section) can't be addressed: left out.
    const id = str(b.attrs['id']);
    if (!id) return null;
    const text = blockText(b);
    const markdown = acceptedMarkdown(b);
    const block: ProjectionBlock = {
      id,
      type: b.type.name,
      sectionId,
      text,
      markdown,
      hash: hashOf(b.type.name, markdown),
      pendingSuggestionIds: pending.get(id) ?? [],
    };
    // acceptedView leaves only embeds whose section ID is a UUID.
    if (b.type.name === 'sectionEmbed') {
      block.embedSectionId = str(b.attrs['sectionId']);
      embeds.push({ block: id, sectionId: block.embedSectionId });
    }
    blocks.push(block);
    if (b.type.name === 'heading') outline.push({ block: id, level: Number(b.attrs['level']) || 1, text });
    collectRefs(b, id, sectionId);
    if (text) wordCount += text.split(' ').length;
    return id;
  };

  acceptedView(doc).forEach((child) => {
    if (child.type.name !== 'liveSection') {
      addBlock(child, null);
      return;
    }
    const sectionId = str(child.attrs['sectionId']);
    if (seenSections.has(sectionId)) duplicates.add(sectionId);
    seenSections.add(sectionId);
    const ids: string[] = [];
    child.forEach((c) => {
      const id = addBlock(c, sectionId);
      if (id) ids.push(id);
    });
    const value = sectionValue(child);
    sections.push({ sectionId, block: str(child.attrs['id']), blocks: ids, ...(value ? { value } : {}) });
  });

  const seenIds = new Set<string>();
  const duplicateIds = new Set<string>();
  doc.descendants((n) => {
    const id = n.attrs['id'];
    if (hasBlockId(n.type.name) && typeof id === 'string' && id) {
      if (seenIds.has(id)) duplicateIds.add(id);
      seenIds.add(id);
    }
    return true;
  });

  return {
    v: 1,
    stateHash: docHash(doc),
    outline,
    sections,
    blocks,
    suggestions: listSuggestions(doc),
    changes: suggestionChanges(doc),
    duplicateSectionIds: [...duplicates],
    duplicateBlockIds: [...duplicateIds],
    wordCount,
    threads: listCommentThreads(doc),
    mentions,
    files: [...files],
    embeds,
    values,
  };
}
