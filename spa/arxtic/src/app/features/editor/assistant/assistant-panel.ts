import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import type { Editor } from '@tiptap/core';
import { Assistant, TurnDetails } from '@jagveerllc/platform/assistant';
import { scrollBehavior } from '@jagveerllc/platform/ui';
import {
  MAX_PROMPT,
  MAX_SELECTION,
  type AssistantEditNote,
  type AssistantRun,
  type SectionProposal,
} from '@/features/assistant/assistant-api';
import { conflictLabel, reasonLabel } from '@/features/changes/suggestion-text';
import { findPatchableBlock } from '../changes/suggestion-blocks';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { AssistantStore, type PanelMode } from './assistant.store';
import { blocksInRange } from './selection-blocks';
import { counted } from '@/shared/utils/words';

interface ModeInfo {
  id: PanelMode;
  label: string;
  hint: string;
  placeholder: string;
  /** The request put in the box, to send as it is or change first. */
  prompt?: string;
}

const MODES: ModeInfo[] = [
  {
    id: 'ask',
    label: $localize`Ask`,
    hint: $localize`Ask about this document and its sources.`,
    placeholder: $localize`Ask a question…`,
  },
  {
    id: 'refine',
    label: $localize`Refine`,
    hint: $localize`Select text in the document, then say how to rewrite it.`,
    placeholder: $localize`Shorter, more formal, a table…`,
  },
  {
    id: 'suggest_sections',
    label: $localize`Live sections`,
    hint: $localize`Find parts of the document worth keeping current.`,
    placeholder: $localize`What should stay current?`,
    prompt: $localize`Which parts of this document should stay current?`,
  },
  {
    id: 'check',
    label: $localize`Check`,
    hint: $localize`Check the document against its sources: what they contradict, with corrections to review.`,
    placeholder: $localize`What should be checked?`,
    prompt: $localize`Check the whole document against its sources.`,
  },
];

/**
 * The editor's Assistant tab (C28): ask about the document, refine a selection, find parts worth keeping current, or
 * check the document against its sources. Everything it changes is a suggestion the person reviews, and a proposed live
 * section is made when they say so. For people who can edit the document.
 */
