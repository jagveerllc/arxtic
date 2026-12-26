// Node type names of the C2 schema, and which of them carry which document-level attributes.

/** Every block node type. Each carries an `id` attribute (C2). */
export const BLOCK_ID_TYPES = [
  'paragraph',
  'heading',
  'blockquote',
  'codeBlock',
  'horizontalRule',
  'bulletList',
  'orderedList',
  'listItem',
  'taskList',
  'taskItem',
  'table',
  'tableRow',
  'tableHeader',
  'tableCell',
  'image',
  'mermaid',
  'whiteboard',
  'callout',
  'details',
  'detailsSummary',
  'detailsContent',
  'liveSection',
  'sectionEmbed',
] as const;

/**
 * Types that can be a direct child of `doc` or of a `liveSection` (the `block` group), plus `liveSection` and
 * `sectionEmbed`, which only `doc` holds. They carry the block-level `suggestion` attribute.
 */
export const TOP_LEVEL_TYPES = [
  'paragraph',
  'heading',
  'blockquote',
  'codeBlock',
  'horizontalRule',
  'bulletList',
  'orderedList',
  'taskList',
  'table',
  'image',
  'mermaid',
  'whiteboard',
  'callout',
  'details',
  'liveSection',
  'sectionEmbed',
] as const;

/**
 * Inline atoms that carry the `suggestion` attribute too: Yjs drops marks on inline elements, so a suggested
 * mention or line break is marked by attribute (C2).
 */
export const INLINE_SUGGESTION_TYPES = ['mention', 'hardBreak'] as const;

/** A whole block inserted or deleted by a suggestion (the `suggestion` attribute, C2). */
export interface BlockSuggestion {
  id: string;
  op: 'insert' | 'delete';
}

export type CalloutTone = 'info' | 'warning' | 'success' | 'danger';
export const CALLOUT_TONES: readonly CalloutTone[] = ['info', 'warning', 'success', 'danger'];

/** Who or what a mention names. A `value` is a live value (C42.8): `id` is the live section that keeps it, `label` what it says. */
export type MentionKind = 'user' | 'document' | 'value';
export const MENTION_KINDS: readonly MentionKind[] = ['user', 'document', 'value'];

/** A lower-case UUID (any version). */
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

/**
 * Whether a section, suggestion or comment-thread ID is valid: a lower-case UUID (C2, "IDs must be UUIDs"). The
 * API parses these as Guids, so one bad ID would break every read of the document.
 */
export function isUuid(value: unknown): value is string {
  return typeof value === 'string' && UUID.test(value);
}

/**
 * Reads a node's `suggestion` attribute (a block or an inline atom), ignoring malformed values, including an ID
 * that isn't a lower-case UUID.
 */
export function blockSuggestion(attrs: Record<string, unknown>): BlockSuggestion | null {
  const s = attrs['suggestion'] as Partial<BlockSuggestion> | null | undefined;
  if (!s || typeof s !== 'object' || !isUuid(s.id) || (s.op !== 'insert' && s.op !== 'delete')) return null;
  return { id: s.id, op: s.op };
}
