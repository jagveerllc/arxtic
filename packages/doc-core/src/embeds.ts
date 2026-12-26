// Embedded sections in exports (C42.3). A document's `sectionEmbed` nodes hold only a reference; an export replaces
// each with the content the API resolved for the exporting caller (the other document's section render, C42.2), or
// with a placeholder. The given content is checked strictly and reduced to its reader view again, so an export holds
// no pending suggestion, comment or their IDs even if a caller passed more than the reader view.
import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { readerView } from './reader.js';
import { isUuid } from './types.js';
import { valuesAsText } from './values.js';

/** The paragraph an export shows for an embed whose content it wasn't given (C42.3). */
export const EMBED_UNAVAILABLE_TEXT = 'Embedded section not available.';

/** What an export is given for one embedded section, by section ID (C42.3). */
export type EmbedContent = { content: JSONContent[] } | { unavailable: true };

/** Embedded content that isn't a list of blocks a live section can hold. */
export class InvalidEmbedError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'InvalidEmbedError';
  }
}

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);

/**
 * An embedded section's content as nodes: each entry must be a block that fits the schema and could be a live
 * section's child (the `block` group). A live section, an embed or a document among them is refused, so substituted
 * content never holds another embed: embeds can't chain, and a cycle can't form. Throws InvalidEmbedError.
 */
function embeddedBlocks(sectionId: string, content: unknown, doc: PMNode): PMNode[] {
  if (!Array.isArray(content)) throw new InvalidEmbedError(`The content of embed ${sectionId} must be an array of blocks.`);
  const { schema } = doc.type;
  return content.map((json, i) => {
    const type = isObject(json) && typeof json['type'] === 'string' && Object.prototype.hasOwnProperty.call(schema.nodes, json['type']) ? schema.nodes[json['type']] : undefined;
    if (!type?.isInGroup('block')) throw new InvalidEmbedError(`Block ${i} of embed ${sectionId} isn't a block a live section can hold.`);
    try {
      const node = schema.nodeFromJSON(json);
      node.check();
      return node;
    } catch (e) {
      throw new InvalidEmbedError(`Block ${i} of embed ${sectionId} doesn't fit the schema: ${(e as Error).message}`.slice(0, 300));
    }
  });
}

/**
 * What an export writes (C42.3): `doc`'s reader view (the accepted view without comments), with live values as text and each `sectionEmbed`
 * replaced by the blocks `embeds` gives for its section, without a live-section wrapper, or by one paragraph, "Embedded
 * section not available.", when the entry says unavailable, is missing, or names one of `doc`'s own sections (a
 * document never embeds itself). The given blocks go through readerView too. The result holds no `sectionEmbed`.
 * Throws InvalidEmbedError for content that isn't a list of blocks a live section can hold.
 */
export function substituteEmbeds(doc: PMNode, embeds: Readonly<Record<string, EmbedContent | undefined>> = {}): PMNode {
  const view = valuesAsText(readerView(doc));
  let any = false;
  const own = new Set<unknown>();
  view.forEach((child) => {
    if (child.type.name === 'sectionEmbed') any = true;
    if (child.type.name === 'liveSection') own.add(child.attrs['sectionId']);
  });
  if (!any) return view;
  const { schema } = doc.type;
  const placeholder = () => schema.nodes['paragraph']!.create(null, schema.text(EMBED_UNAVAILABLE_TEXT));
  const out: PMNode[] = [];
  view.forEach((child) => {
    if (child.type.name !== 'sectionEmbed') {
      out.push(child);
      return;
    }
    const sectionId = child.attrs['sectionId'];
    const entry = isUuid(sectionId) && !own.has(sectionId) && Object.prototype.hasOwnProperty.call(embeds, sectionId) ? embeds[sectionId] : undefined;
    if (!isObject(entry) || !('content' in entry)) {
      out.push(placeholder());
      return;
    }
    const blocks = embeddedBlocks(sectionId as string, entry.content, doc);
    if (blocks.length) valuesAsText(readerView(schema.topNodeType.create(null, blocks))).forEach((b) => out.push(b));
  });
  return out.length ? schema.topNodeType.create(view.attrs, out) : schema.topNodeType.createAndFill()!;
}
