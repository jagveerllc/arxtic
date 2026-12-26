import { TextSelection } from '@tiptap/pm/state';
import { testEditor } from '../testing';
import { SLASH_ITEMS } from '../extensions/slash-command';
import {
  canKeepSelectionCurrent,
  caretDraft,
  keepCaretCurrent,
  keepSelectionCurrent,
  placeSection,
  registerKeepCurrent,
  selectionDraft,
  titleFrom,
} from './keep-current';
import { BLOCK, BLOCK_2, BLOCK_3, SECTION, doc, liveSection, paragraph } from './testing';

const heading = (id: string, text: string) => ({
  type: 'heading',
  attrs: { id, level: 2 },
  content: [{ type: 'text', text }],
});

function select(editor: ReturnType<typeof testEditor>, from: number, to: number) {
  editor.view.dispatch(
    editor.state.tr.setSelection(TextSelection.create(editor.state.doc, from, to))
  );
}

function types(editor: ReturnType<typeof testEditor>): string[] {
  const list: string[] = [];
  editor.state.doc.forEach((n) => list.push(n.type.name));
  return list;
}

describe('Keep this current', () => {
  it('takes the top-level blocks a selection touches, with a title from their first heading', () => {
    const editor = testEditor(
      doc(paragraph(BLOCK, 'Intro'), heading(BLOCK_2, 'Pricing'), paragraph(BLOCK_3, 'Starter $12'))
    );
    // From inside the heading to inside the last paragraph.
    select(editor, 10, 20);
    expect(selectionDraft(editor.state)).toEqual({
      target: { kind: 'wrap', blockIds: [BLOCK_2, BLOCK_3] },
      title: 'Pricing',
    });
    editor.destroy();
  });

  it("doesn't take a block the selection only reaches the start of", () => {
    const editor = testEditor(doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans')));
    // From the start of "Intro" to the very start of "Plans" (dragging down a line).
    select(editor, 1, 8);
    expect(selectionDraft(editor.state)?.target).toEqual({ kind: 'wrap', blockIds: [BLOCK] });
    editor.destroy();
  });

  it('refuses a selection that reaches into a live section (sections never nest), or nothing selected', () => {
    const editor = testEditor(
      doc(paragraph(BLOCK, 'Intro'), liveSection(SECTION, paragraph(BLOCK_2, 'Plans')))
    );
    select(editor, 2, 12);
    expect(selectionDraft(editor.state)).toBeNull();
    select(editor, 2, 2);
    expect(selectionDraft(editor.state)).toBeNull();
    editor.destroy();
  });

  it('titles from the start of the text without a heading', () => {
    const editor = testEditor(doc(paragraph(BLOCK, 'x'.repeat(80))));
    expect(titleFrom([editor.state.doc.child(0)])).toHaveLength(60);
    expect(titleFrom([editor.state.doc.child(0)]).endsWith('…')).toBe(true);
    editor.destroy();
  });

  it('wraps the blocks in a liveSection when the ID arrives, keeping their IDs and text', () => {
    const editor = testEditor(
      doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans'), paragraph(BLOCK_3, 'Outro'))
    );
    expect(placeSection(editor, SECTION, { kind: 'wrap', blockIds: [BLOCK_3, BLOCK_2] })).toBe(
      true
    );
    expect(types(editor)).toEqual(['paragraph', 'liveSection']);
    const section = editor.state.doc.child(1);
    expect(section.attrs['sectionId']).toBe(SECTION);
    expect(section.childCount).toBe(2);
    expect(section.child(0).attrs['id']).toBe(BLOCK_2);
    expect(section.textContent).toBe('PlansOutro');
    editor.destroy();
  });

  it('wraps what is left of the blocks, but not blocks someone split up', () => {
    const editor = testEditor(
      doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans'), paragraph(BLOCK_3, 'Outro'))
    );
    expect(placeSection(editor, SECTION, { kind: 'wrap', blockIds: [BLOCK, BLOCK_3] })).toBe(false);
    expect(placeSection(editor, SECTION, { kind: 'wrap', blockIds: ['gone'] })).toBe(false);
    expect(types(editor)).toEqual(['paragraph', 'paragraph', 'paragraph']);
    expect(placeSection(editor, SECTION, { kind: 'wrap', blockIds: [BLOCK_2, 'gone'] })).toBe(true);
    expect(types(editor)).toEqual(['paragraph', 'liveSection', 'paragraph']);
    editor.destroy();
  });

  it('never wraps with an ID that isn’t a UUID', () => {
    const editor = testEditor(doc(paragraph(BLOCK, 'Intro')));
    expect(placeSection(editor, 'not-a-uuid', { kind: 'wrap', blockIds: [BLOCK] })).toBe(false);
    editor.destroy();
  });

  it('puts a new section in place of an empty paragraph at the caret, or after its block', () => {
    const editor = testEditor(
      doc(paragraph(BLOCK, 'Intro'), { type: 'paragraph', attrs: { id: BLOCK_2 } })
    );
    select(editor, 8, 8);
    const draft = caretDraft(editor.state);
    expect(draft.target).toEqual({ kind: 'insert', anchorId: BLOCK_2, replace: true });
    expect(placeSection(editor, SECTION, draft.target)).toBe(true);
    expect(types(editor)).toEqual(['paragraph', 'liveSection']);
    // The caret is in the new section.
    expect(editor.state.selection.$from.node(1).type.name).toBe('liveSection');

    select(editor, 2, 2);
    expect(caretDraft(editor.state).target).toEqual({
      kind: 'insert',
      anchorId: BLOCK,
      replace: false,
    });
    expect(
      placeSection(editor, '8e2d1b63-6c1f-4b62-8a4a-1d7f8d1f3b22', caretDraft(editor.state).target)
    ).toBe(true);
    expect(types(editor)).toEqual(['paragraph', 'liveSection', 'liveSection']);
    editor.destroy();
  });

  it('puts a new section after the section the caret is in, and at the end without an anchor', () => {
    const editor = testEditor(
      doc(liveSection(SECTION, paragraph(BLOCK, 'Plans')), paragraph(BLOCK_2, 'End'))
    );
    select(editor, 3, 3);
    const target = caretDraft(editor.state).target;
    expect(target.kind === 'insert' && target.replace).toBe(false);
    expect(placeSection(editor, '8e2d1b63-6c1f-4b62-8a4a-1d7f8d1f3b22', target)).toBe(true);
    expect(types(editor)).toEqual(['liveSection', 'liveSection', 'paragraph']);
    expect(
      placeSection(editor, '9f3e2c74-7d20-4c73-9b5b-2e8f9e204c33', {
        kind: 'insert',
        anchorId: 'gone',
        replace: true,
      })
    ).toBe(true);
    expect(types(editor)).toEqual(['liveSection', 'liveSection', 'paragraph', 'liveSection']);
    editor.destroy();
  });

  it('reaches the page’s store through the editor: the selection menu and /live', () => {
    const editor = testEditor(
      doc(paragraph(BLOCK, 'Intro'), {
        type: 'paragraph',
        attrs: { id: BLOCK_2 },
        content: [{ type: 'text', text: '/live' }],
      })
    );
    select(editor, 2, 5);
    expect(canKeepSelectionCurrent(editor)).toBe(false);
    expect(keepSelectionCurrent(editor)).toBe(false);

    const start = vi.fn();
    let available = true;
    const unregister = registerKeepCurrent(editor, { available: () => available, start });
    expect(canKeepSelectionCurrent(editor)).toBe(true);
    expect(keepSelectionCurrent(editor)).toBe(true);
    expect(start).toHaveBeenCalledWith({
      target: { kind: 'wrap', blockIds: [BLOCK] },
      title: 'Intro',
    });

    // `/live`: the typed text goes, then "Keep this current" opens for a new section there.
    const live = SLASH_ITEMS.find((i) => i.key === 'live')!;
    select(editor, 13, 13);
    live.run({ editor, range: { from: 8, to: 13 }, pickImage: () => undefined });
    expect(editor.state.doc.child(1).textContent).toBe('');
    expect(start).toHaveBeenLastCalledWith({
      target: { kind: 'insert', anchorId: BLOCK_2, replace: true },
      title: '',
    });

    available = false;
    expect(canKeepSelectionCurrent(editor)).toBe(false);
    expect(keepCaretCurrent(editor)).toBe(false);
    unregister();
    available = true;
    expect(keepCaretCurrent(editor)).toBe(false);
    editor.destroy();
  });
});
