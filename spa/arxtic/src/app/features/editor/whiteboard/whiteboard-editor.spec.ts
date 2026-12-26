import { Component, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { Editor } from '@tiptap/core';
import { parseWhiteboard, serializeWhiteboard, type WhiteboardScene } from '@arxtic/doc-core';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { OpenDrafts } from '../open-drafts';
import { testEditor } from '../testing';
import { HEIGHT_STEP, WhiteboardEditorComponent } from './whiteboard-editor';
import { findWhiteboard, insertWhiteboard, openWhiteboard } from './whiteboard';

const BOARD = 'b0a1b2c3-0000-4000-8000-000000000001';
const scene = (items: WhiteboardScene['items'] = [], h = 900) =>
  serializeWhiteboard({ v: 1, h, items });

@Component({
  selector: 'app-whiteboard-host',
  standalone: true,
  imports: [WhiteboardEditorComponent],
  providers: [OpenDrafts, { provide: EDITOR_EDITABLE, useFactory: () => signal(true) }],
  template: `@if (editor(); as ed) {
    <app-whiteboard-editor [editor]="ed" />
  }`,
})
class HostComponent {
  readonly editor = signal<Editor | null>(null);
  readonly editable = inject(EDITOR_EDITABLE);
  readonly drafts = inject(OpenDrafts);
}

describe('WhiteboardEditorComponent', () => {
  let editor: Editor;

  function setup(items: WhiteboardScene['items'] = []) {
    editor = testEditor({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          attrs: { id: 'b0a1b2c3-0000-4000-8000-0000000000aa' },
          content: [{ type: 'text', text: 'Intro' }],
        },
        { type: 'whiteboard', attrs: { id: BOARD, scene: scene(items) } },
      ],
    });
    const fixture = TestBed.createComponent(HostComponent);
    fixture.componentInstance.editor.set(editor);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const q = <T extends Element = HTMLElement>(id: string) =>
      root.querySelector(`[data-testid="${id}"]`) as T | null;
    const settle = async () => {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };
    const component = fixture.debugElement.query(
      (d) => d.componentInstance instanceof WhiteboardEditorComponent
    ).componentInstance as WhiteboardEditorComponent;
    const stored = () =>
      parseWhiteboard(findWhiteboard(editor.state.doc, BOARD)!.node.attrs['scene']);
    const pointer = (type: string, x: number, y: number, target: EventTarget = window) =>
      target.dispatchEvent(
        new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX: x, clientY: y })
      );
    /** A press on the board at `x, y` (scene units: jsdom has no layout, so a pixel is a unit), moved to the rest. */
    const drag = (points: [number, number][], target?: Element) => {
      const [first, ...rest] = points;
      pointer('pointerdown', first![0], first![1], target ?? q('wb-board')!.querySelector('svg')!);
      for (const [x, y] of rest) pointer('pointermove', x, y);
      const last = points[points.length - 1]!;
      pointer('pointerup', last[0], last[1]);
    };
    const key = (target: Element, k: string, init: KeyboardEventInit = {}) =>
      target.dispatchEvent(
        new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...init })
      );
    return { fixture, root, q, settle, component, stored, drag, key, pointer };
  }

  afterEach(() => editor?.destroy());

  it('opens on a block, draws with the pen and a rectangle, and writes the board on Done as one change', async () => {
    const view = setup();
    expect(view.q('whiteboard-editor')).toBeNull();
    expect(openWhiteboard(editor, BOARD)).toBe(true);
    await view.settle();
    expect(view.q('whiteboard-editor')).not.toBeNull();
    expect(view.q('wb-tool-pen')!.getAttribute('aria-pressed')).toBe('true');

    view.drag([
      [100, 100],
      [140, 120],
      [200, 160],
    ]);
    await view.settle();
    expect(view.component.draft().items.map((i) => i.k)).toEqual(['pen']);
    expect(view.q('wb-board')!.querySelectorAll('[data-item]').length).toBeGreaterThan(0);
    // Nothing reaches the document before Done.
    expect(view.stored().items).toEqual([]);

    view.q<HTMLButtonElement>('wb-tool-rect')!.click();
    view.q<HTMLButtonElement>('wb-color-blue')!.click();
    await view.settle();
    view.drag([
      [400, 300],
      [700, 500],
    ]);
    await view.settle();
    const steps = editor.state.doc;
    view.q<HTMLButtonElement>('wb-done')!.click();
    await view.settle();
    expect(view.q('whiteboard-editor')).toBeNull();
    const stored = view.stored();
    expect(stored.items.map((i) => i.k)).toEqual(['pen', 'rect']);
    expect(stored.items[1]).toMatchObject({ k: 'rect', c: 'blue', x: 400, y: 300, w: 300, h: 200 });
    expect(editor.state.doc.eq(steps)).toBe(false);
    // One change: a single undo of the editor takes the whole board back.
    editor.commands.undo();
    expect(view.stored().items).toEqual([]);
  });

  it('undoes and redoes its own steps, and Cancel leaves the document as it was', async () => {
    const view = setup();
    openWhiteboard(editor, BOARD);
    await view.settle();
    view.key(view.q('wb-board')!, 'r');
    await view.settle();
    expect(view.q('wb-tool-rect')!.getAttribute('aria-pressed')).toBe('true');
    // A click without a drag gives a shape of the default size.
    view.drag([[500, 400]]);
    await view.settle();
    expect(view.component.draft().items[0]).toMatchObject({ k: 'rect', w: 160, h: 120 });

    view.q<HTMLButtonElement>('wb-undo')!.click();
    await view.settle();
    expect(view.component.draft().items).toEqual([]);
    view.key(view.q('wb-board')!, 'z', { ctrlKey: true, shiftKey: true });
    await view.settle();
    expect(view.component.draft().items).toHaveLength(1);

    view.q<HTMLButtonElement>('wb-taller')!.click();
    await view.settle();
    expect(view.component.draft().h).toBe(900 + HEIGHT_STEP);

    view.q<HTMLButtonElement>('wb-cancel')!.click();
    await view.settle();
    expect(view.q('whiteboard-editor')).toBeNull();
    expect(view.stored()).toEqual(parseWhiteboard(scene()));
  });

  it('adds text and sticky notes from the keyboard, and edits them again', async () => {
    const view = setup();
    openWhiteboard(editor, BOARD);
    await view.settle();
    const board = view.q('wb-board')!;
    view.key(board, 'n');
    await view.settle();
    view.key(board, 'Enter');
    await view.settle();
    const input = view.q<HTMLTextAreaElement>('wb-text-input')!;
    expect(input.getAttribute('aria-label')).toBe('Note text');
    input.value = 'Ship in May';
    input.dispatchEvent(new Event('input'));
    view.key(input, 'Enter', { ctrlKey: true });
    await view.settle();
    expect(view.q('wb-text-input')).toBeNull();
    expect(view.component.draft().items).toEqual([
      expect.objectContaining({ k: 'note', c: 'yellow', t: 'Ship in May' }),
    ]);

    // Text: Enter keeps it (Shift+Enter would be a new line); emptied text goes.
    view.key(board, 't');
    await view.settle();
    view.key(board, 'Enter');
    await view.settle();
    const text = view.q<HTMLTextAreaElement>('wb-text-input')!;
    text.value = 'Owner: Kai';
    text.dispatchEvent(new Event('input'));
    view.key(text, 'Enter');
    await view.settle();
    const added = view.component.draft().items[1]!;
    expect(added).toMatchObject({ k: 'text', t: 'Owner: Kai', z: 2 });

    view.key(board, 'v');
    await view.settle();
    view.pointer('pointerdown', 0, 0, board.querySelector(`[data-item="${added.id}"] text`)!);
    view.pointer('pointerup', 0, 0);
    await view.settle();
    expect(view.component.selectedId()).toBe(added.id);
    view.key(board, 'Enter');
    await view.settle();
    const again = view.q<HTMLTextAreaElement>('wb-text-input')!;
    expect(again.value).toBe('Owner: Kai');
    again.value = '';
    again.dispatchEvent(new Event('input'));
    view.key(again, 'Enter');
    await view.settle();
    expect(view.component.draft().items.map((i) => i.k)).toEqual(['note']);

    view.q<HTMLButtonElement>('wb-done')!.click();
    await view.settle();
    expect(view.stored().items).toEqual([expect.objectContaining({ k: 'note', t: 'Ship in May' })]);
  });

  it('selects, moves, recolours and deletes items, and the eraser takes what it touches', async () => {
    const view = setup([
      { id: 'r1', k: 'rect', c: 'ink', s: 2, f: false, x: 100, y: 100, w: 200, h: 100 },
      { id: 'e1', k: 'ellipse', c: 'red', s: 2, f: true, x: 600, y: 100, w: 200, h: 100 },
    ]);
    openWhiteboard(editor, BOARD);
    await view.settle();
    const board = view.q('wb-board')!;
    view.q<HTMLButtonElement>('wb-tool-select')!.click();
    await view.settle();
    view.drag(
      [
        [150, 150],
        [190, 170],
      ],
      board.querySelector('[data-item="r1"]')!
    );
    await view.settle();
    expect(view.component.draft().items[0]).toMatchObject({ id: 'r1', x: 140, y: 120 });
    expect(view.component.selectedId()).toBe('r1');

    view.key(board, 'ArrowRight', { shiftKey: true });
    view.q<HTMLButtonElement>('wb-color-green')!.click();
    view.q<HTMLButtonElement>('wb-fill')!.click();
    await view.settle();
    expect(view.component.draft().items[0]).toMatchObject({
      id: 'r1',
      x: 190,
      c: 'green',
      f: true,
    });
    expect(view.q('wb-fill')!.getAttribute('aria-pressed')).toBe('true');

    view.key(board, 'Delete');
    await view.settle();
    expect(view.component.draft().items.map((i) => i.id)).toEqual(['e1']);

    view.key(board, 'e');
    await view.settle();
    view.drag([[700, 150]], board.querySelector('[data-item="e1"]')!);
    await view.settle();
    expect(view.component.draft().items).toEqual([]);
    expect(view.q('wb-status')!.textContent).toContain('Erased 1 item');
  });

  it("shows other people's changes while open and keeps them when it writes", async () => {
    const view = setup([
      { id: 'r1', k: 'rect', c: 'ink', s: 2, f: false, x: 100, y: 100, w: 200, h: 100 },
    ]);
    openWhiteboard(editor, BOARD);
    await view.settle();
    view.key(view.q('wb-board')!, 'r');
    view.drag([
      [800, 400],
      [900, 500],
    ]);
    await view.settle();

    // Someone else adds a note meanwhile.
    const found = findWhiteboard(editor.state.doc, BOARD)!;
    const theirs = parseWhiteboard(found.node.attrs['scene']);
    theirs.items.push({
      id: 'n9',
      k: 'note',
      c: 'blue',
      x: 10,
      y: 600,
      w: 200,
      h: 120,
      t: 'Theirs',
    });
    editor.view.dispatch(
      editor.state.tr.setNodeMarkup(found.pos, undefined, {
        ...found.node.attrs,
        scene: serializeWhiteboard(theirs),
      })
    );
    await view.settle();
    expect(view.component.draft().items.map((i) => i.id)).toEqual(['r1', 'n9', expect.any(String)]);

    view.q<HTMLButtonElement>('wb-done')!.click();
    await view.settle();
    expect(view.stored().items.map((i) => i.k)).toEqual(['rect', 'note', 'rect']);
  });

  it('says so when the board leaves the document while open, and keeps nothing', async () => {
    const view = setup();
    openWhiteboard(editor, BOARD);
    await view.settle();
    view.drag([
      [10, 10],
      [50, 50],
    ]);
    const found = findWhiteboard(editor.state.doc, BOARD)!;
    editor.view.dispatch(editor.state.tr.delete(found.pos, found.pos + found.node.nodeSize));
    await view.settle();
    expect(view.q('wb-gone')).not.toBeNull();
    expect(view.q<HTMLButtonElement>('wb-done')!.disabled).toBe(true);
    view.key(view.q('whiteboard-editor')!, 'Escape');
    await view.settle();
    expect(view.q('whiteboard-editor'), 'the drawing stays to be looked at').not.toBeNull();
    view.q<HTMLButtonElement>('wb-cancel')!.click();
    await view.settle();
    expect(view.q('whiteboard-editor')).toBeNull();
    expect(findWhiteboard(editor.state.doc, BOARD)).toBeNull();
  });

  it('keeps the drawing open while the document takes no changes, and counts it as unsaved', async () => {
    const view = setup();
    const { drafts, editable } = view.fixture.componentInstance;
    openWhiteboard(editor, BOARD);
    await view.settle();
    expect(drafts.any()).toBe(false);
    view.drag([
      [10, 10],
      [50, 50],
    ]);
    expect(drafts.any()).toBe(true);
    editable.set(false);
    view.key(view.q('whiteboard-editor')!, 'Escape');
    await view.settle();
    expect(view.q('wb-read-only')).not.toBeNull();
    expect(view.q<HTMLButtonElement>('wb-done')!.disabled).toBe(true);

    editable.set(true);
    await view.settle();
    view.q<HTMLButtonElement>('wb-done')!.click();
    await view.settle();
    expect(view.stored().items).toHaveLength(1);
    expect(drafts.any()).toBe(false);
  });

  it('inserts a board from the slash menu and opens it; read-only editors open nothing', async () => {
    const view = setup();
    editor.commands.setTextSelection(3);
    insertWhiteboard(editor);
    await view.settle();
    expect(view.q('whiteboard-editor')).not.toBeNull();
    expect(view.component.blockId()).not.toBe(BOARD);
    view.q<HTMLButtonElement>('wb-cancel')!.click();
    await view.settle();

    editor.setEditable(false);
    expect(openWhiteboard(editor, BOARD)).toBe(false);
  });
});
