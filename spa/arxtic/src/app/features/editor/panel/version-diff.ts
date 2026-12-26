import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, input, linkedSignal } from '@angular/core';
import { parseWhiteboard, type DocDiff, type DocDiffBlock } from '@arxtic/doc-core';
import { WhiteboardDrawing } from '../whiteboard/whiteboard-drawing';

/** A run of the diff: one changed block, or several unchanged ones folded together. */
export type DiffRow =
  { kind: 'block'; block: DocDiffBlock } | { kind: 'unchanged'; blocks: DocDiffBlock[] };

/** Folds runs of unchanged, unmoved blocks, keeping one block of context on each side of a change. */
export function diffRows(diff: DocDiff, context = 1): DiffRow[] {
  const rows: DiffRow[] = [];
  const blocks = diff.blocks;
  const changed = blocks.map((b) => b.status !== 'unchanged' || b.moved);
  const near = (i: number) =>
    changed.slice(Math.max(0, i - context), i + context + 1).some(Boolean);
  let run: DocDiffBlock[] = [];
  const flush = () => {
    if (run.length > 0) rows.push({ kind: 'unchanged', blocks: run });
    run = [];
  };
  blocks.forEach((block, i) => {
    if (changed[i] || near(i)) {
      flush();
      rows.push({ kind: 'block', block });
    } else {
      run.push(block);
    }
  });
  flush();
  return rows;
}

const TYPE_LABELS: Record<string, string> = {
  paragraph: $localize`Paragraph`,
  heading: $localize`Heading`,
  bulletList: $localize`List`,
  orderedList: $localize`List`,
  taskList: $localize`Checklist`,
  blockquote: $localize`Quote`,
  codeBlock: $localize`Code`,
  horizontalRule: $localize`Divider`,
  table: $localize`Table`,
  image: $localize`Image`,
  mermaid: $localize`Diagram`,
  whiteboard: $localize`Whiteboard`,
  callout: $localize`Callout`,
  details: $localize`Collapsible section`,
  sectionEmbed: $localize`Embedded section`,
};

/** What a block of this type shows in place of its Markdown, for blocks whose Markdown is only a reference. */
const PLACEHOLDERS: Record<string, string> = {
  sectionEmbed: $localize`Embedded live section (shown from another document)`,
};

/**
 * A version diff (doc-core's `diffDocs`): blocks aligned by ID, added, removed, edited (word by word) and moved.
 * Everything is shown as text: the Markdown of each block, never HTML. Only a whiteboard is drawn.
 */
