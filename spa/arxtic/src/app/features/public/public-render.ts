import { DOMSerializer, Node as PMNode, type Schema } from '@tiptap/pm/model';
import { getArxticSchema, isPublicHref } from '@arxtic/doc-core';
import type { PublicEmbed, PublicNodeJson, PublicSection } from '@/api/sharing';

/** `rel` on every link a public page shows: no ranking credit, no window access, no referrer. */
export const PUBLIC_LINK_REL = 'nofollow ugc noopener noreferrer';

/** A top-level block as rendered: its identity, its content (to tell whether it changed) and its element. */
export interface RenderedBlock {
  key: string;
  json: string;
  element: HTMLElement;
}

/** What the renderer needs to know about the page: its token (for image URLs) and its live sections. */
export interface RenderContext {
  token: string;
  /** A live section's title, last check and last change, by section ID. */
  section: (sectionId: string) => PublicSection | undefined;
  /** When the reader last had the page open. A section that changed since says so. */
  lastVisit?: number | null;
  /** An embedded section's title and content, by section ID (C42.5); none is "not public". */
  embed?: (sectionId: string) => PublicEmbed | undefined;
}

/** What a public page shows for an embedded section its document doesn't publish (C42.7). */
export const EMBED_NOT_PUBLIC_TEXT = $localize`This section isn't public.`;

/** Each top-level block's key: its block ID (a section's ID), else its place among the blocks without one. */
export function blockKeys(blocks: readonly PublicNodeJson[]): string[] {
  const seen = new Map<string, number>();
  return blocks.map((block, index) => {
    const id = block.attrs?.['id'] ?? block.attrs?.['sectionId'];
    const base = typeof id === 'string' && id ? `id:${id}` : `at:${index}`;
    const n = seen.get(base) ?? 0;
    seen.set(base, n + 1);
    return n === 0 ? base : `${base}#${n}`;
  });
}

/** A heading's anchor for `#fragment` links: its text, lower case, words joined by `-` (as GitHub does). */
export function headingSlug(text: string): string {
  return text
    .trim()
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\s_-]/gu, '')
    .replace(/\s+/g, '-');
}

/** Task boxes in content that is only read: they can't be ticked, and each is named by its item's text. */
export function lockTaskBoxes(root: HTMLElement): void {
  for (const box of Array.from(root.querySelectorAll<HTMLInputElement>('input'))) {
    box.disabled = true;
    box.tabIndex = -1;
    const text = box.closest('li')?.querySelector('p')?.textContent?.trim();
    if (text) box.setAttribute('aria-label', text);
  }
}

/**
 * Renders a public page's content (CONTRACTS C21) with doc-core's schema through ProseMirror's `DOMSerializer`: no
 * editor, no Yjs, no collab, and never markup parsed from a string. The content is already `publicView` (no pending
 * suggestions, comments, mention IDs or `arxtic-*` links); on top of that:
 *
 * - every link is checked again with `isPublicHref` (others become their text); web links open in a new tab with
 *   `rel="nofollow ugc noopener noreferrer"`, `#fragment` links stay on the page;
 * - an image loads only from its URL on this page's token (`/api/public/<token>/files/<uuid>`), else it's dropped;
 * - task boxes can't be ticked; tables scroll sideways on a phone;
 * - a Mermaid block becomes an empty figure for {@link renderDiagrams}, its source kept as text;
 * - a live section gets a small "Live" marker: when it was checked and changed, and its title unless its first heading
 *   is that already;
 * - an embedded section (C42.5) shows its blocks under a "Live" marker with its title, or "This section isn't public."
 */
export class PublicRenderer {
  private readonly schema: Schema = getArxticSchema();
  private readonly serializer = DOMSerializer.fromSchema(this.schema);

  constructor(
    private readonly document: Document,
    private readonly context: RenderContext
  ) {}

  /** The blocks of `content` (a `doc`), keyed. A block the schema refuses is left out. */
  blocks(content: PublicNodeJson): { key: string; json: string; block: PublicNodeJson }[] {
    const blocks = Array.isArray(content?.content) ? content.content : [];
    const keys = blockKeys(blocks);
    return blocks.map((block, i) => ({ key: keys[i]!, json: JSON.stringify(block), block }));
  }

  /** One top-level block as an element; null when it isn't valid in the schema. */
  render(block: PublicNodeJson): HTMLElement | null {
    let node: PMNode;
    try {
      node = PMNode.fromJSON(this.schema, block);
      node.check();
    } catch {
      return null;
    }
    const rendered = this.serializer.serializeNode(node, { document: this.document });
    const element = rendered instanceof HTMLElement ? rendered : null;
    if (!element) return null;
    const wrapper = this.document.createElement('div');
    wrapper.append(element);
    this.clean(wrapper);
    const out = wrapper.firstElementChild as HTMLElement | null;
    if (out?.matches('section[data-live-section]')) this.markLive(out);
    if (out?.matches('div[data-section-embed]')) this.fillEmbed(out);
    return out;
  }

