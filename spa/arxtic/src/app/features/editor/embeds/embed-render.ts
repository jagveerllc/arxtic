import { DOMSerializer, Node as PMNode, type Schema } from '@tiptap/pm/model';
import type { JSONContent } from '@tiptap/core';
import { getArxticSchema, isPublicHref } from '@arxtic/doc-core';
import { lockTaskBoxes } from '@/features/public/public-render';

/** `rel` on every link an embedded section shows: it opens elsewhere, with no window access and no referrer. */
export const EMBED_LINK_REL = 'noopener noreferrer';

const FILE_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The blocks rendered, and the image file IDs they show (each `<img data-embed-file-id>`), for signing. */
export interface RenderedEmbed {
  elements: HTMLElement[];
  fileIds: string[];
}

/**
 * Renders an embedded section's content (CONTRACTS C42.7) with doc-core's schema through ProseMirror's `DOMSerializer`,
 * as the public page does: no editor, no Yjs, no collab connection, never markup parsed from a string. The content is
 * already the other document's reader view; on top of that:
 *
 * - a block the schema refuses, and anything but a block a live section can hold, is left out;
 * - links are checked again (`isPublicHref`; others become their text) and open in a new tab;
 * - an image keeps only its file ID (`data-embed-file-id`) until the caller gives it a signed URL;
 * - task boxes can't be ticked, tables scroll sideways, a Mermaid block becomes a figure for `renderDiagrams`.
 */
export class EmbedRenderer {
  private readonly schema: Schema = getArxticSchema();
  private readonly serializer = DOMSerializer.fromSchema(this.schema);

  constructor(private readonly document: Document) {}

  render(content: readonly JSONContent[] | null | undefined): RenderedEmbed {
    const elements: HTMLElement[] = [];
    const fileIds = new Set<string>();
    for (const json of Array.isArray(content) ? content : []) {
      const element = this.block(json);
      if (!element) continue;
      // An image block is the element itself.
      const images = element.matches('img[data-embed-file-id]')
        ? [element]
        : Array.from(element.querySelectorAll<HTMLElement>('img[data-embed-file-id]'));
      for (const image of images) fileIds.add(image.dataset['embedFileId']!);
      elements.push(element);
    }
    return { elements, fileIds: [...fileIds] };
  }

  private block(json: JSONContent): HTMLElement | null {
    const type = typeof json?.type === 'string' ? this.schema.nodes[json.type] : undefined;
    if (!type?.isInGroup('block')) return null;
    let node: PMNode;
    try {
      node = PMNode.fromJSON(this.schema, json);
      node.check();
    } catch {
      return null;
    }
    const rendered = this.serializer.serializeNode(node, { document: this.document });
    if (!(rendered instanceof HTMLElement)) return null;
    const wrapper = this.document.createElement('div');
    wrapper.append(rendered);
    this.clean(wrapper);
    return wrapper.firstElementChild as HTMLElement | null;
  }

  private clean(root: HTMLElement): void {
    // No IDs from the other document reach this page's DOM (anchors, `#fragment` targets).
    for (const element of Array.from(root.querySelectorAll<HTMLElement>('[id], [data-id]'))) {
      element.removeAttribute('id');
      element.removeAttribute('data-id');
    }
    for (const link of Array.from(root.querySelectorAll('a'))) {
      const href = link.getAttribute('href');
      if (!isPublicHref(href) || href.startsWith('#')) {
        link.replaceWith(...Array.from(link.childNodes));
        continue;
      }
      link.setAttribute('target', '_blank');
      link.setAttribute('rel', EMBED_LINK_REL);
      link.setAttribute('referrerpolicy', 'no-referrer');
    }
    for (const image of Array.from(root.querySelectorAll('img'))) {
      const fileId = image.getAttribute('data-file-id') ?? '';
      image.removeAttribute('data-file-id');
      image.removeAttribute('src');
      if (!FILE_ID.test(fileId)) {
        image.remove();
        continue;
      }
      image.dataset['embedFileId'] = fileId.toLowerCase();
      image.setAttribute('loading', 'lazy');
      image.setAttribute('decoding', 'async');
      if (!image.getAttribute('alt')) image.setAttribute('alt', '');
    }
    lockTaskBoxes(root);
    for (const table of Array.from(root.querySelectorAll('table'))) {
      const scroller = this.document.createElement('div');
      scroller.className = 'tableWrapper';
      table.replaceWith(scroller);
      scroller.append(table);
    }
    // A whiteboard is drawn already (doc-core's SVG, built as nodes); its scene JSON isn't needed here.
    for (const board of Array.from(root.querySelectorAll<HTMLElement>('figure[data-whiteboard]'))) {
      board.removeAttribute('data-whiteboard');
      board.setAttribute('data-testid', 'embed-whiteboard');
    }
    for (const diagram of Array.from(root.querySelectorAll<HTMLElement>('pre[data-mermaid]'))) {
      const figure = this.document.createElement('figure');
      figure.className = 'public-mermaid';
      figure.setAttribute('role', 'img');
      figure.setAttribute('aria-label', $localize`Diagram`);
      figure.dataset['source'] = diagram.textContent ?? '';
      figure.dataset['rendered'] = 'pending';
      diagram.replaceWith(figure);
    }
  }
}

/**
 * The content as ordinary blocks for "Copy here" (C42.7): the blocks a live section can hold, with their `id`s left
 * out, so this document's editor gives them its own.
 */
export function copiedBlocks(content: readonly JSONContent[] | null | undefined): JSONContent[] {
  const schema = getArxticSchema();
  const strip = (json: JSONContent): JSONContent => {
    const attrs = json.attrs
      ? Object.fromEntries(Object.entries(json.attrs).filter(([key]) => key !== 'id'))
      : undefined;
    return {
      ...json,
      ...(attrs ? { attrs } : {}),
      ...(Array.isArray(json.content) ? { content: json.content.map(strip) } : {}),
    };
  };
  return (Array.isArray(content) ? content : [])
    .filter(
      (json) => typeof json?.type === 'string' && !!schema.nodes[json.type]?.isInGroup('block')
    )
    .map(strip)
    .filter((json) => {
      try {
        PMNode.fromJSON(schema, json).check();
        return true;
      } catch {
        return false;
      }
    });
}