@Component({
  selector: 'app-assistant-panel',
  imports: [Assistant, TurnDetails],
  host: { class: 'flex h-full min-h-0 flex-col', 'data-testid': 'assistant-panel' },
  template: `
    @if (!canUse()) {
      <div class="empty-state px-6 py-10" data-testid="assistant-read-only">
        <h3 i18n class="empty-title">Assistant</h3>
        <p i18n class="empty-text">The assistant works on documents you can edit.</p>
      </div>
    } @else {
      <div class="space-y-2 border-b border-line p-3">
        <div
          class="segmented"
          role="radiogroup"
          i18n-aria-label
          aria-label="What the assistant does"
          (keydown)="onModeKey($event)"
        >
          @for (m of modes; track m.id) {
            <button
              type="button"
              role="radio"
              class="segment"
              [class.segment-active]="mode() === m"
              [attr.aria-checked]="mode() === m"
              [attr.tabindex]="mode() === m ? 0 : -1"
              (click)="choose(m)"
              [attr.data-testid]="'assistant-mode-' + m.id"
            >
              {{ m.label }}
            </button>
          }
        </div>
        <p class="text-sm text-fg-3" data-testid="assistant-hint">{{ mode().hint }}</p>
        @if (mode().id === 'refine' && selection().length > 0) {
          <p class="text-sm" data-testid="assistant-selection">
            @if (selection().length > maxSelection) {
              <ng-container i18n
                >That's {{ selection().length }} blocks; select at most
                {{ maxSelection }}.</ng-container
              >
            } @else {
              {{ selected() }}
            }
          </p>
        }
      </div>
      <app-assistant
        class="min-h-0 flex-1"
        [turns]="store.turns()"
        [maxLength]="maxPrompt"
        [(draft)]="store.draft"
        [placeholder]="mode().placeholder"
        [canAsk]="canAsk()"
        (ask)="store.send(mode().id, $event, selection())"
        (stop)="store.stop()"
        (retry)="retry($event.id)"
        (restart)="store.clear()"
      >
        <p i18n assistantIntro class="text-fg-3">
          The assistant reads only what you can read, and every change it makes waits for you to
          accept it.
        </p>
        <ng-template [appTurnDetails]="store.turns()" let-turn>
          @if (turn.run; as run) {
            @if (run.suggestionId; as id) {
              @let waiting = live.suggestion(id);
              <div class="card space-y-2 p-3" data-testid="assistant-suggestion">
                <p i18n class="font-semibold">Suggested change</p>
                @if (turn.decided && !waiting) {
                  <p data-testid="assistant-decided">
                    {{ turn.decided === 'accept' ? text.accepted : text.rejected }}
                  </p>
                } @else {
                  @if (run.edits) {
                    <p class="text-fg-3" data-testid="assistant-edits-line">{{ editsLine(run) }}</p>
                  }
                  <div class="flex flex-wrap gap-2">
                    <button
                      i18n
                      type="button"
                      class="btn btn-primary btn-sm"
                      [disabled]="!waiting || live.isResolving(id) || !editable()"
                      (click)="store.decide(turn, 'accept')"
                      data-testid="assistant-accept"
                    >
                      Accept
                    </button>
                    <button
                      i18n
                      type="button"
                      class="btn btn-secondary btn-sm"
                      [disabled]="!waiting || live.isResolving(id) || !editable()"
                      (click)="store.decide(turn, 'reject')"
                      data-testid="assistant-reject"
                    >
                      Reject
                    </button>
                    <button
                      i18n
                      type="button"
                      class="btn btn-ghost btn-sm"
                      (click)="show(run)"
                      data-testid="assistant-show"
                    >
                      Show
                    </button>
                  </div>
                }
              </div>
            } @else if (run.edits?.applied === 0) {
              <p i18n class="text-fg-3" data-testid="assistant-no-change">
                None of the suggested edits could be made.
              </p>
            }
            @if (run.edits?.notes?.length) {
              <ul class="list-disc space-y-1 pl-5 text-[13px]" data-testid="assistant-notes">
                @for (note of run.edits!.notes; track $index) {
                  <li>{{ noteText(note) }}</li>
                }
              </ul>
            }
            @for (proposal of run.proposals; track $index; let i = $index) {
              <div class="card space-y-2 p-3" data-testid="assistant-proposal">
                <p class="font-semibold">{{ proposal.title }}</p>
                <p>{{ proposal.instruction }}</p>
                <p class="text-xs text-fg-3">
                  {{ modeLabel(proposal.mode) }}{{ sourcesLine(proposal) }}
                </p>
                @for (source of proposal.sources; track $index) {
                  @if (source.url) {
                    <p
                      i18n
                      class="text-xs wrap-anywhere text-fg-3"
                      data-testid="assistant-proposal-url"
                    >
                      New web page source: {{ source.url }}
                    </p>
                  }
                }
                @if (turn.created.has(i)) {
                  <p i18n data-testid="assistant-proposal-created">Created.</p>
                } @else {
                  <button
                    i18n
                    type="button"
                    class="btn btn-secondary btn-sm"
                    [disabled]="turn.creating.has(i) || !editable()"
                    (click)="store.createSection(turn, i, proposal)"
                    data-testid="assistant-create-section"
                  >
                    Create live section
                  </button>
                }
              </div>
            }
          }
        </ng-template>
      </app-assistant>
    }
  `,
})
export class AssistantPanelComponent {
  /** Words the template chooses between. */
  readonly text = {
    accepted: $localize`Accepted.`,
    rejected: $localize`Rejected.`,
  };
  readonly selected = computed(() => {
    const n = this.selection().length;
    return n === 1 ? $localize`1 block selected` : $localize`${n}:count: blocks selected`;
  });
  protected readonly store = inject(AssistantStore);
  protected readonly live = inject(LiveSectionsStore);

  readonly documentId = input.required<string>();
  readonly editor = input.required<Editor>();
  /** The person can change the document now (Edit level, synced). */
  readonly editable = input(false);

  protected readonly modes = MODES;
  protected readonly maxPrompt = MAX_PROMPT;
  protected readonly maxSelection = MAX_SELECTION;
  protected readonly mode = computed(() => MODES.find((m) => m.id === this.store.mode())!);
  /** The patchable blocks the editor's selection touches. */
  protected readonly selection = signal<string[]>([]);

