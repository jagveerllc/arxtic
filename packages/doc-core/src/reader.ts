// What View access and public pages receive (C18, C21): the accepted view without comments, and for public pages
// without anything that points into the workspace. The collab service writes `readerView` into the `view:<id>`
// reader document; the public render is `publicView`, and its ETag is `renderHash`. A section's render (C42.2) is the
// same view cut down to one live section's blocks: what another document shows when it embeds that section.
import type { JSONContent } from '@tiptap/core';
import { Fragment, type Mark, type Node as PMNode } from '@tiptap/pm/model';
import { COMMENT_MARKS, SUGGESTION_MARK_TYPES, acceptedView } from './accepted.js';
import { canonicalJson, isAllowedHref, sha256Hex } from './text.js';
import { mentionAsText } from './values.js';

/** Marks a reader never receives: comment anchors, and suggestion marks (acceptedView already resolves them all). */
const READER_DROPPED: ReadonlySet<string> = new Set([...COMMENT_MARKS, ...SUGGESTION_MARK_TYPES]);

/** A link a public page may keep: C2's `http:`, `https:` and `mailto:` schemes and `#fragment` links, not `arxtic-*:`. */
export function isPublicHref(href: unknown): href is string {
  return isAllowedHref(href) && !/^arxtic-/i.test(href);
}

/** The marks a node keeps: none of the reader's dropped ones, and on a public page only public links. */
function keptMarks(marks: readonly Mark[], pub: boolean): readonly Mark[] {
  const drop = (m: Mark) => READER_DROPPED.has(m.type.name) || (pub && m.type.name === 'link' && !isPublicHref(m.attrs['href']));
  return marks.some(drop) ? marks.filter((m) => !drop(m)) : marks;
}

/**
 * The reader's copy of a node, sharing every subtree that needs no change. Also clears a `suggestion` attribute
 * that acceptedView left because it isn't a valid suggestion (an ID that isn't a UUID, from content that skipped
 * repairDoc): a reader's document never carries one.
 */
function readerNode(n: PMNode, pub: boolean): PMNode {
  const marks = keptMarks(n.marks, pub);
  if (n.isText) return marks === n.marks ? n : n.mark(marks);
  // A mention on a public page is the text it shows: no user, document or section ID.
  if (pub && n.type.name === 'mention') return mentionAsText(n, marks);
  const attrs = n.attrs['suggestion'] != null ? { ...n.attrs, suggestion: null } : n.attrs;
  if (n.isLeaf) return marks === n.marks && attrs === n.attrs ? n : n.type.create(attrs, null, marks);
  const content = readerFragment(n.content, pub);
  if (content === n.content && marks === n.marks && attrs === n.attrs) return n;
  return n.type.create(attrs, content, marks);
}

function readerFragment(fragment: Fragment, pub: boolean): Fragment {
  let changed = false;
  const out: PMNode[] = [];
  fragment.forEach((child) => {
    const next = readerNode(child, pub);
    if (next !== child) changed = true;
    out.push(next);
  });
  // Fragment.from joins text left with the same marks as its neighbour, so the result has one text node per run.
  return changed ? Fragment.from(out) : fragment;
}

function view(doc: PMNode, pub: boolean): PMNode {
  const accepted = acceptedView(doc);
  const content = readerFragment(accepted.content, pub);
  return content === accepted.content ? accepted : accepted.copy(content);
}

/**
 * What View access shows (C18): acceptedView(doc), then every `comment` mark removed. Block IDs, live sections and
 * mentions are kept. It holds no suggestion mark, no `suggestion` attribute and no comment mark; it is idempotent,
 * and its projection's blocks are the accepted projection's. Returns `doc` itself when there is nothing to remove.
 */
export function readerView(doc: PMNode): PMNode {
  return view(doc, false);
}

/**
 * What a public page shows (C21): readerView, plus mentions become the text they show (no ID), `arxtic-*` links
 * become their text, and no link but C2's `http:`, `https:` and `mailto:` and same-document `#fragment` links
 * survives. Image `fileId`s are kept, for the API to map to the page's own file route.
 */
export function publicView(doc: PMNode): PMNode {
  return view(doc, true);
}

/**
 * The public render's hash (C21's ETag): lowercase hex sha256 of publicView's canonical JSON (sorted keys). Pending
 * suggestions and comments don't change it; any change a reader could see does.
 */
export function renderHash(doc: PMNode): string {
  return sha256Hex(canonicalJson(publicView(doc).toJSON()));
}

/** The two renders collab serves (C42.2): what View access sees, and what a public page sees. */
export type RenderView = 'reader' | 'public';

const viewOf = (doc: PMNode, view: RenderView): PMNode => (view === 'public' ? publicView(doc) : readerView(doc));

/**
 * The whole document's render (C21, C42.2): readerView or publicView as JSON, and `renderHash`, the lowercase hex
 * sha256 of that JSON's canonical form. For `public` the hash is renderHash(doc).
 */
export function documentRender(doc: PMNode, view: RenderView): { content: JSONContent; renderHash: string } {
  const content = viewOf(doc, view).toJSON() as JSONContent;
  return { content, renderHash: sha256Hex(canonicalJson(content)) };
}

/**
 * One live section's render (C42.2), what an embed of it shows: the children of its liveSection node in readerView or
 * publicView, as JSON, and `renderHash`, the lowercase hex sha256 of their canonical JSON (so a change elsewhere in the
 * document, or a pending suggestion or comment anywhere, leaves it as it is). No suggestion, comment or their IDs;
 * never an embed or a section, which a section can't hold. Null when the view has no attached node for the section:
 * an unknown or detached section, or one whose node is itself a pending insertion. With the ID twice (clients can
 * duplicate it), the first in the view.
 */
export function sectionRender(doc: PMNode, sectionId: string, view: RenderView): { content: JSONContent[]; renderHash: string } | null {
  let found: PMNode | null = null;
  doc.forEach((child) => {
    if (found || child.type.name !== 'liveSection' || child.attrs['sectionId'] !== sectionId) return;
    // The view of a document of just this section: each top-level node's view depends on that node alone.
    const cut = viewOf(doc.type.create(null, child), view).firstChild;
    if (cut?.type.name === 'liveSection') found = cut;
  });
  if (!found) return null;
  const content = ((found as PMNode).content.toJSON() ?? []) as JSONContent[];
  return { content, renderHash: sha256Hex(canonicalJson(content)) };
}
