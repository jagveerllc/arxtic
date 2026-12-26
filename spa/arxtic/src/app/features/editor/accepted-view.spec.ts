import { TextSelection } from '@tiptap/pm/state';
import { testEditor } from './testing';
import { AcceptedCopy } from './accepted-view';

const SUGGESTION = '11111111-2222-4333-8444-555555555555';
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;

/** A document with a pending insertion in a paragraph, a pending inserted block and a pending deletion. */
const content = {
  type: 'doc',
  content: [
    {
      type: 'paragraph',
      attrs: { id: id(1) },
      content: [
        { type: 'text', text: 'Price: ' },
        {
          type: 'text',
          text: '$12',
          marks: [{ type: 'suggestionDelete', attrs: { suggestionId: SUGGESTION } }],
        },
        {
          type: 'text',
          text: 'PENDING-$15',
          marks: [{ type: 'suggestionInsert', attrs: { suggestionId: SUGGESTION } }],
        },
      ],
    },
    {
      type: 'heading',
      attrs: { id: id(2), level: 2, suggestion: { id: SUGGESTION, op: 'insert' } },
      content: [{ type: 'text', text: 'PENDING heading' }],
    },
    { type: 'paragraph', attrs: { id: id(3) }, content: [{ type: 'text', text: 'The end.' }] },
  ],
};

function copied(accepted: boolean, select?: (size: number) => [number, number]) {
  const editor = testEditor(content, {
    extensions: [AcceptedCopy.configure({ acceptedView: () => accepted })],
    editable: false,
  });
  const { doc } = editor.state;
  const [from, to] = select ? select(doc.content.size) : [0, doc.content.size];
  editor.view.dispatch(
    editor.state.tr.setSelection(TextSelection.between(doc.resolve(from), doc.resolve(to)))
  );
  const result = editor.view.serializeForClipboard(editor.state.selection.content());
  editor.destroy();
  return { text: result.text, html: result.dom.innerHTML };
}

describe('AcceptedCopy', () => {
  it('copies the accepted view for a reader who sees it: no pending insertion, the pending deletion kept', () => {
    const { text, html } = copied(true);
    expect(text).not.toContain('PENDING');
    expect(html).not.toContain('PENDING');
    expect(text).toContain('Price: $12');
    expect(text).toContain('The end.');
  });

  it('copies a part of the document the same way', () => {
    const { text } = copied(true, () => [3, 20]);
    expect(text).not.toContain('PENDING');
    expect(text).toContain('ice: $12');
  });

  it('copies everything for people who see the suggestions', () => {
    const { text } = copied(false);
    expect(text).toContain('PENDING-$15');
    expect(text).toContain('PENDING heading');
  });
});
