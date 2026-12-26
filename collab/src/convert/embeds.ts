// Embedded sections in exports (C42.3), in a conversion worker: every export (md, html, docx; GET or POST) writes the
// document's reader view with each `sectionEmbed` replaced by the content the API resolved for the exporting caller,
// or by doc-core's placeholder paragraph. A missing entry counts as unavailable, so an export never writes the raw
// reference, and a GET (which gives none) shows the placeholder for every embed.
import type { Node as PMNode } from '@tiptap/pm/model';
import { substituteEmbeds, type EmbedContent } from '@arxtic/doc-core';
import { countDocument } from '../content.js';
import { MAX_BLOCKS, TooLargeToConvertError } from './limits.js';

/** What an export is given for its embeds, by section ID. */
export type ExportEmbeds = Readonly<Record<string, EmbedContent>>;

/**
 * The document an export writes: doc-core's substituteEmbeds (the reader view, embeds replaced; content that isn't a
 * list of blocks a live section can hold throws InvalidEmbedError). With embedded content, the result is held to the
 * structural cap (MAX_BLOCKS), as an import is: a section embedded many times counts each time.
 */
export function withEmbeds(doc: PMNode, embeds: ExportEmbeds | undefined): PMNode {
  const out = substituteEmbeds(doc, embeds ?? {});
  if (embeds && Object.keys(embeds).length) {
    const { blocks } = countDocument(out);
    if (blocks > MAX_BLOCKS) throw new TooLargeToConvertError(blocks, `The export, with its embedded sections, has more than ${MAX_BLOCKS} blocks: ${blocks}.`);
  }
  return out;
}
