import { testEditor } from '../testing';
import { BLOCK, SECTION, SUGGESTION, doc, liveSection, paragraph } from '../live-sections/testing';
import { findPatchableBlock, suggestionIn } from './suggestion-blocks';

const INSERTED = 'c3c3c3c3-0000-4000-8000-000000000003';

describe('the blocks of a document', () => {
  it('finds a block in a live section, and the suggestion it is part of', () => {
    const inserted = {
      type: 'paragraph',
      attrs: { id: INSERTED, suggestion: { id: SUGGESTION, op: 'insert' } },
      content: [{ type: 'text', text: 'New entry' }],
    };
    const content = doc(liveSection(SECTION, paragraph(BLOCK, 'Anchor'), inserted));
    const editor = testEditor(content, { extensions: [] });
    const block = (id: string) => findPatchableBlock(editor.state.doc, id)!.node;
    expect(block(INSERTED).textContent).toBe('New entry');
    expect(suggestionIn(block(INSERTED))).toBe(SUGGESTION);
    expect(suggestionIn(block(BLOCK))).toBeNull();
    editor.destroy();
  });
});
