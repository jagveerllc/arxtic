// How much of a live section's text a change removes, as a reader sees it (C7 `large-deletion`, C8 LargeDeletion).
import { Fragment, type Node as PMNode } from '@tiptap/pm/model';
import { acceptedFragment } from './accepted.js';
import { blockToMarkdown } from './markdown.js';
import { normalizeText } from './text.js';
import { mentionText } from './values.js';

/** The Markdown a new section holds until its first fill (either emphasis), as the API's `SectionLayout` reads it. */
export const PLACEHOLDER_MARKDOWN: ReadonlySet<string> = new Set(['_Arxtic fills this in._', '*Arxtic fills this in.*']);

/** A word: a run of letters, digits and combining marks (so Devanagari or Thai words aren't split at their marks). */
const WORD = /[\p{L}\p{N}\p{M}]+/gu;

/**
 * The words of `text` as the deletion checks count them: C2-normalized, lowercased with final sigma folded (so a
 * word's case never makes it another word), split into runs of letters, digits and marks. The API's `SectionWords`
 * splits the same way; `test/fixtures/words.json` holds the cases both check.
 */
export function textWords(text: string): string[] {
  return normalizeText(text).toLowerCase().replace(/\u03C2/g, '\u03C3').match(WORD) ?? [];
}

/** A paragraph that is empty or exactly the placeholder: it holds nothing anyone wrote. */
export function isPlaceholderBlock(block: PMNode): boolean {
  if (block.type.name !== 'paragraph') return false;
  const markdown = blockToMarkdown(block).trim();
  return markdown === '' || PLACEHOLDER_MARKDOWN.has(markdown);
}

/**
 * The words a reader sees in a block: its text, mentions' labels, line breaks as spaces. Link destinations and
 * titles, image alt text, diagram sources and anything else held in attributes aren't text, so they don't count, and
 * neither does struck-through text (it reads as removed, as the API's validator counts it).
 * Split into words as {@link textWords} does (as the API's validator splits them).
 */
export function visibleWords(block: PMNode): string[] {
  const parts: string[] = [];
  const visit = (node: PMNode): void => {
    if (node.isInline && node.marks.some((m) => m.type.name === 'strike')) parts.push(' ');
    else if (node.isText) parts.push(node.text ?? '');
    else if (node.type.name === 'mention') parts.push(` ${mentionText(node.attrs)} `);
    else if (node.type.name === 'hardBreak') parts.push(' ');
    else if (node.isLeaf) parts.push(' ');
    else {
      parts.push(' ');
      node.forEach(visit);
      parts.push(' ');
    }
  };
  visit(block);
  return textWords(parts.join(''));
}

/**
 * The scope's words in the accepted view, placeholder paragraphs left out: a section's (none when it isn't in the
 * document), or with `null` the document's outside live sections.
 */
function sectionWords(doc: PMNode, sectionId: string | null): string[] {
  let content: Fragment | null = null;
  const outside: PMNode[] = [];
  for (let k = 0; k < doc.childCount && !content; k++) {
    const child = doc.child(k);
    const section = child.type.name === 'liveSection';
    if (sectionId === null && !section) outside.push(child);
    else if (sectionId !== null && section && child.attrs['sectionId'] === sectionId) content = child.content;
  }
  if (sectionId === null) content = Fragment.from(outside);
  if (!content) return [];
  const words: string[] = [];
  acceptedFragment(content, doc.type.schema).forEach((block) => {
    if (!isPlaceholderBlock(block)) for (const w of visibleWords(block)) words.push(w);
  });
  return words;
}

/**
 * What a change removes from a live section (C8 LargeDeletion, enforced by the collab service for direct patches,
 * C7): `total` is the number of words the section showed before (`visibleWords` of its accepted view, placeholder
 * paragraphs left out), `removed` how many of them it no longer shows. Words are counted as a multiset over the whole
 * section, so moving a word or rewording around it keeps it, while a word moved somewhere a reader doesn't see (a
 * link title, a reference definition, a table cell past the header's columns, a diagram source, struck-through
 * text) is removed. With `sectionId: null` (document scope, C3) it measures the top-level blocks outside live
 * sections instead, as a document-scope patch from the assistant or an agent changes them.
 */
export function sectionDeletion(before: PMNode, after: PMNode, sectionId: string | null): { removed: number; total: number } {
  const old = sectionWords(before, sectionId);
  const kept = new Map<string, number>();
  for (const w of sectionWords(after, sectionId)) kept.set(w, (kept.get(w) ?? 0) + 1);
  let removed = 0;
  for (const w of old) {
    const n = kept.get(w) ?? 0;
    if (n > 0) kept.set(w, n - 1);
    else removed++;
  }
  return { removed, total: old.length };
}
