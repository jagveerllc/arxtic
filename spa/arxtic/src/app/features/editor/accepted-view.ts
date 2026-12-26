import { Extension, getTextBetween, getTextSerializersFromSchema } from '@tiptap/core';
import { Slice, type Node as PMNode, type Schema } from '@tiptap/pm/model';
import { Plugin, PluginKey } from '@tiptap/pm/state';
import { acceptedFragment, blockSuggestion } from '@arxtic/doc-core';

// What a reader of the accepted view (a Viewer) sees: pending suggestions' insertions are hidden (C3). The editor
// still holds them, so everything that shows or hands out the document's text for that reader skips them too.

/** A block or inline atom a pending suggestion inserts: hidden, with all it holds, in the accepted view. */
export function insertedNode(node: PMNode): boolean {
  return blockSuggestion(node.attrs)?.op === 'insert';
}

/** Inline content a pending suggestion inserts: text with a `suggestionInsert` mark, or an atom it inserts. */
export function insertedInline(node: PMNode): boolean {
  return node.isText
    ? node.marks.some((m) => m.type.name === 'suggestionInsert')
    : insertedNode(node);
}

/** A copied slice as the accepted view has it: what pending suggestions insert is left out. */
export function acceptedSlice(slice: Slice, schema: Schema): Slice {
  const content = acceptedFragment(slice.content, schema);
  if (content === slice.content) return slice;
  const open = Slice.maxOpen(content);
  return new Slice(
    content,
    Math.min(slice.openStart, open.openStart),
    Math.min(slice.openEnd, open.openEnd)
  );
}

export interface AcceptedCopyOptions {
  /** The reader sees the accepted view (Viewers). */
  acceptedView: () => boolean;
}

/**
 * Copying (and dragging) in the accepted view hands out the accepted text, never a pending insertion: the copied
 * slice is the accepted view's (HTML), and so is its plain text. Tiptap's own text serializer reads the selection
 * from the editor's document, pending text included, so this plugin answers first for that reader.
 */
export const AcceptedCopy = Extension.create<AcceptedCopyOptions>({
  name: 'acceptedCopy',

  addOptions() {
    return { acceptedView: () => false };
  },

  addProseMirrorPlugins() {
    const acceptedView = () => this.options.acceptedView();
    return [
      new Plugin({
        key: new PluginKey('acceptedCopy'),
        props: {
          transformCopied: (slice, view) =>
            acceptedView() ? acceptedSlice(slice, view.state.schema) : slice,
          // A falsy answer passes to the next serializer: an empty copy is a space, never Tiptap's full text.
          clipboardTextSerializer: (slice, view) => {
            if (!acceptedView()) return '';
            const { schema } = view.state;
            const content = acceptedSlice(slice, schema).content;
            const doc = schema.topNodeType.create(null, content);
            const text = getTextBetween(
              doc,
              { from: 0, to: doc.content.size },
              { textSerializers: getTextSerializersFromSchema(schema) }
            );
            return text || ' ';
          },
        },
      }),
    ];
  },
});
