import { Editor } from '@tiptap/core';
import { arxticExtensions } from '@arxtic/doc-core';
import { blocksInRange } from './selection-blocks';

const SECTION = '99999999-9999-4999-8999-999999999999';

function editor(): Editor {
  return new Editor({
    extensions: arxticExtensions({ collaboration: false }),
    content: {
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          attrs: { id: 'a0000000-0000-4000-8000-000000000001' },
          content: [{ type: 'text', text: 'One' }],
        },
        {
          type: 'liveSection',
          attrs: { sectionId: SECTION },
          content: [
            {
              type: 'paragraph',
              attrs: { id: 'a0000000-0000-4000-8000-000000000002' },
              content: [{ type: 'text', text: 'Two' }],
            },
            {
              type: 'paragraph',
              attrs: { id: 'a0000000-0000-4000-8000-000000000003' },
              content: [{ type: 'text', text: 'Three' }],
            },
          ],
        },
        {
          type: 'paragraph',
          attrs: { id: 'a0000000-0000-4000-8000-000000000004' },
          content: [{ type: 'text', text: 'Four' }],
        },
      ],
    },
  });
}

describe('blocksInRange', () => {
  it('takes the blocks a range touches, the blocks of a live section rather than the section', () => {
    const e = editor();
    const ids = (from: number, to: number) =>
      blocksInRange(e.state.doc, from, to).map((id) => id.slice(-1));
    expect(ids(1, 1)).toEqual(['1']);
    expect(ids(2, 9)).toEqual(['1', '2']);
    expect(ids(1, e.state.doc.content.size)).toEqual(['1', '2', '3', '4']);
    const four = e.state.doc.content.size - 3;
    expect(ids(four, four)).toEqual(['4']);
    e.destroy();
  });
});
