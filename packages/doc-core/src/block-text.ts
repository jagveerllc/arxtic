import type { Node as PMNode } from '@tiptap/pm/model';
import { normalizeText, str } from './text.js';
import { mentionText } from './values.js';
import { parseWhiteboard, whiteboardText } from './whiteboard.js';

/** Text of a block for search and the AI: textblocks joined by spaces, atoms by what they show. */
export function blockText(block: PMNode): string {
  const leaf = (n: PMNode): string => {
    switch (n.type.name) {
      case 'mention':
        return mentionText(n.attrs);
      case 'hardBreak':
        return ' ';
      case 'image':
        return str(n.attrs['alt']);
      case 'mermaid':
        return str(n.attrs['source']);
      case 'whiteboard':
        return whiteboardText(parseWhiteboard(n.attrs['scene']));
      default:
        return '';
    }
  };
  if (block.isLeaf) return normalizeText(leaf(block));
  return normalizeText(block.textBetween(0, block.content.size, ' ', leaf));
}