@Component({
  selector: 'app-version-diff',
  imports: [NgTemplateOutlet, WhiteboardDrawing],
  template: `
    <p class="mb-3 flex flex-wrap gap-x-3 gap-y-1 text-xs text-fg-3" data-testid="diff-summary">
      @if (diff().added + diff().removed + diff().edited + diff().moved === 0) {
        <span i18n>No changes.</span>
      } @else {
        @if (diff().added) {
          <span i18n class="text-success-fg">{{ diff().added }} added</span>
        }
        @if (diff().removed) {
          <span i18n class="text-danger-fg">{{ diff().removed }} removed</span>
        }
        @if (diff().edited) {
          <span i18n class="text-info-fg">{{ diff().edited }} edited</span>
        }
        @if (diff().moved) {
          <span i18n>{{ diff().moved }} moved</span>
        }
      }
    </p>
    <ol class="editor-diff" data-testid="version-diff">
      @for (row of rows(); track $index) {
        @if (row.kind === 'unchanged') {
          @if (expanded().has($index)) {
            @for (block of row.blocks; track block.id) {
              <li class="editor-diff-block" data-status="unchanged">
                @if (block.type === 'whiteboard') {
                  <ng-container *ngTemplateOutlet="boards; context: { $implicit: block }" />
                } @else {
                  <pre>{{ text(block) }}</pre>
                }
              </li>
            }
          } @else {
            <li>
              <button type="button" class="editor-diff-fold" (click)="expand($index)">
                {{ unchanged(row.blocks.length) }}
              </button>
            </li>
          }
        } @else {
          <li
            class="editor-diff-block"
            [attr.data-status]="row.block.status"
            [attr.data-testid]="'diff-' + row.block.status"
          >
            @if (row.block.status !== 'unchanged' || row.block.moved) {
              <span class="editor-diff-label">
                {{ label(row.block) }}
                @if (row.block.moved) {
                  &ngsp;<ng-container i18n>· moved</ng-container>
                }
              </span>
            }
            @if (row.block.type === 'whiteboard') {
              <ng-container *ngTemplateOutlet="boards; context: { $implicit: row.block }" />
            } @else if (placeholder(row.block); as shown) {
              @if (row.block.status === 'removed') {
                <pre class="editor-diff-placeholder"><del>{{ shown }}</del></pre>
              } @else if (row.block.status === 'added') {
                <pre class="editor-diff-placeholder"><ins>{{ shown }}</ins></pre>
              } @else if (row.block.status === 'edited') {
                <pre i18n class="editor-diff-placeholder">{{ shown }}, now another section</pre>
              } @else {
                <pre class="editor-diff-placeholder">{{ shown }}</pre>
              }
            } @else if (row.block.status === 'edited' && row.block.words) {
              <pre>@for (w of row.block.words; track $index) {@if (w.op === 'insert') {<ins>{{ w.text }}</ins>} @else if (w.op === 'delete') {<del>{{ w.text }}</del>} @else {<span>{{ w.text }}</span>}}</pre>
            } @else if (row.block.status === 'removed') {
              <pre><del>{{ row.block.before }}</del></pre>
            } @else if (row.block.status === 'added') {
              <pre><ins>{{ row.block.after }}</ins></pre>
            } @else {
              <pre>{{ text(row.block) }}</pre>
            }
          </li>
        }
      }
    </ol>
    <ng-template #boards let-block>
      @for (drawing of drawings(block); track $index) {
        <figure class="my-1">
          @if (drawing.when) {
            <figcaption class="text-xs text-fg-3">{{ drawing.when }}</figcaption>
          }
          <app-whiteboard-drawing [scene]="drawing.scene" />
        </figure>
      }
    </ng-template>
  `,
})
export class VersionDiffComponent {
  readonly unchanged = (n: number) =>
    n === 1 ? $localize`1 unchanged block` : $localize`${n}:count: unchanged blocks`;
  readonly diff = input.required<DocDiff>();
  readonly rows = computed(() => diffRows(this.diff()));
  /** The folded runs opened by a click; folded again for another diff. */
  readonly expanded = linkedSignal(() => {
    this.diff();
    return new Set<number>();
  });

  label(block: DocDiffBlock): string {
    const type = TYPE_LABELS[block.type] ?? $localize`:a piece of a document|:Block`;
    switch (block.status) {
      case 'added':
        return $localize`${type}:block: added`;
      case 'removed':
        return $localize`${type}:block: removed`;
      case 'edited':
        return $localize`${type}:block: edited`;
      default:
        return type;
    }
  }

  /** A whiteboard, or both of an edited one. Its Markdown is a fence around the scene's line of JSON. */
  drawings(block: DocDiffBlock) {
    const scene = (markdown = '') => parseWhiteboard(markdown.split('\n')[1]);
    if (block.status !== 'edited') return [{ when: '', scene: scene(block.after ?? block.before) }];
    return [
      { when: $localize`Before`, scene: scene(block.before) },
      { when: $localize`After`, scene: scene(block.after) },
    ];
  }

  /** The placeholder a block shows instead of its Markdown (an embed's is only its section's ID), or null. */
  placeholder(block: DocDiffBlock): string | null {
    return PLACEHOLDERS[block.type] ?? null;
  }

  /** What an unchanged block shows. */
  text(block: DocDiffBlock): string {
    return this.placeholder(block) ?? block.after ?? block.before ?? '';
  }

  expand(index: number): void {
    this.expanded.update((set) => new Set(set).add(index));
  }
}
