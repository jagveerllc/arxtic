import { Extension, type Editor } from '@tiptap/core';
import { Plugin, PluginKey, type EditorState } from '@tiptap/pm/state';
import { Decoration, DecorationSet, type EditorView } from '@tiptap/pm/view';

/** The image types the files API accepts (it reads the type from the bytes; SVG is refused). */
export const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/gif', 'image/webp'] as const;

export interface UploadedImage {
  fileId: string;
  alt: string;
}

export interface ImageUploadOptions {
  /** Uploads one image. Rejects when the upload fails (the API's error is shown by the error interceptor). */
  upload: ((file: File) => Promise<UploadedImage>) | null;
}

interface Placeholder {
  id: string;
  name: string;
}

/** Placeholders to take away, and to put (back) at a position. */
interface UploadMeta {
  remove?: string[];
  add?: { pos: number; placeholders: Placeholder[] };
}

export const imageUploadKey = new PluginKey<DecorationSet>('imageUpload');

declare module '@tiptap/core' {
  interface Commands<ReturnType> {
    imageUpload: {
      /** Uploads the images among `files` and inserts them at the selection, in order. */
      uploadImages: (files: File[]) => ReturnType;
    };
  }
}

export function imageFiles(files: FileList | File[] | null | undefined): File[] {
  return Array.from(files ?? []).filter((f) => (IMAGE_TYPES as readonly string[]).includes(f.type));
}

let uploadSeq = 0;

/** Where the placeholder of upload `id` is now (it follows every change, local or remote). */
function placeholderPos(state: EditorState, id: string): number | null {
  const found = imageUploadKey
    .getState(state)
    ?.find(undefined, undefined, (spec) => spec['uploadId'] === id);
  return found?.[0]?.from ?? null;
}

/**
 * Uploads `files` one after another. They get placeholders at `pos` that move with the document while they upload.
 * Each image goes where its placeholder is, and the placeholders still waiting move to just after it, so the images
 * keep the order they were chosen in. A failed upload's placeholder is removed (the error is shown by the
 * interceptor).
 */
export async function uploadImagesAt(
  editor: Editor,
  upload: (file: File) => Promise<UploadedImage>,
  files: File[],
  pos: number
): Promise<void> {
  const placeholders = files.map((file) => ({ id: `upload-${++uploadSeq}`, name: file.name }));
  editor.view.dispatch(
    editor.state.tr.setMeta(imageUploadKey, { add: { pos, placeholders } } satisfies UploadMeta)
  );
  for (const [i, file] of files.entries()) {
    const { id } = placeholders[i]!;
    let image: UploadedImage | null;
    try {
      image = await upload(file);
    } catch {
      image = null;
    }
    if (editor.isDestroyed) return;
    const at = placeholderPos(editor.state, id);
    const waiting = placeholders.slice(i + 1);
    if (!image || at === null || !editor.isEditable) {
      editor.view.dispatch(
        editor.state.tr.setMeta(imageUploadKey, { remove: [id] } satisfies UploadMeta)
      );
      continue;
    }
    const attrs = { fileId: image.fileId, alt: image.alt || null };
    editor
      .chain()
      .insertContentAt(at, { type: 'image', attrs })
      .command(({ tr }) => {
        // Inserting a block can move to the end of the paragraph, or replace the text around `at` (and the
        // placeholders there): put the rest just after what was inserted, in one transaction with it.
        let after = tr.mapping.map(at, 1);
        tr.mapping.maps.forEach((map, step) => {
          map.forEach((_oldStart, _oldEnd, _newStart, newEnd) => {
            after = tr.mapping.slice(step + 1).map(newEnd, 1);
          });
        });
        const meta: UploadMeta = { remove: [id, ...waiting.map((p) => p.id)] };
        if (waiting.length > 0) meta.add = { pos: after, placeholders: waiting };
        tr.setMeta(imageUploadKey, meta);
        return true;
      })
      .run();
  }
}

/**
 * Images pasted or dropped into the document go through the files API and come back as `image` nodes. A moved
 * selection (a drag inside the document) is left to ProseMirror.
 */
export const ImageUpload = Extension.create<ImageUploadOptions>({
  name: 'imageUpload',

  addOptions() {
    return { upload: null };
  },

  addCommands() {
    return {
      uploadImages:
        (files) =>
        ({ editor }) => {
          const upload = this.options.upload;
          const images = imageFiles(files);
          if (!upload || images.length === 0 || !editor.isEditable) return false;
          void uploadImagesAt(editor, upload, images, editor.state.selection.from);
          return true;
        },
    };
  },

  addProseMirrorPlugins() {
    const editor = this.editor;
    const upload = this.options.upload;
    const start = (view: EditorView, files: File[], pos: number) => {
      if (!upload || !editor.isEditable) return false;
      void uploadImagesAt(editor, upload, files, Math.min(pos, view.state.doc.content.size));
      return true;
    };

    return [
      new Plugin<DecorationSet>({
        key: imageUploadKey,
        state: {
          init: () => DecorationSet.empty,
          apply(tr, set) {
            let next = set.map(tr.mapping, tr.doc);
            const meta = tr.getMeta(imageUploadKey) as UploadMeta | undefined;
            if (meta?.remove?.length) {
              const ids = new Set(meta.remove);
              next = next.remove(
                next.find(undefined, undefined, (spec) => ids.has(spec['uploadId'] as string))
              );
            }
            if (meta?.add) {
              const { pos, placeholders } = meta.add;
              next = next.add(
                tr.doc,
                placeholders.map((placeholder, i) => {
                  const widget = document.createElement('span');
                  widget.className = 'image-upload-placeholder';
                  widget.setAttribute('role', 'status');
                  widget.textContent = $localize`Uploading ${placeholder.name}:name:…`;
                  // In the order chosen, and on the right side of the spot: the image just inserted before them gets its
                  // block ID in a follow-up change that replaces the node, which would take a left-side widget with it.
                  return Decoration.widget(pos, widget, { uploadId: placeholder.id, side: i + 1 });
                })
              );
            }
            return next;
          },
        },
        props: {
          decorations: (state) => imageUploadKey.getState(state),
          handlePaste: (view, event) => {
            const files = imageFiles(event.clipboardData?.files);
            if (files.length === 0) return false;
            event.preventDefault();
            return start(view, files, view.state.selection.from);
          },
          handleDrop: (view, event, _slice, moved) => {
            const files = imageFiles(event.dataTransfer?.files);
            if (moved || files.length === 0) return false;
            event.preventDefault();
            const pos =
              view.posAtCoords({ left: event.clientX, top: event.clientY })?.pos ??
              view.state.selection.from;
            return start(view, files, pos);
          },
        },
      }),
    ];
  },
});
