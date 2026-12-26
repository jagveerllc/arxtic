import { Injectable, inject, signal } from '@angular/core';
import type { Editor } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { isUuid } from '@arxtic/doc-core';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import { EmbedsApi, type PickKind } from './embeds-api';

/**
 * Where a new embed goes: after a top-level block (or in place of it, an empty paragraph), found by its ID, or after a
 * live section, found by its section ID (a section's node has no block ID); at the end without one.
 */
export interface EmbedTarget {
  anchorId: string | null;
  replace: boolean;
  anchorSectionId?: string | null;
}

/** A live section to show in another document ("Show in another document" on its header). */
export interface EmbedSource {
  sectionId: string;
  title: string;
  documentId: string;
}

/**
 * Embeds on the editor page (CONTRACTS C42.7): which document the page shows (the host, whose embed routes the node
 * views poll), the picker ("Embed a live section" in the slash menu), and the document picker of "Show in another
 * document". Provided by the editor page.
 */
@Injectable()
export class EmbedsStore {
  private readonly documentApi = inject(EDITOR_DOCUMENT_API);
  private readonly api = inject(EmbedsApi);

  /** The page's document: the host of the embeds it shows. */
  readonly documentId = signal<string | null>(null);
  /** The section picker, open for this editor and place. */
  readonly picker = signal<{ kind: PickKind; editor: Editor; target: EmbedTarget } | null>(null);
  /** Making a new live value (values/live-values.ts). */
  readonly newValue = signal(false);
  /** "Show in another document": the section to show, choosing where. */
  readonly showElsewhere = signal<EmbedSource | null>(null);

  /** Members' routes (the picker lists the workspace's sections); guests never insert embeds. */
  readonly scope = this.documentApi.scope;

  attach(documentId: string): void {
    this.documentId.set(documentId);
    this.picker.set(null);
    this.newValue.set(false);
    this.showElsewhere.set(null);
  }

  /** The host's routes: `/api/workspaces/{slug}` for members, `/api/shared` for guests. */
  routesBase(): string {
    return this.documentApi.routesBase();
  }

  /** Opens the picker for a new embed or live value at the caret. False when this editor can't take one. */
  pick(editor: Editor, kind: PickKind): boolean {
    if (this.scope !== 'workspace' || !editor.isEditable) return false;
    this.picker.set({ kind, editor, target: caretTarget(editor) });
    return true;
  }

  /** Keeps values current in this document; one from elsewhere, or that this document can't show, stays as text. */
  keepValues(sectionIds: string[]): void {
    const documentId = this.documentId();
    if (!documentId) return;
    for (const id of sectionIds)
      this.api
        .keepValue(this.routesBase(), documentId, id, { quiet: true })
        .subscribe({ error: () => undefined });
  }
}

type OpenPicker = (editor: Editor, kind: PickKind) => boolean;

const pickers = new WeakMap<Editor, OpenPicker>();

/** The page registers its store here, so the slash menu reaches it through the editor. */
export function registerEmbedPicker(editor: Editor, open: OpenPicker): () => void {
  pickers.set(editor, open);
  return () => {
    if (pickers.get(editor) === open) pickers.delete(editor);
  };
}

/** `/embed` and `/value`: opens the picker. False when the editor has no page to pick from. */
export function pickEmbed(editor: Editor, kind: PickKind): boolean {
  return pickers.get(editor)?.(editor, kind) ?? false;
}

/**
 * Where an embed picked at the caret goes (C42.7): after the caret's top-level block, or in its place when it's an
 * empty paragraph; inside a live section, after the section (an embed is never inside one).
 */
export function caretTarget(editor: Editor): EmbedTarget {
  const { $from } = editor.state.selection;
  const top = $from.depth >= 1 ? $from.node(1) : null;
  if (top?.type.name === 'liveSection') {
    const sectionId = top.attrs['sectionId'];
    return {
      anchorId: null,
      replace: false,
      anchorSectionId: isUuid(sectionId) ? sectionId : null,
    };
  }
  const id = top?.attrs['id'];
  return {
    anchorId: typeof id === 'string' && id ? id : null,
    replace: !!top && top.type.name === 'paragraph' && top.content.size === 0,
  };
}

/**
 * Puts a `sectionEmbed {sectionId}` node in the document at `target`, found again by the block's ID (someone may have
 * typed meanwhile); at the end when the block is gone. Returns false for a section ID that isn't a UUID.
 */
export function insertEmbed(editor: Editor, sectionId: string, target: EmbedTarget): boolean {
  if (!isUuid(sectionId) || editor.isDestroyed) return false;
  const { doc } = editor.state;
  let found: { node: PMNode; pos: number } | null = null;
  if (target.anchorId || target.anchorSectionId) {
    doc.forEach((node, pos) => {
      if (found) return;
      if (target.anchorId && node.attrs['id'] === target.anchorId) found = { node, pos };
      else if (
        target.anchorSectionId &&
        node.type.name === 'liveSection' &&
        node.attrs['sectionId'] === target.anchorSectionId
      )
        found = { node, pos };
    });
  }
  const node = { type: 'sectionEmbed', attrs: { sectionId } };
  const at = found as { node: PMNode; pos: number } | null;
  if (at && target.replace && at.node.type.name === 'paragraph' && at.node.content.size === 0) {
    return editor
      .chain()
      .insertContentAt({ from: at.pos, to: at.pos + at.node.nodeSize }, node)
      .run();
  }
  const pos = at ? at.pos + at.node.nodeSize : doc.content.size;
  return editor.chain().insertContentAt(pos, node).run();
}

/** The position of the first embed of `sectionId` in the document, or null. */
export function embedPosition(doc: PMNode, sectionId: string): number | null {
  let found: number | null = null;
  doc.forEach((node, pos) => {
    if (
      found === null &&
      node.type.name === 'sectionEmbed' &&
      node.attrs['sectionId'] === sectionId
    )
      found = pos;
  });
  return found;
}
