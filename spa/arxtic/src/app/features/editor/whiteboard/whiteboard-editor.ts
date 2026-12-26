import {
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import type { Editor } from '@tiptap/core';
import {
  WHITEBOARD_COLORS,
  WHITEBOARD_FONT,
  WHITEBOARD_MAX_HEIGHT,
  WHITEBOARD_MIN_HEIGHT,
  WHITEBOARD_NOTE_COLORS,
  applyWhiteboardOps,
  newWhiteboardId,
  parseWhiteboard,
  serializeWhiteboard,
  type WhiteboardColor,
  type WhiteboardItem,
  type WhiteboardNoteColor,
  type WhiteboardOp,
  type WhiteboardScene,
  type WhiteboardSize,
} from '@arxtic/doc-core';
import { DialogFocusDirective } from '@jagveerllc/platform/ui';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { OpenDrafts } from '../open-drafts';
import {
  BOARD_WIDTH,
  findWhiteboard,
  itemBounds,
  moveItem,
  registerWhiteboardEditor,
  renderWhiteboard,
  renderWhiteboardItem,
} from './whiteboard';

export type WhiteboardTool =
  'select' | 'pen' | 'line' | 'arrow' | 'rect' | 'ellipse' | 'diamond' | 'text' | 'note' | 'eraser';

interface ToolSpec {
  key: WhiteboardTool;
  label: string;
  glyph: string;
  /** The letter that picks it. */
  shortcut: string;
}

export const WHITEBOARD_TOOLS: ToolSpec[] = [
  { key: 'select', label: $localize`Select and move`, glyph: '↖', shortcut: 'V' },
  { key: 'pen', label: $localize`Pen`, glyph: '✎', shortcut: 'P' },
  { key: 'line', label: $localize`Line`, glyph: '╱', shortcut: 'L' },
  { key: 'arrow', label: $localize`Arrow`, glyph: '→', shortcut: 'A' },
  { key: 'rect', label: $localize`Rectangle`, glyph: '▭', shortcut: 'R' },
  { key: 'ellipse', label: $localize`Ellipse`, glyph: '◯', shortcut: 'O' },
  { key: 'diamond', label: $localize`Diamond`, glyph: '◇', shortcut: 'D' },
  { key: 'text', label: $localize`Text`, glyph: 'T', shortcut: 'T' },
  { key: 'note', label: $localize`Sticky note`, glyph: '▤', shortcut: 'N' },
  { key: 'eraser', label: $localize`Eraser`, glyph: '⌫', shortcut: 'E' },
];

const COLOR_NAMES: Record<WhiteboardColor | WhiteboardNoteColor, string> = {
  ink: $localize`Ink`,
  gray: $localize`Grey`,
  red: $localize`Red`,
  orange: $localize`Orange`,
  yellow: $localize`Yellow`,
  green: $localize`Green`,
  blue: $localize`Blue`,
  purple: $localize`Purple`,
  pink: $localize`Pink`,
};
const SIZES: { value: WhiteboardSize; label: string }[] = [
  { value: 1, label: $localize`Small` },
  { value: 2, label: $localize`Medium` },
  { value: 3, label: $localize`Large` },
];
/** How much Taller and Shorter change the board, in scene units. */
export const HEIGHT_STEP = 300;
/** A new note's size, and the smallest a drag makes a shape. */
const NOTE_SIZE = { w: 280, h: 200 };
const MIN_DRAG = 6;
/** doc-core draws a note's text at this size. */
const NOTE_FONT = 22;

interface TextEdit {
  /** The item being edited, or null for a new one. */
  id: string | null;
  kind: 'text' | 'note';
  x: number;
  y: number;
  w: number;
  h: number;
  /** Its font size in scene units (the field scales it with the board). */
  font: number;
  value: string;
}

type Gesture =
  | { kind: 'draw'; item: WhiteboardItem; startX: number; startY: number }
  | { kind: 'move'; item: WhiteboardItem; startX: number; startY: number; dx: number; dy: number }
  | { kind: 'erase'; erased: Set<string> };

/**
 * The whiteboard editor (CONTRACTS C2 `whiteboard`), one per editor page: a dialog over the page with the board and
 * its tools (select and move, pen, line, arrow, rectangle, ellipse, diamond, text, sticky note, eraser), colours,
 * sizes, fill, Undo and Redo, and the board's height. What the dialog shows is the document's scene now with this
 * session's changes on top (`applyWhiteboardOps`), so other people's drawing shows up meanwhile and nothing of theirs
 * is overwritten: Done (or Escape) writes the result as one change, which in suggesting mode is one suggestion.
 * Cancel drops the session's changes. While the document can't take them, Done leaves the board open and says why.
 *
 * Keyboard: the tools' letters, Ctrl/Cmd+Z and Ctrl/Cmd+Shift+Z, Delete for the selected item, arrow keys to move it
 * (Shift for larger steps), Enter on the board to add text or a note at its centre (or edit the selected one).
 */
@Component({
  selector: 'app-whiteboard-editor',
  standalone: true,
  imports: [DialogFocusDirective],
  template: `
    @if (blockId()) {
      <div class="dialog-backdrop whiteboard-backdrop">
        <div
          appDialogFocus
          class="dialog whiteboard-dialog"
          role="dialog"
          aria-modal="true"
          aria-labelledby="whiteboard-title"
          (keydown)="onKey($event)"
          data-testid="whiteboard-editor"
        >
          <div class="whiteboard-head">
            <h2 i18n id="whiteboard-title" class="dialog-title">Whiteboard</h2>
            <div class="whiteboard-actions">
              <button
                i18n
                type="button"
                class="btn btn-ghost btn-sm"
                (click)="undo()"
                [disabled]="!ops().length"
                data-testid="wb-undo"
              >
                Undo
              </button>
              <button
                i18n
                type="button"
                class="btn btn-ghost btn-sm"
                (click)="redo()"
                [disabled]="!undone().length"
                data-testid="wb-redo"
              >
                Redo
              </button>
              <button
                i18n
                type="button"
                class="btn btn-ghost btn-sm"
                (click)="cancel()"
                data-testid="wb-cancel"
              >
                Cancel
              </button>
              <button
                i18n
                type="button"
                class="btn btn-primary btn-sm"
                (click)="done()"
                [disabled]="refused()"
                data-testid="wb-done"
              >
                Done
              </button>
            </div>
          </div>

          <div class="whiteboard-bar">
            <div class="whiteboard-group" role="group" i18n-aria-label aria-label="Tools">
              @for (t of tools; track t.key) {
                <button
                  type="button"
                  class="wb-tool"
                  [attr.aria-pressed]="tool() === t.key"
                  [title]="t.label + ' (' + t.shortcut + ')'"
                  (click)="setTool(t.key)"
                  [attr.data-testid]="'wb-tool-' + t.key"
                >
                  <span aria-hidden="true">{{ t.glyph }}</span><span class="sr-only">{{
                    t.label
                  }}</span>
                </button>
              }
            </div>
            <div class="whiteboard-group" role="group" i18n-aria-label aria-label="Colour">
              @for (c of palette(); track c) {
                <button
                  type="button"
                  class="wb-swatch"
                  [attr.aria-pressed]="currentColor() === c"
                  [title]="colorNames[c]"
                  (click)="setColor(c)"
                  [attr.data-testid]="'wb-color-' + c"
                >
                  <span
                    [class]="'wb-swatch-dot ' + (notePalette() ? 'wb-n-' : 'wb-c-') + c"
                    aria-hidden="true"
                  ></span>
                  <span class="sr-only">{{ colorNames[c] }}</span>
                </button>
              }
            </div>
            @if (showSizes()) {
              <div
                class="whiteboard-group"
                role="group"
                [attr.aria-label]="textSizes() ? text.textSize : text.stroke"
              >
                @for (s of sizes; track s.value) {
                  <button
                    type="button"
                    class="wb-tool wb-size"
                    [attr.aria-pressed]="currentSize() === s.value"
                    (click)="setSize(s.value)"
                    [attr.data-testid]="'wb-size-' + s.value"
                  >
                    {{ s.label }}
                  </button>
                }
              </div>
            }
            @if (
              tool() === 'rect' || tool() === 'ellipse' || tool() === 'diamond' || selectedShape()
            ) {
              <button
                i18n
                type="button"
                class="wb-tool wb-size"
                [attr.aria-pressed]="currentFill()"
                (click)="toggleFill()"
                data-testid="wb-fill"
              >
                Fill
              </button>
            }
            <div class="whiteboard-group" role="group" i18n-aria-label aria-label="Board">
              <button
                i18n
                type="button"
                class="wb-tool wb-size"
                (click)="resize(-1)"
                [disabled]="draft().h <= minHeight"
                data-testid="wb-shorter"
              >
                Shorter
              </button>
              <button
                i18n
                type="button"
                class="wb-tool wb-size"
                (click)="resize(1)"
                [disabled]="draft().h >= maxHeight"
                data-testid="wb-taller"
              >
                Taller
              </button>
            </div>
            @if (selected(); as item) {
              <div class="whiteboard-group" role="group" i18n-aria-label aria-label="Selected">
                @if (item.k === 'text' || item.k === 'note') {
                  <button
                    i18n
                    type="button"
                    class="wb-tool wb-size"
                    (click)="editText(item)"
                    data-testid="wb-edit-text"
                  >
                    Edit text
                  </button>
                }
                <button
                  i18n
                  type="button"
                  class="wb-tool wb-size"
                  (click)="removeSelected()"
                  data-testid="wb-delete"
                >
                  Delete
                </button>
              </div>
            }
          </div>

          @if (gone()) {
            <p i18n class="notice notice-warning mx-4 mt-3" role="alert" data-testid="wb-gone">
              This whiteboard was removed from the document meanwhile, so these changes can't be
              kept.
            </p>
          } @else if (refused()) {
            <p i18n class="notice notice-warning mx-4 mt-3" role="alert" data-testid="wb-read-only">
              The document can't be changed right now, so Done can't keep these changes. They stay
              here until you press Cancel or leave the page.
            </p>
          }

          <div class="whiteboard-stage">
            <div class="whiteboard-sheet">
              <div
                #board
                class="whiteboard-board"
                [attr.data-tool]="tool()"
                tabindex="0"
                autofocus
                role="application"
                i18n-aria-roledescription
                aria-roledescription="whiteboard"
                i18n-aria-label
                aria-label="Board"
                aria-describedby="whiteboard-hint"
                (pointerdown)="onPointerDown($event)"
                (dblclick)="onDoubleClick($event)"
                data-testid="wb-board"
              ></div>
              @if (textEdit(); as te) {
                <textarea
                  #textInput
                  class="whiteboard-text-input"
                  [class.is-note]="te.kind === 'note'"
                  [style.left.%]="(te.x / boardWidth) * 100"
                  [style.top.%]="(te.y / draft().h) * 100"
                  [style.width.%]="(te.w / boardWidth) * 100"
                  [style.height.%]="(te.h / draft().h) * 100"
                  [style.--wb-font]="te.font"
                  [attr.aria-label]="te.kind === 'note' ? text.noteText : text.boxText"
                  [value]="te.value"
                  (input)="updateText($any($event.target).value)"
                  (keydown)="onTextKey($event)"
                  (blur)="commitText()"
                  data-testid="wb-text-input"
                ></textarea>
              }
            </div>
          </div>
          <p i18n id="whiteboard-hint" class="whiteboard-hint">
            Draw with the pointer. Keys: the tools' letters, Delete removes the selected item, arrow
            keys move it, Enter adds text or a note with those tools. Done keeps your changes;
            Cancel drops them.
          </p>
          <p class="sr-only" role="status" aria-live="polite" data-testid="wb-status">
            {{ status() }}
          </p>
        </div>
      </div>
    }
  `,
})
export class WhiteboardEditorComponent {
  /** Words the template chooses between. */
  readonly text = {
    textSize: $localize`Text size`,
    stroke: $localize`Stroke`,
    noteText: $localize`Note text`,
    boxText: $localize`Text`,
  };
  readonly editor = input.required<Editor>();

  private readonly board = viewChild<ElementRef<HTMLElement>>('board');
  private readonly textInput = viewChild<ElementRef<HTMLTextAreaElement>>('textInput');

  readonly tools = WHITEBOARD_TOOLS;
  readonly sizes = SIZES;
  readonly colorNames = COLOR_NAMES;
  readonly boardWidth = BOARD_WIDTH;
  readonly minHeight = WHITEBOARD_MIN_HEIGHT;
  readonly maxHeight = WHITEBOARD_MAX_HEIGHT;

  /** The block being edited; null while closed. */
  readonly blockId = signal<string | null>(null);
  /** The document's scene now (other people's changes arrive here). */
  readonly base = signal<WhiteboardScene>(parseWhiteboard(''));
  /** Set when the block left the document. */
  readonly gone = signal(false);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });
  /** The document can't take the board: it was removed, or the person can't write in the document any more. */
  readonly refused = computed(() => this.gone() || this.editableNow?.() === false);
  /** This session's changes, oldest first; Undo moves them to `undone`. */
  readonly ops = signal<WhiteboardOp[]>([]);
  readonly undone = signal<WhiteboardOp[]>([]);
  readonly draft = computed(() => applyWhiteboardOps(this.base(), this.ops()));

  readonly tool = signal<WhiteboardTool>('pen');
  readonly color = signal<WhiteboardColor>('ink');
  readonly noteColor = signal<WhiteboardNoteColor>('yellow');
  readonly size = signal<WhiteboardSize>(2);
  readonly fill = signal(false);
  readonly selectedId = signal<string | null>(null);
  readonly textEdit = signal<TextEdit | null>(null);
  readonly status = signal('');

  readonly selected = computed(() => {
    const id = this.selectedId();
    return id ? (this.draft().items.find((i) => i.id === id) ?? null) : null;
  });
  readonly selectedShape = computed(() => {
    const item = this.selected();
    return item?.k === 'rect' || item?.k === 'ellipse' || item?.k === 'diamond';
  });
  /** Text size or stroke width: for the tools that draw with one, or the selected item that has one. */
  readonly showSizes = computed(() => {
    const item = this.selected();
    if (item) return item.k !== 'note';
    const tool = this.tool();
    return tool !== 'select' && tool !== 'note' && tool !== 'eraser';
  });
  readonly textSizes = computed(() => (this.selected()?.k ?? this.tool()) === 'text');
  readonly currentSize = computed<WhiteboardSize>(() => {
    const item = this.selected();
    if (item?.k === 'text') return item.z;
    if (item && item.k !== 'note') return item.s;
    return this.size();
  });
  readonly currentFill = computed(() => {
    const item = this.selected();
    return item?.k === 'rect' || item?.k === 'ellipse' || item?.k === 'diamond'
      ? item.f
      : this.fill();
  });
  readonly notePalette = computed(() => {
    const item = this.selected();
    return item ? item.k === 'note' : this.tool() === 'note';
  });
  readonly palette = computed<readonly (WhiteboardColor | WhiteboardNoteColor)[]>(() =>
    this.notePalette() ? WHITEBOARD_NOTE_COLORS : WHITEBOARD_COLORS
  );
  readonly currentColor = computed(() => {
    const item = this.selected();
    if (item) return item.c;
    return this.tool() === 'note' ? this.noteColor() : this.color();
  });

  private gesture: Gesture | null = null;
  private preview: SVGElement | null = null;
  private stopListening: (() => void) | null = null;

  constructor() {
    effect((onCleanup) => {
      const editor = this.editor();
      onCleanup(registerWhiteboardEditor(editor, (id) => this.open(id)));
      const sync = () => this.syncBase();
      editor.on('transaction', sync);
      onCleanup(() => editor.off('transaction', sync));
    });
    // Draw the board whenever the draft or the selection changes.
    effect(() => {
      const scene = this.draft();
      const selected = this.selected();
      const host = this.board()?.nativeElement;
      if (!host) return;
      untracked(() => this.draw(host, scene, selected));
    });
    const counted = inject(OpenDrafts, { optional: true })?.add(
      computed(() => !!this.ops().length || !!this.textEdit()?.value.trim())
    );
    inject(DestroyRef).onDestroy(() => {
      this.endGesture();
      counted?.();
    });
  }

  open(blockId: string): void {
    this.blockId.set(blockId);
    this.ops.set([]);
    this.undone.set([]);
    this.selectedId.set(null);
    this.textEdit.set(null);
    this.gone.set(false);
    this.tool.set('pen');
    this.status.set('');
    this.syncBase();
  }

  /** Reads the block's scene from the document (after every transaction while open). */
  private syncBase(): void {
    const id = this.blockId();
    if (!id) return;
    const found = findWhiteboard(this.editor().state.doc, id);
    if (!found) {
      this.gone.set(true);
      return;
    }
    const scene = found.node.attrs['scene'];
    if (serializeWhiteboard(this.base()) !== scene) this.base.set(parseWhiteboard(scene));
  }

  // ---- Tools and settings --------------------------------------------------------------------------------------

  setTool(tool: WhiteboardTool): void {
    this.commitText();
    this.tool.set(tool);
    if (tool !== 'select') this.selectedId.set(null);
    this.fill.set(false);
  }

  setColor(color: WhiteboardColor | WhiteboardNoteColor): void {
    const item = this.selected();
    if (item) {
      const allowed: readonly string[] =
        item.k === 'note' ? WHITEBOARD_NOTE_COLORS : WHITEBOARD_COLORS;
      if (allowed.includes(color) && item.c !== color)
        this.change({ op: 'update', items: [{ ...item, c: color } as WhiteboardItem] });
      return;
    }
    if (this.tool() === 'note') this.noteColor.set(color as WhiteboardNoteColor);
    else this.color.set(color as WhiteboardColor);
  }

  setSize(size: WhiteboardSize): void {
    this.size.set(size);
    const item = this.selected();
    if (!item || item.k === 'note' || this.currentSize() === size) return;
    this.change({
      op: 'update',
      items: [item.k === 'text' ? { ...item, z: size } : { ...item, s: size }],
    });
  }

  toggleFill(): void {
    const item = this.selected();
    if (item && (item.k === 'rect' || item.k === 'ellipse' || item.k === 'diamond')) {
      this.change({ op: 'update', items: [{ ...item, f: !item.f }] });
      return;
    }
    this.fill.update((f) => !f);
  }

  resize(direction: 1 | -1): void {
    const h = Math.min(
      WHITEBOARD_MAX_HEIGHT,
      Math.max(WHITEBOARD_MIN_HEIGHT, this.draft().h + direction * HEIGHT_STEP)
    );
    this.change({ op: 'height', h });
    this.status.set($localize`The board is ${h}:h: units high.`);
  }

  // ---- History, Done and Cancel ------------------------------------------------------------------------------

  private change(op: WhiteboardOp): void {
    this.ops.update((ops) => [...ops, op]);
    this.undone.set([]);
  }

  undo(): void {
    const ops = this.ops();
    if (!ops.length) return;
    this.undone.update((u) => [...u, ops[ops.length - 1]!]);
    this.ops.set(ops.slice(0, -1));
    this.selectedId.set(null);
    this.status.set($localize`Undone.`);
  }

  redo(): void {
    const undone = this.undone();
    if (!undone.length) return;
    this.ops.update((ops) => [...ops, undone[undone.length - 1]!]);
    this.undone.set(undone.slice(0, -1));
    this.status.set($localize`Redone.`);
  }

  /** Writes the board to the document as one change (one suggestion in suggesting mode), and closes. */
  done(): void {
    this.commitText();
    const id = this.blockId();
    const editor = this.editor();
    if (id && this.ops().length) {
      if (this.refused()) return;
      const found = findWhiteboard(editor.state.doc, id);
      const scene = serializeWhiteboard(this.draft());
      if (found && found.node.attrs['scene'] !== scene) {
        editor
          .chain()
          .command(({ tr }) => {
            tr.setNodeMarkup(found.pos, undefined, { ...found.node.attrs, scene });
            return true;
          })
          .run();
      }
    }
    this.close();
  }

  cancel(): void {
    this.textEdit.set(null);
    this.close();
  }

  private close(): void {
    this.endGesture();
    this.blockId.set(null);
    this.ops.set([]);
    this.undone.set([]);
    this.textEdit.set(null);
  }

  // ---- Keyboard ------------------------------------------------------------------------------------------------

  onKey(event: KeyboardEvent): void {
    if (event.target instanceof HTMLTextAreaElement) return;
    const mod = event.metaKey || event.ctrlKey;
    const key = event.key;
    if (key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      if (this.selectedId()) this.selectedId.set(null);
      else this.done();
      return;
    }
    if (mod && key.toLowerCase() === 'z') {
      event.preventDefault();
      if (event.shiftKey) this.redo();
      else this.undo();
      return;
    }
    if (mod && key.toLowerCase() === 'y') {
      event.preventDefault();
      this.redo();
      return;
    }
    // The rest act on the board, not while a button or field has the focus (Enter and Space press buttons).
    if (event.target !== this.board()?.nativeElement || mod || event.altKey) return;
    const item = this.selected();
    if ((key === 'Delete' || key === 'Backspace') && item) {
      event.preventDefault();
      this.removeSelected();
      return;
    }
    if (key.startsWith('Arrow') && item) {
      event.preventDefault();
      const step = event.shiftKey ? 50 : 10;
      const dx = key === 'ArrowLeft' ? -step : key === 'ArrowRight' ? step : 0;
      const dy = key === 'ArrowUp' ? -step : key === 'ArrowDown' ? step : 0;
      this.change({ op: 'update', items: [moveItem(item, dx, dy)] });
      return;
    }
    if (key === 'Enter') {
      event.preventDefault();
      if (item && (item.k === 'text' || item.k === 'note')) this.editText(item);
      else if (this.tool() === 'text' || this.tool() === 'note') {
        const scene = this.draft();
        this.startText(
          this.tool() as 'text' | 'note',
          BOARD_WIDTH / 2 - NOTE_SIZE.w / 2,
          scene.h / 2 - NOTE_SIZE.h / 2
        );
      }
      return;
    }
    const tool = WHITEBOARD_TOOLS.find((t) => t.shortcut.toLowerCase() === key.toLowerCase());
    if (tool && !event.shiftKey) {
      event.preventDefault();
      this.setTool(tool.key);
      this.status.set($localize`${tool.label}:label: tool.`);
    }
  }

  removeSelected(): void {
    const id = this.selectedId();
    if (!id) return;
    this.change({ op: 'remove', ids: [id] });
    this.selectedId.set(null);
    this.status.set($localize`Removed.`);
    this.board()?.nativeElement.focus();
  }

  // ---- Pointer -------------------------------------------------------------------------------------------------

  /** A point on the board in scene units. */
  private point(event: { clientX: number; clientY: number }): { x: number; y: number } {
    const svg = this.board()?.nativeElement.querySelector('svg');
    const rect = svg?.getBoundingClientRect();
    const h = this.draft().h;
    const scaleX = rect && rect.width ? BOARD_WIDTH / rect.width : 1;
    const scaleY = rect && rect.height ? h / rect.height : 1;
    return {
      x: Math.round((event.clientX - (rect?.left ?? 0)) * scaleX),
      y: Math.round((event.clientY - (rect?.top ?? 0)) * scaleY),
    };
  }

  private itemAt(target: EventTarget | null): WhiteboardItem | null {
    const element = target instanceof Element ? target.closest('[data-item]') : null;
    const id = element?.getAttribute('data-item');
    return id ? (this.draft().items.find((i) => i.id === id) ?? null) : null;
  }

  onPointerDown(event: PointerEvent): void {
    if (event.button !== 0 || this.gone()) return;
    this.commitText();
    const { x, y } = this.point(event);
    const tool = this.tool();
    event.preventDefault();
    this.board()?.nativeElement.focus();
    switch (tool) {
      case 'select': {
        const item = this.itemAt(event.target);
        this.selectedId.set(item?.id ?? null);
        if (item) this.gesture = { kind: 'move', item, startX: x, startY: y, dx: 0, dy: 0 };
        break;
      }
      case 'eraser': {
        const item = this.itemAt(event.target);
        this.gesture = { kind: 'erase', erased: new Set(item ? [item.id] : []) };
        this.markErased();
        break;
      }
      case 'text':
      case 'note': {
        const hit = this.itemAt(event.target);
        if (hit && hit.k === tool) this.editText(hit);
        else this.startText(tool, x, y);
        return;
      }
      default:
        this.gesture = { kind: 'draw', item: this.newItem(tool, x, y), startX: x, startY: y };
        this.drawPreview();
    }
    const move = (e: PointerEvent) => this.onPointerMove(e);
    const end = (e: PointerEvent) => this.onPointerUp(e);
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', end);
    window.addEventListener('pointercancel', end);
    this.stopListening = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', end);
      window.removeEventListener('pointercancel', end);
    };
  }

  onPointerMove(event: PointerEvent): void {
    const gesture = this.gesture;
    if (!gesture) return;
    const { x, y } = this.point(event);
    if (gesture.kind === 'erase') {
      const under =
        typeof document.elementFromPoint === 'function'
          ? document.elementFromPoint(event.clientX, event.clientY)
          : event.target;
      const item = this.itemAt(under ?? null);
      if (item && !gesture.erased.has(item.id)) {
        gesture.erased.add(item.id);
        this.markErased();
      }
      return;
    }
    if (gesture.kind === 'move') {
      gesture.dx = x - gesture.startX;
      gesture.dy = y - gesture.startY;
      this.board()
        ?.nativeElement.querySelector(`[data-item="${gesture.item.id}"]`)
        ?.setAttribute('transform', `translate(${gesture.dx} ${gesture.dy})`);
      return;
    }
    const item = gesture.item;
    switch (item.k) {
      case 'pen': {
        const [lx, ly] = item.p.slice(-2) as [number, number];
        if (Math.hypot(x - lx, y - ly) >= 3) item.p.push(x, y);
        break;
      }
      case 'line':
      case 'arrow':
        item.p = [gesture.startX, gesture.startY, x, y];
        break;
      case 'rect':
      case 'ellipse':
      case 'diamond':
        Object.assign(item, {
          x: Math.min(x, gesture.startX),
          y: Math.min(y, gesture.startY),
          w: Math.abs(x - gesture.startX),
          h: Math.abs(y - gesture.startY),
        });
        break;
    }
    this.drawPreview();
  }

  onPointerUp(event: PointerEvent): void {
    const gesture = this.gesture;
    this.endGesture();
    if (!gesture) return;
    if (gesture.kind === 'erase') {
      if (gesture.erased.size) {
        this.change({ op: 'remove', ids: [...gesture.erased] });
        this.status.set(
          gesture.erased.size === 1
            ? $localize`Erased 1 item.`
            : $localize`Erased ${gesture.erased.size}:count: items.`
        );
      } else {
        this.redraw();
      }
      return;
    }
    if (gesture.kind === 'move') {
      if (gesture.dx || gesture.dy)
        this.change({ op: 'update', items: [moveItem(gesture.item, gesture.dx, gesture.dy)] });
      else this.redraw();
      return;
    }
    // A click without a drag: a dot for the pen, a default size for shapes; a line needs a drag.
    const { x, y } = this.point(event);
    const item = gesture.item;
    const dragged = Math.hypot(x - gesture.startX, y - gesture.startY) >= MIN_DRAG;
    if (item.k === 'pen' && item.p.length === 2) item.p.push(item.p[0]!, item.p[1]!);
    if ((item.k === 'line' || item.k === 'arrow') && !dragged) {
      this.redraw();
      return;
    }
    if (
      (item.k === 'rect' || item.k === 'ellipse' || item.k === 'diamond') &&
      (item.w < MIN_DRAG || item.h < MIN_DRAG)
    ) {
      Object.assign(item, { x: gesture.startX - 80, y: gesture.startY - 60, w: 160, h: 120 });
    }
    this.change({ op: 'add', items: [item] });
  }

  onDoubleClick(event: MouseEvent): void {
    const item = this.itemAt(event.target);
    if (item && (item.k === 'text' || item.k === 'note')) {
      this.selectedId.set(item.id);
      this.editText(item);
    }
  }

  private newItem(tool: WhiteboardTool, x: number, y: number): WhiteboardItem {
    const id = newWhiteboardId();
    const c = this.color();
    const s = this.size();
    switch (tool) {
      case 'pen':
        return { id, k: 'pen', c, s, p: [x, y] };
      case 'line':
      case 'arrow':
        return { id, k: tool, c, s, p: [x, y, x, y] };
      default:
        return {
          id,
          k: tool as 'rect' | 'ellipse' | 'diamond',
          c,
          s,
          f: this.fill(),
          x,
          y,
          w: 0,
          h: 0,
        };
    }
  }

  private endGesture(): void {
    this.stopListening?.();
    this.stopListening = null;
    this.gesture = null;
    this.preview?.remove();
    this.preview = null;
  }

  // ---- Text ----------------------------------------------------------------------------------------------------

  private startText(kind: 'text' | 'note', x: number, y: number): void {
    const w = kind === 'note' ? NOTE_SIZE.w : 480;
    const h = kind === 'note' ? NOTE_SIZE.h : 120;
    const scene = this.draft();
    this.textEdit.set({
      id: null,
      kind,
      x: Math.max(0, Math.min(x, BOARD_WIDTH - w)),
      y: Math.max(0, Math.min(y, scene.h - h)),
      w,
      h,
      font: kind === 'note' ? NOTE_FONT : WHITEBOARD_FONT[this.size()],
      value: '',
    });
    setTimeout(() => this.textInput()?.nativeElement.focus());
  }

  editText(item: WhiteboardItem): void {
    if (item.k !== 'text' && item.k !== 'note') return;
    const bounds = itemBounds(item);
    this.textEdit.set({
      id: item.id,
      kind: item.k,
      x: item.x,
      y: item.y,
      w: item.k === 'note' ? item.w : Math.min(BOARD_WIDTH - item.x, Math.max(bounds.w + 40, 240)),
      h: item.k === 'note' ? item.h : Math.max(bounds.h, WHITEBOARD_FONT[item.z] * 1.6),
      font: item.k === 'note' ? NOTE_FONT : WHITEBOARD_FONT[item.z],
      value: item.t,
    });
    setTimeout(() => this.textInput()?.nativeElement.focus());
  }

  updateText(value: string): void {
    this.textEdit.update((te) => (te ? { ...te, value } : te));
  }

  onTextKey(event: KeyboardEvent): void {
    const te = this.textEdit();
    if (!te) return;
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      this.textEdit.set(null);
      this.board()?.nativeElement.focus();
    } else if (
      event.key === 'Enter' &&
      (event.metaKey || event.ctrlKey || (te.kind === 'text' && !event.shiftKey))
    ) {
      event.preventDefault();
      this.commitText();
      this.board()?.nativeElement.focus();
    }
  }

  /** Keeps the text being typed: a new item, a changed one, or (emptied text) a removed one. */
  commitText(): void {
    const te = this.textEdit();
    if (!te) return;
    this.textEdit.set(null);
    const value = te.value.replace(/\s+$/, '');
    const existing = te.id ? this.draft().items.find((i) => i.id === te.id) : null;
    if (existing && (existing.k === 'text' || existing.k === 'note')) {
      if (existing.t === value) return;
      if (!value.trim() && existing.k === 'text') this.change({ op: 'remove', ids: [existing.id] });
      else this.change({ op: 'update', items: [{ ...existing, t: value }] });
      return;
    }
    if (te.id) return;
    if (te.kind === 'note') {
      this.change({
        op: 'add',
        items: [
          {
            id: newWhiteboardId(),
            k: 'note',
            c: this.noteColor(),
            x: te.x,
            y: te.y,
            w: te.w,
            h: te.h,
            t: value,
          },
        ],
      });
    } else if (value.trim()) {
      this.change({
        op: 'add',
        items: [
          {
            id: newWhiteboardId(),
            k: 'text',
            c: this.color(),
            z: this.size(),
            x: te.x,
            y: te.y,
            t: value,
          },
        ],
      });
    }
  }

  // ---- Drawing -------------------------------------------------------------------------------------------------

  private redraw(): void {
    const host = this.board()?.nativeElement;
    if (host) this.draw(host, this.draft(), this.selected());
  }

  private draw(host: HTMLElement, scene: WhiteboardScene, selected: WhiteboardItem | null): void {
    const doc = host.ownerDocument;
    const svg = renderWhiteboard(doc, scene);
    // Thin strokes are hard to hit: each gets a wide, invisible twin that carries its item's ID.
    for (const stroke of Array.from(svg.querySelectorAll('.wb-stroke'))) {
      const id = stroke.closest('[data-item]')?.getAttribute('data-item');
      if (!id) continue;
      const hit = stroke.cloneNode() as SVGElement;
      hit.setAttribute('class', 'wb-hit');
      hit.setAttribute('data-item', id);
      hit.setAttribute('stroke', 'transparent');
      hit.setAttribute('stroke-width', '28');
      hit.setAttribute('fill', 'none');
      hit.setAttribute('pointer-events', 'stroke');
      stroke.after(hit);
    }
    if (selected) {
      const b = itemBounds(selected);
      const frame = doc.createElementNS('http://www.w3.org/2000/svg', 'rect');
      frame.setAttribute('class', 'wb-selection');
      frame.setAttribute('x', String(b.x - 8));
      frame.setAttribute('y', String(b.y - 8));
      frame.setAttribute('width', String(b.w + 16));
      frame.setAttribute('height', String(b.h + 16));
      frame.setAttribute('fill', 'none');
      svg.append(frame);
    }
    host.replaceChildren(svg);
    if (this.preview) svg.append(this.preview);
  }

  private drawPreview(): void {
    const gesture = this.gesture;
    const svg = this.board()?.nativeElement.querySelector('svg');
    if (!svg || gesture?.kind !== 'draw') return;
    const item = gesture.item;
    const drawable =
      item.k === 'pen' && item.p.length === 2 ? { ...item, p: [...item.p, ...item.p] } : item;
    const element = renderWhiteboardItem(svg.ownerDocument, drawable);
    element.classList.add('wb-preview');
    this.preview?.remove();
    this.preview = element;
    svg.append(element);
  }

  private markErased(): void {
    const gesture = this.gesture;
    if (gesture?.kind !== 'erase') return;
    for (const id of gesture.erased) {
      this.board()
        ?.nativeElement.querySelectorAll(`[data-item="${id}"]`)
        .forEach((element) => element.classList.add('wb-erasing'));
    }
  }
}
