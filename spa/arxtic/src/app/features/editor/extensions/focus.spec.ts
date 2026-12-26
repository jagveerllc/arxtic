import { testEditor } from '../testing';
import { ImmediateFocus } from './focus';

/** One microtask: after the command's transaction, before any further input event could run. */
const microtask = () => Promise.resolve();

describe('ImmediateFocus', () => {
  it('gives the editor the focus before the next input event, with the selection where asked', async () => {
    const editor = testEditor('Working on it.', { extensions: [ImmediateFocus] });
    expect(document.activeElement).not.toBe(editor.view.dom);

    editor.commands.focus('end');
    await microtask();
    expect(document.activeElement).toBe(editor.view.dom);
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);
    editor.destroy();
  });

  it('keeps the chained form working: focus, then more commands, in one transaction', async () => {
    const editor = testEditor('Hello', { extensions: [ImmediateFocus] });
    editor.chain().focus('start').insertContent('Oh, ').run();
    await microtask();
    expect(document.activeElement).toBe(editor.view.dom);
    expect(editor.state.doc.textContent).toBe('Oh, Hello');
    editor.destroy();
  });

  it("does nothing to an editor that already has the focus, and focus(false) doesn't take it", async () => {
    const editor = testEditor('Text', { extensions: [ImmediateFocus] });
    expect(editor.commands.focus(false)).toBe(true);
    await microtask();
    expect(document.activeElement).not.toBe(editor.view.dom);
    editor.commands.focus(3);
    await microtask();
    expect(editor.state.selection.from).toBe(3);
    expect(editor.commands.focus()).toBe(true);
    editor.destroy();
  });

  it("baseline: Tiptap's own focus() waits for the next animation frame (why this exists)", async () => {
    const editor = testEditor('Working on it.');
    editor.commands.focus('end');
    await microtask();
    expect(document.activeElement).not.toBe(editor.view.dom);
    editor.destroy();
  });
});
