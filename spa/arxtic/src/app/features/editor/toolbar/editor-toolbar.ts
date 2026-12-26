import {
  Component,
  DestroyRef,
  ElementRef,
  afterRenderEffect,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import type { Editor } from '@tiptap/core';
import type { CalloutTone } from '@arxtic/doc-core';
import { CODE_LANGUAGES } from '../extensions/code-highlight';
import { DEFAULT_MERMAID_SOURCE } from '../extensions/slash-command';
import { EditorIconComponent, type IconName } from '../icons';
import {
  canKeepCurrent,
  keepCaretCurrent,
  keepSelectionCurrent,
} from '../live-sections/keep-current';
import { MenuKeysDirective } from '@jagveerllc/platform/ui';
import { RovingToolbar } from './roving-toolbar';

/** A signal that changes on every editor transaction, for state read from the editor (active marks, undo). */
export function editorTick(editor: () => Editor | null, destroyRef: DestroyRef) {
  const tick = signal(0);
  let current: Editor | null = null;
  const bump = () => tick.update((n) => n + 1);
  effect(() => {
    const next = editor();
    if (current === next) return;
    current?.off('transaction', bump);
    current = next;
    current?.on('transaction', bump);
    bump();
  });
  destroyRef.onDestroy(() => current?.off('transaction', bump));
  return tick.asReadonly();
}

type BlockType = 'paragraph' | 'h1' | 'h2' | 'h3' | 'other';

interface MarkButton {
  key: 'bold' | 'italic' | 'underline' | 'strike' | 'code' | 'highlight';
  label: string;
  glyph: string;
  shortcut: string;
}

const MARKS: MarkButton[] = [
  { key: 'bold', label: $localize`Bold`, glyph: 'B', shortcut: 'Mod+B' },
  { key: 'italic', label: $localize`Italic`, glyph: 'I', shortcut: 'Mod+I' },
  { key: 'underline', label: $localize`Underline`, glyph: 'U', shortcut: 'Mod+U' },
  { key: 'strike', label: $localize`Strikethrough`, glyph: 'S', shortcut: 'Mod+Shift+S' },
  { key: 'code', label: $localize`Inline code`, glyph: '‹›', shortcut: 'Mod+E' },
  { key: 'highlight', label: $localize`Highlight`, glyph: 'H', shortcut: 'Mod+Shift+H' },
];

interface TableAction {
  label: string;
  run: (editor: Editor) => boolean;
  can: (editor: Editor) => boolean;
  danger?: boolean;
}

const TABLE_ACTIONS: TableAction[] = [
  {
    label: $localize`Add row above`,
    run: (e) => e.chain().focus().addRowBefore().run(),
    can: (e) => e.can().addRowBefore(),
  },
  {
    label: $localize`Add row below`,
    run: (e) => e.chain().focus().addRowAfter().run(),
    can: (e) => e.can().addRowAfter(),
  },
  {
    label: $localize`Add column before`,
    run: (e) => e.chain().focus().addColumnBefore().run(),
    can: (e) => e.can().addColumnBefore(),
  },
  {
    label: $localize`Add column after`,
    run: (e) => e.chain().focus().addColumnAfter().run(),
    can: (e) => e.can().addColumnAfter(),
  },
  {
    label: $localize`Merge cells`,
    run: (e) => e.chain().focus().mergeCells().run(),
    can: (e) => e.can().mergeCells(),
  },
  {
    label: $localize`Split cell`,
    run: (e) => e.chain().focus().splitCell().run(),
    can: (e) => e.can().splitCell(),
  },
  {
    label: $localize`Header row on or off`,
    run: (e) => e.chain().focus().toggleHeaderRow().run(),
    can: (e) => e.can().toggleHeaderRow(),
  },
  {
    label: $localize`Delete row`,
    run: (e) => e.chain().focus().deleteRow().run(),
    can: (e) => e.can().deleteRow(),
    danger: true,
  },
  {
    label: $localize`Delete column`,
    run: (e) => e.chain().focus().deleteColumn().run(),
    can: (e) => e.can().deleteColumn(),
    danger: true,
  },
  {
    label: $localize`Delete table`,
    run: (e) => e.chain().focus().deleteTable().run(),
    can: (e) => e.can().deleteTable(),
    danger: true,
  },
];

/**
 * The formatting toolbar above the document: one Tab stop, arrow keys between controls (Alt+F10 from the
 * document focuses it). Scrolls sideways on narrow screens. Shown to editors only.
 */
@Component({
  selector: 'app-editor-toolbar',
  standalone: true,
  imports: [EditorIconComponent, MenuKeysDirective],
  host: { class: 'editor-toolbar-wrap' },
  template: `
    <div
      #bar
      class="editor-toolbar"
      role="toolbar"
      i18n-aria-label
      aria-label="Formatting"
      aria-orientation="horizontal"
      (keydown)="roving.onKeydown($event)"
      (focusin)="roving.onFocusin($event)"
      data-testid="editor-toolbar"
    >
      <button
        type="button"
        class="tb-btn"
        data-toolbar-item
        i18n-aria-label
        aria-label="Undo"
        i18n-title
        title="Undo (Mod+Z)"
        [disabled]="!state().canUndo"
        (click)="run((e) => e.chain().focus().undo().run())"
      >
        <app-editor-icon name="undo" />
      </button>
      <button
        type="button"
        class="tb-btn"
        data-toolbar-item
        i18n-aria-label
        aria-label="Redo"
        i18n-title
        title="Redo (Mod+Shift+Z)"
        [disabled]="!state().canRedo"
        (click)="run((e) => e.chain().focus().redo().run())"
      >
        <app-editor-icon name="redo" />
      </button>
      <span class="tb-sep" aria-hidden="true"></span>
      <label i18n class="sr-only" for="editor-block-type">Text style</label>
      <select
        id="editor-block-type"
        class="tb-select"
        data-toolbar-item
        [value]="state().block"
        (change)="setBlock($any($event.target).value)"
        data-testid="block-type"
      >
        <option i18n value="paragraph">Text</option>
        <option i18n value="h1">Heading 1</option>
        <option i18n value="h2">Heading 2</option>
        <option i18n value="h3">Heading 3</option>
        @if (state().block === 'other') {
          <option value="other" disabled>—</option>
        }
      </select>
      <span class="tb-sep" aria-hidden="true"></span>
      @for (mark of marks; track mark.key) {
        <button
          type="button"
          class="tb-btn tb-mark"
          [class]="'tb-mark-' + mark.key"
          data-toolbar-item
          [attr.aria-label]="mark.label"
          [attr.aria-pressed]="state().marks[mark.key]"
          [title]="mark.label + ' (' + mark.shortcut + ')'"
          (click)="toggleMark(mark.key)"
          [attr.data-testid]="'mark-' + mark.key"
        >
          {{ mark.glyph }}
        </button>
      }
      <button
        type="button"
        class="tb-btn"
        data-toolbar-item
        i18n-aria-label
        aria-label="Link"
        i18n-title
        title="Link (Mod+K)"
        [attr.aria-pressed]="state().link"
        (click)="openLink.emit()"
        data-testid="toolbar-link"
      >
        <app-editor-icon name="link" />
      </button>
      <span class="tb-sep" aria-hidden="true"></span>
      @for (item of blocks; track item.key) {
        <button
          type="button"
          class="tb-btn"
          data-toolbar-item
          [attr.aria-label]="item.label"
          [attr.aria-pressed]="item.pressed ? state().active[item.key] : null"
          [title]="item.label"
          (click)="item.run(editor())"
          [attr.data-testid]="'block-' + item.key"
        >
          <app-editor-icon [name]="item.icon" />
        </button>
      }
      <span class="tb-sep" aria-hidden="true"></span>
      <button
        type="button"
        class="tb-btn"
        data-toolbar-item
        i18n-aria-label
        aria-label="Insert table"
        i18n-title
        title="Table"
        (click)="insertTable()"
        data-testid="insert-table"
      >
        <app-editor-icon name="table" />
      </button>
      @if (images()) {
        <button
          type="button"
          class="tb-btn"
          data-toolbar-item
          i18n-aria-label
          aria-label="Insert image"
          i18n-title
          title="Image"
          (click)="pickImage.emit()"
          data-testid="insert-image"
        >
          <app-editor-icon name="image" />
        </button>
      }
      <button
        type="button"
        class="tb-btn"
        data-toolbar-item
        i18n-aria-label
        aria-label="Insert diagram"
        i18n-title
        title="Diagram (Mermaid)"
        (click)="insertDiagram()"
      >
        <app-editor-icon name="diagram" />
      </button>
      @if (state().canKeepCurrent) {
        <span class="tb-sep" aria-hidden="true"></span>
        <button
          i18n
          type="button"
          class="tb-btn tb-text live-keep-current"
          data-toolbar-item
          i18n-title
          title="Keep the selection, or a new section here, current from its sources"
          (click)="keepCurrent()"
          data-testid="toolbar-live"
        >
          Live section
        </button>
      }
      @if (state().inTable) {
        <span class="tb-sep" aria-hidden="true"></span>
        <div class="relative">
          <button
            #tableButton
            type="button"
            class="tb-btn tb-text"
            data-toolbar-item
            aria-haspopup="menu"
            [attr.aria-expanded]="tableMenuOpen()"
            (click)="tableMenuOpen.set(!tableMenuOpen())"
            data-testid="table-menu"
          >
            <ng-container i18n>Table</ng-container>
            <app-editor-icon name="down" />
          </button>
          @if (tableMenuOpen()) {
            <div
              class="menu right-0 top-full mt-1"
              role="menu"
              i18n-aria-label
              aria-label="Table"
              [appMenuKeys]="tableButton"
              (closeMenu)="tableMenuOpen.set(false)"
            >
              @for (action of tableActions; track action.label) {
                <button
                  type="button"
                  role="menuitem"
                  class="menu-item"
                  [class.text-danger-fg]="action.danger"
                  [disabled]="!action.can(editor())"
                  (click)="tableAction(action)"
                >
                  {{ action.label }}
                </button>
              }
            </div>
          }
        </div>
      }
      @if (state().inCode) {
        <span class="tb-sep" aria-hidden="true"></span>
        <label i18n class="sr-only" for="editor-code-language">Code language</label>
        <select
          id="editor-code-language"
          class="tb-select"
          data-toolbar-item
          [value]="state().language"
          (change)="setLanguage($any($event.target).value)"
        >
          <option i18n value="">Plain text</option>
          @for (language of languages; track language) {
            <option [value]="language">{{ language }}</option>
          }
          @if (state().language && !languages.includes($any(state().language))) {
            <option [value]="state().language">{{ state().language }}</option>
          }
        </select>
      }
    </div>
  `,
})
export class EditorToolbarComponent {
  readonly editor = input.required<Editor>();
  /** The person can upload images. */
  readonly images = input(true);
  readonly pickImage = output<void>();
  readonly openLink = output<void>();

  private readonly bar = viewChild.required<ElementRef<HTMLElement>>('bar');
  readonly roving = new RovingToolbar(() => this.bar()?.nativeElement);
  private readonly tick = editorTick(() => this.editor(), inject(DestroyRef));

  readonly marks = MARKS;
  readonly tableActions = TABLE_ACTIONS;
  readonly languages: readonly string[] = CODE_LANGUAGES;
  readonly tableMenuOpen = signal(false);

  readonly blocks: {
    key: string;
    label: string;
    icon: IconName;
    pressed: boolean;
    run: (e: Editor) => void;
  }[] = [
    {
      key: 'bulletList',
      label: $localize`Bulleted list`,
      icon: 'bulletList',
      pressed: true,
      run: (e) => e.chain().focus().toggleBulletList().run(),
    },
    {
      key: 'orderedList',
      label: $localize`Numbered list`,
      icon: 'orderedList',
      pressed: true,
      run: (e) => e.chain().focus().toggleOrderedList().run(),
    },
    {
      key: 'taskList',
      label: $localize`Checklist`,
      icon: 'taskList',
      pressed: true,
      run: (e) => e.chain().focus().toggleTaskList().run(),
    },
    {
      key: 'blockquote',
      label: $localize`Quote`,
      icon: 'quote',
      pressed: true,
      run: (e) => e.chain().focus().toggleBlockquote().run(),
    },
    {
      key: 'codeBlock',
      label: $localize`Code block`,
      icon: 'codeBlock',
      pressed: true,
      run: (e) => e.chain().focus().toggleCodeBlock().run(),
    },
    {
      key: 'callout',
      label: $localize`Callout`,
      icon: 'callout',
      pressed: true,
      run: (e) => this.toggleCallout(e),
    },
    {
      key: 'details',
      label: $localize`Collapsible section`,
      icon: 'details',
      pressed: true,
      run: (e) => this.toggleDetails(e),
    },
    {
      key: 'horizontalRule',
      label: $localize`Divider`,
      icon: 'divider',
      pressed: false,
      run: (e) => e.chain().focus().setHorizontalRule().run(),
    },
  ];

  readonly state = computed(() => {
    this.tick();
    const e = this.editor();
    const active: Record<string, boolean> = {};
    for (const b of this.blocks) active[b.key] = e.isActive(b.key);
    let block: BlockType = 'other';
    if (e.isActive('paragraph')) block = 'paragraph';
    for (const level of [1, 2, 3] as const)
      if (e.isActive('heading', { level })) block = `h${level}`;
    const language = e.isActive('codeBlock')
      ? ((e.getAttributes('codeBlock')['language'] as string | null) ?? '')
      : '';
    return {
      canUndo: e.can().undo(),
      canRedo: e.can().redo(),
      block,
      marks: Object.fromEntries(MARKS.map((m) => [m.key, e.isActive(m.key)])) as Record<
        MarkButton['key'],
        boolean
      >,
      link: e.isActive('link'),
      active,
      inTable: e.isActive('table'),
      inCode: e.isActive('codeBlock'),
      language,
      canKeepCurrent: canKeepCurrent(e),
    };
  });

  constructor() {
    afterRenderEffect(() => {
      this.state();
      this.roving.normalize();
    });
    effect(() => {
      // The table menu closes when the selection leaves the table.
      if (!this.state().inTable) this.tableMenuOpen.set(false);
    });
  }

  /** Alt+F10 from the document. */
  focus(): void {
    this.roving.focusFirst();
  }

  run(command: (e: Editor) => boolean): void {
    command(this.editor());
  }

  toggleMark(mark: MarkButton['key']): void {
    const chain = this.editor().chain().focus();
    const commands = {
      bold: () => chain.toggleBold(),
      italic: () => chain.toggleItalic(),
      underline: () => chain.toggleUnderline(),
      strike: () => chain.toggleStrike(),
      code: () => chain.toggleCode(),
      highlight: () => chain.toggleHighlight(),
    };
    commands[mark]().run();
  }

  setBlock(value: string): void {
    const chain = this.editor().chain().focus();
    if (value === 'paragraph') {
      chain.setParagraph().run();
    } else if (value === 'h1' || value === 'h2' || value === 'h3') {
      chain.setHeading({ level: Number(value.slice(1)) as 1 | 2 | 3 }).run();
    }
  }

  setLanguage(language: string): void {
    this.editor()
      .chain()
      .focus()
      .updateAttributes('codeBlock', { language: language || null })
      .run();
  }

  keepCurrent(): void {
    const editor = this.editor();
    if (!keepSelectionCurrent(editor)) keepCaretCurrent(editor);
  }

  insertTable(): void {
    this.editor().chain().focus().insertTable({ rows: 3, cols: 3, withHeaderRow: true }).run();
  }

  insertDiagram(): void {
    this.editor()
      .chain()
      .focus()
      .insertContent({ type: 'mermaid', attrs: { source: DEFAULT_MERMAID_SOURCE } })
      .run();
  }

  tableAction(action: TableAction): void {
    this.tableMenuOpen.set(false);
    action.run(this.editor());
  }

  private toggleCallout(e: Editor): void {
    if (e.isActive('callout')) {
      e.chain().focus().lift('callout').run();
      return;
    }
    const tone: CalloutTone = 'info';
    if (!e.chain().focus().wrapIn('callout', { tone }).run()) {
      e.chain()
        .focus()
        .insertContent({ type: 'callout', attrs: { tone }, content: [{ type: 'paragraph' }] })
        .run();
    }
  }

  private toggleDetails(e: Editor): void {
    if (e.isActive('details')) {
      e.chain().focus().unsetDetails().run();
    } else {
      e.chain().focus().setDetails().run();
    }
  }
}
