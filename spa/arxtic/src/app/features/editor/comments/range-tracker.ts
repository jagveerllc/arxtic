import type { Editor } from '@tiptap/core';
import {
  absolutePositionToRelativePosition,
  relativePositionToAbsolutePosition,
  ySyncPluginKey,
} from '@tiptap/y-tiptap';
import type { RelativePosition } from 'yjs';

/** A range of the document followed through every change until it's resolved again. */
export interface TrackedRange {
  /** Where the range is now; null when its text is gone. */
  current(): { from: number; to: number } | null;
  stop(): void;
}

/**
 * Follows the text a comment is being written on while the person types it: others may edit the document meanwhile,
 * and remote changes replace the ProseMirror document rather than map positions through it. With Yjs the range is
 * kept as relative positions, which stay on their characters; without (tests), positions are mapped through each
 * transaction.
 */
export function trackRange(editor: Editor, from: number, to: number): TrackedRange {
  const binding = ySyncPluginKey.getState(editor.state)?.binding as
    | {
        type: Parameters<typeof absolutePositionToRelativePosition>[1];
        doc: Parameters<typeof relativePositionToAbsolutePosition>[0];
        mapping: Parameters<typeof absolutePositionToRelativePosition>[2];
      }
    | undefined;
  if (binding) {
    const start: RelativePosition = absolutePositionToRelativePosition(
      from,
      binding.type,
      binding.mapping
    );
    const end: RelativePosition = absolutePositionToRelativePosition(
      to,
      binding.type,
      binding.mapping
    );
    return {
      current: () => {
        if (editor.isDestroyed) return null;
        const now = ySyncPluginKey.getState(editor.state)?.binding as typeof binding | undefined;
        if (!now) return null;
        const a = relativePositionToAbsolutePosition(now.doc, now.type, start, now.mapping);
        const b = relativePositionToAbsolutePosition(now.doc, now.type, end, now.mapping);
        const size = editor.state.doc.content.size;
        return a !== null && b !== null && a < b && b <= size ? { from: a, to: b } : null;
      },
      stop: () => undefined,
    };
  }
  let range: { from: number; to: number } | null = { from, to };
  const follow = ({
    transaction,
  }: {
    transaction: { mapping: { map(pos: number, assoc?: number): number } };
  }) => {
    if (!range) return;
    const a = transaction.mapping.map(range.from, 1);
    const b = transaction.mapping.map(range.to, -1);
    range = a < b ? { from: a, to: b } : null;
  };
  editor.on('transaction', follow);
  return {
    current: () => range,
    stop: () => editor.off('transaction', follow),
  };
}
