import type { JSONContent } from '@tiptap/core';
import { positionOf, testEditor } from '../testing';
import { PlainTyping } from './guards';
import { SUGGESTED_META, SuggestingMode, moveSuggestion } from './suggesting-mode';

const MINE = '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f';
const OTHER = '1c6c1e7f-2a4d-4b9f-8e7b-3b2d4a5f6e70';
const BLOCK = '00000000-0000-4000-8000-000000000001';

const paragraph = (...content: JSONContent[]): JSONContent => ({
  type: 'doc',
  content: [{ type: 'paragraph', attrs: { id: BLOCK }, content }],
});

function setup(content: JSONContent, suggesting = true) {
  let id: string | null = suggesting ? MINE : null;
  const refused = vi.fn();
  const editor = testEditor(content, {
    extensions: [SuggestingMode.configure({ suggestionId: () => id, refused }), PlainTyping],
  });
  const marksOf = (text: string) => {
    const pos = positionOf(editor, text);
    return editor.state.doc
      .nodeAt(pos)!
      .marks.map((m) => `${m.type.name}:${m.attrs['suggestionId'] as string}`);
  };
  return { editor, refused, marksOf, setId: (next: string | null) => (id = next) };
}

describe('SuggestingMode (C20)', () => {
  it("turns typing into the person's suggestion, and keeps it so (PlainTyping leaves it alone)", () => {
    const { editor, marksOf } = setup(paragraph({ type: 'text', text: 'Starter costs $12.' }));
    const seen: unknown[] = [];
    editor.on('transaction', ({ transaction }) => seen.push(transaction.getMeta(SUGGESTED_META)));
    editor.commands.insertContentAt(positionOf(editor, '.'), ' a month');
    expect(editor.state.doc.textContent).toBe('Starter costs $12 a month.');
    expect(marksOf(' a month')).toEqual([`suggestionInsert:${MINE}`]);
    expect(seen).toContain(MINE);
    editor.destroy();
  });

  it('keeps deleted accepted text, marked as deleted', () => {
    const { editor, marksOf } = setup(paragraph({ type: 'text', text: 'Starter costs $12.' }));
    const from = positionOf(editor, '$12');
    editor.commands.deleteRange({ from, to: from + 3 });
    expect(editor.state.doc.textContent).toBe('Starter costs $12.');
    expect(marksOf('$12')).toEqual([`suggestionDelete:${MINE}`]);
    editor.destroy();
  });

  it("refuses a change inside someone else's pending text, says why, and changes nothing", () => {
    const { editor, refused } = setup(
      paragraph(
        { type: 'text', text: 'Starter ' },
        {
          type: 'text',
          text: '$15',
          marks: [{ type: 'suggestionInsert', attrs: { suggestionId: OTHER } }],
        }
      )
    );
    const before = editor.state.doc;
    editor.commands.insertContentAt(positionOf(editor, '$15') + 1, '9');
    expect(refused).toHaveBeenCalledWith('inside-other-suggestion');
    expect(editor.state.doc.eq(before)).toBe(true);
    editor.destroy();
  });

  it("moves what's under a resolved suggestion to the person's new one: marks and block attributes", () => {
    const NEXT = '2c7d1f80-3b5e-4c0a-9f8b-4c3e5b6f7081';
    const { editor, marksOf } = setup({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          attrs: { id: BLOCK },
          content: [
            { type: 'text', text: 'Kept ' },
            {
              type: 'text',
              text: 'late',
              marks: [{ type: 'suggestionInsert', attrs: { suggestionId: MINE } }],
            },
            {
              type: 'text',
              text: ' other',
              marks: [{ type: 'suggestionInsert', attrs: { suggestionId: OTHER } }],
            },
          ],
        },
        {
          type: 'paragraph',
          attrs: {
            id: '00000000-0000-4000-8000-000000000002',
            suggestion: { id: MINE, op: 'insert' },
          },
          content: [{ type: 'text', text: 'New block' }],
        },
      ],
    });
    const tr = moveSuggestion(editor.state, MINE, NEXT)!;
    expect(tr.getMeta('addToHistory')).toBe(false);
    editor.view.dispatch(tr);
    expect(marksOf('late')).toEqual([`suggestionInsert:${NEXT}`]);
    expect(marksOf(' other')).toEqual([`suggestionInsert:${OTHER}`]);
    expect(editor.state.doc.child(1).attrs['suggestion']).toEqual({ id: NEXT, op: 'insert' });
    expect(moveSuggestion(editor.state, MINE, NEXT)).toBeNull();
    editor.destroy();
  });

  it('lets remote and server changes through as they are, and everything while editing', () => {
    const { editor, marksOf, setId } = setup(
      paragraph({ type: 'text', text: 'Starter costs $12.' })
    );
    editor.view.dispatch(
      editor.state.tr.insertText('Remote ', 1).setMeta('y-sync$', { isChangeOrigin: true })
    );
    expect(marksOf('Remote')).toEqual([]);
    editor.view.dispatch(editor.state.tr.insertText('Server ', 1).setMeta('addToHistory', false));
    expect(marksOf('Server')).toEqual([]);
    setId(null);
    editor.commands.insertContentAt(1, 'Edited ');
    expect(marksOf('Edited')).toEqual([]);
    editor.destroy();
  });
});