  /**
   * An embed's node holds only its section's ID: its blocks come from the page's `embeds`, each a block a live section
   * can hold (never a section or another embed), rendered and cleaned like the page's own.
   */
  private fillEmbed(element: HTMLElement): void {
    element.classList.add('public-embed');
    element.setAttribute('data-testid', 'public-embed');
    const embed = this.context.embed?.(element.getAttribute('data-section-id') ?? '');
    const blocks =
      embed && !embed.unavailable && Array.isArray(embed.content) ? embed.content : null;
    if (!blocks) {
      const missing = this.document.createElement('p');
      missing.className = 'public-embed-missing';
      missing.setAttribute('data-testid', 'public-embed-missing');
      missing.textContent = EMBED_NOT_PUBLIC_TEXT;
      element.replaceChildren(missing);
      return;
    }
    const marker = this.document.createElement('p');
    marker.className = 'public-live';
    marker.setAttribute('data-testid', 'public-live');
    const badge = this.document.createElement('span');
    badge.className = 'public-live-badge';
    badge.textContent = $localize`Live`;
    marker.append(badge);
    if (embed?.title) marker.append(this.document.createTextNode(embed.title));
    const children: HTMLElement[] = [marker];
    for (const block of blocks) {
      if (block?.type === 'liveSection' || block?.type === 'sectionEmbed') continue;
      const rendered = this.render(block);
      if (rendered) children.push(rendered);
    }
    element.replaceChildren(...children);
  }

  private clean(root: HTMLElement): void {
    for (const link of Array.from(root.querySelectorAll('a'))) this.cleanLink(link);
    for (const image of Array.from(root.querySelectorAll('img'))) this.cleanImage(image);
    lockTaskBoxes(root);
    for (const heading of Array.from(
      root.querySelectorAll<HTMLElement>('h1, h2, h3, h4, h5, h6')
    )) {
      heading.dataset['anchor'] = headingSlug(heading.textContent ?? '');
    }
    for (const table of Array.from(root.querySelectorAll('table'))) {
      const scroller = this.document.createElement('div');
      scroller.className = 'tableWrapper';
      table.replaceWith(scroller);
      scroller.append(table);
    }
    // A whiteboard is drawn already (doc-core's SVG, built as nodes); its scene JSON isn't needed here.
    for (const board of Array.from(root.querySelectorAll<HTMLElement>('figure[data-whiteboard]'))) {
      board.removeAttribute('data-whiteboard');
      board.setAttribute('data-testid', 'public-whiteboard');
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

  private cleanLink(link: HTMLAnchorElement): void {
    const href = link.getAttribute('href');
    if (!isPublicHref(href)) {
      link.replaceWith(...Array.from(link.childNodes));
      return;
    }
    if (href.startsWith('#')) {
      link.removeAttribute('target');
      link.removeAttribute('rel');
      return;
    }
    link.setAttribute('target', '_blank');
    link.setAttribute('rel', PUBLIC_LINK_REL);
    link.setAttribute('referrerpolicy', 'no-referrer');
  }

  private cleanImage(image: HTMLImageElement): void {
    const url = image.getAttribute('data-file-id');
    image.removeAttribute('data-file-id');
    if (!url || !this.isOwnImage(url)) {
      image.remove();
      return;
    }
    image.setAttribute('src', url);
    image.setAttribute('loading', 'lazy');
    image.setAttribute('decoding', 'async');
    image.setAttribute('referrerpolicy', 'no-referrer');
    if (!image.getAttribute('alt')) image.setAttribute('alt', '');
    // Such as when the workspace has reached its plan's downloads.
    image.addEventListener('error', () => {
      const missing = this.document.createElement('div');
      missing.className = 'editor-image-missing';
      missing.setAttribute('data-testid', 'public-image-missing');
      const text = $localize`This image can't be shown right now.`;
      missing.textContent = image.alt ? `${image.alt}: ${text}` : text;
      image.replaceWith(missing);
    });
  }

  /** This page's image route, exactly: same site, its own token, a file UUID. */
  private isOwnImage(url: string): boolean {
    const prefix = `/api/public/${encodeURIComponent(this.context.token)}/files/`;
    return (
      url.startsWith(prefix) &&
      /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(
        url.slice(prefix.length)
      )
    );
  }

  private markLive(section: HTMLElement): void {
    const info = this.context.section(section.getAttribute('data-section-id') ?? '');
    const marker = this.document.createElement('p');
    marker.className = 'public-live';
    marker.setAttribute('data-testid', 'public-live');
    const badge = this.document.createElement('span');
    badge.className = 'public-live-badge';
    badge.textContent = $localize`Live`;
    marker.append(badge);
    const heading = section.querySelector(':scope > :is(h1, h2, h3, h4, h5, h6):first-child');
    if (info?.title && heading?.textContent?.trim() !== info.title.trim())
      marker.append(this.document.createTextNode(info.title));
    this.addTime(marker, 'checked', info?.checkedAt);
    this.addTime(marker, 'updated', info?.lastChangedAt);
    if (info?.underReview) this.addNote(marker, $localize`Under review`, 'public-under-review');
    const { lastVisit } = this.context;
    if (lastVisit && info?.lastChangedAt && Date.parse(info.lastChangedAt) > lastVisit)
      this.addNote(marker, $localize`Changed since your last visit`, 'public-changed');
    section.prepend(marker);
  }

  /** The page writes what it says ("checked 2 hours ago"), again as time passes. */
  private addTime(marker: HTMLElement, what: 'checked' | 'updated', at?: string | null): void {
    if (!at) return;
    const time = this.document.createElement('time');
    time.dateTime = at;
    time.className = 'public-live-time';
    time.dataset['what'] = what;
    marker.append(time);
  }

  private addNote(marker: HTMLElement, text: string, testId: string): void {
    const note = this.document.createElement('span');
    note.className = 'public-live-note';
    note.setAttribute('data-testid', testId);
    note.textContent = text;
    marker.append(note);
  }
}