  /** Edit access (the store's document says so once it's read); Viewers and Commenters never. */
  protected readonly canUse = computed(() => {
    const access = this.live.document()?.access;
    return access ? access === 'Edit' : this.editable();
  });
  /** To refine takes a selection. The panel says so in place of the box. */
  protected readonly canAsk = computed(() => {
    const count = this.selection().length;
    return this.mode().id !== 'refine' || (count > 0 && count <= MAX_SELECTION);
  });

  constructor() {
    effect(() => {
      const documentId = this.documentId();
      untracked(() => {
        this.store.attach(documentId);
        this.store.shown();
      });
    });
    // The selection, as the editor changes it.
    effect((onCleanup) => {
      const editor = this.editor();
      const update = () => {
        if (editor.isDestroyed) return;
        const { from, to } = editor.state.selection;
        this.selection.set(blocksInRange(editor.state.doc, from, to));
      };
      untracked(update);
      editor.on('selectionUpdate', update);
      editor.on('update', update);
      onCleanup(() => {
        editor.off('selectionUpdate', update);
        editor.off('update', update);
      });
    });
  }

  /** Another thing to do, with its request in the box unless the person has written one. */
  protected choose(mode: ModeInfo): void {
    this.store.mode.set(mode.id);
    const draft = this.store.draft();
    if (!draft.trim() || MODES.some((m) => m.prompt === draft))
      this.store.draft.set(mode.prompt ?? '');
  }

  protected onModeKey(event: KeyboardEvent): void {
    const step = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[event.key];
    if (!step) return;
    event.preventDefault();
    const index = MODES.indexOf(this.mode()) + step;
    this.choose(MODES[(index + MODES.length) % MODES.length]!);
    const group = event.currentTarget as HTMLElement;
    setTimeout(() => group.querySelector<HTMLElement>('[aria-checked="true"]')?.focus());
  }

  protected retry(id: string | number): void {
    const turn = this.store.turns().find((t) => t.id === id);
    if (turn) this.store.retry(turn, this.selection());
  }

  /** Brings the suggestion's first block (or the selection it was about) into view. */
  protected show(run: AssistantRun): void {
    const listed = this.live.suggestion(run.suggestionId);
    const block = listed?.blocks?.[0] ?? listed?.edits[0]?.block ?? run.edits?.notes[0]?.block;
    const editor = this.editor();
    const found = block ? findPatchableBlock(editor.state.doc, block) : null;
    if (!found) return;
    editor.commands.setTextSelection(Math.min(found.pos + 1, editor.state.doc.content.size));
    const element = editor.view.nodeDOM(found.pos);
    if (element instanceof Element)
      element.scrollIntoView?.({ block: 'center', behavior: scrollBehavior() });
  }

  protected editsLine({ edits }: AssistantRun): string {
    if (!edits) return '';
    return edits.applied === edits.proposed
      ? $localize`${counted.changes(edits.applied)}:changes:, waiting for you in the document.`
      : $localize`${edits.applied}:applied: of ${edits.proposed}:proposed: changes made; the rest are listed below.`;
  }

  protected noteText(note: AssistantEditNote): string {
    return note.outcome === 'flagged'
      ? $localize`Check this change: ${reasonLabel(note.reason)}:reason:`
      : $localize`An edit wasn't made: ${NOTE_REASONS[note.reason] ?? conflictLabel(note.reason)}:reason:`;
  }

  protected modeLabel(mode: SectionProposal['mode']): string {
    return mode === 'AddItems'
      ? $localize`Add new items`
      : mode === 'Watch'
        ? $localize`Watch`
        : $localize`Keep current`;
  }

  protected sourcesLine(proposal: SectionProposal): string {
    const count = proposal.sources.length;
    return count ? ` · ${counted.sources(count)}` : '';
  }
}

/** Why the validator left an edit out, in words (C8, C25.5). */
const NOTE_REASONS: Record<string, string> = {
  OutsideScope: $localize`it was outside the selection or the part asked about.`,
  SectionNode: $localize`it would have replaced a live section itself.`,
  UnknownBlock: $localize`it named a block that isn’t in the document.`,
  EmptyMarkdown: $localize`it had no text.`,
  DuplicateBlock: $localize`it changed a block another edit already changed.`,
  TooManyEdits: $localize`there were too many edits.`,
};
