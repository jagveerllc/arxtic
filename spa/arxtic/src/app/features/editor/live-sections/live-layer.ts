import {
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute } from '@angular/router';
import type { Editor } from '@tiptap/core';
import { isChangeOrigin } from '@tiptap/extension-collaboration';
import type { Transaction } from '@tiptap/pm/state';
import { isUuid } from '@arxtic/doc-core';
import type { DocumentDetail } from '@/api/documents';
import { isOwnSuggestion } from '@/features/changes/suggestion-text';
import { SuggestionCardComponent, type CardPlacement } from '../changes/suggestion-card';
import { findPatchableBlock, patchableIds, suggestionIn } from '../changes/suggestion-blocks';
import { KeepCurrentDialogComponent } from './keep-current-dialog';
import { LiveSectionsStore } from './live-sections.store';
import { SectionSettingsComponent } from './section-settings';

/** The text a card is about. */
interface CardTarget {
  suggestionId: string;
  blockId: string;
  placement: CardPlacement;
}

const SHOW_DELAY_MS = 120;
const HIDE_DELAY_MS = 220;
const CARD_HEIGHT = 280;
const CARD_WIDTH = 352;
const SUGGESTION_SELECTOR =
  'ins[data-suggestion-id], del[data-suggestion-id], [data-suggestion-op]';

/** Where a card goes for text at `rect`: below it, or above when there isn't room. */
export function cardPlacement(
  rect: { top: number; bottom: number; left: number },
  viewport = { width: window.innerWidth, height: window.innerHeight }
): CardPlacement {
  const left = Math.max(
    8,
    Math.min(rect.left, viewport.width - Math.min(CARD_WIDTH, viewport.width - 16) - 8)
  );
  return rect.bottom + 6 + CARD_HEIGHT > viewport.height && rect.top > CARD_HEIGHT
    ? { top: null, bottom: viewport.height - rect.top + 6, left }
    : { top: rect.bottom + 6, bottom: null, left };
}

/**
 * The live section UI that sits beside the editor rather than in it: it connects the page's
 * {@link LiveSectionsStore} to the editor, and shows "Keep this current", a section's settings and the card over a
 * suggested change (on hover, or with the caret in it). A notification's link (`?section=`) brings its section into
 * view. The editor page renders one.
 */
@Component({
  selector: 'app-live-layer',
  standalone: true,
  imports: [KeepCurrentDialogComponent, SectionSettingsComponent, SuggestionCardComponent],
  // The card sits over the text it's about: when the page moves under it, it goes.
  host: { '(window:resize)': 'card.set(null)', '(window:scroll)': 'card.set(null)' },
  template: `
    @if (store.draft(); as draft) {
      <app-keep-current-dialog [draft]="draft" />
    }
    @if (store.settings(); as request) {
      <app-section-settings [request]="request" />
    }
    @if (cardShown() && card(); as target) {
      <app-suggestion-card
        [suggestion]="cardSuggestion()"
        [edit]="cardEdit()"
        [sectionTitle]="cardSectionTitle()"
        [blockCount]="cardBlockCount()"
        [canResolve]="store.canControl()"
        [own]="ownCard()"
        [busy]="store.isResolving(target.suggestionId)"
        [failed]="store.suggestionsState() === 'error'"
        [placement]="target.placement"
        (accept)="resolve('accept')"
        (reject)="resolve('reject')"
        (review)="review()"
        (entered)="keepCard()"
        (left)="hideSoon()"
        (closed)="card.set(null)"
      />
    }
  `,
})
export class LiveLayerComponent {
  readonly store = inject(LiveSectionsStore);
  private readonly route = inject(ActivatedRoute, { optional: true });

  readonly editor = input.required<Editor>();
  readonly document = input.required<DocumentDetail>();
  /** The page opens its Changes panel. */
  readonly openChanges = output<void>();

  readonly card = signal<CardTarget | null>(null);
  private showTimer: ReturnType<typeof setTimeout> | null = null;
  private hideTimer: ReturnType<typeof setTimeout> | null = null;
  /** The pointer is over the suggestion or its card. */
  private hovering = false;
  private readonly wantedSection = signal<string | null>(null);

  readonly cardSuggestion = computed(() => this.store.suggestion(this.card()?.suggestionId));
  /** The card's suggestion is the reader's own (suggesting mode): they withdraw it rather than reject it. */
  readonly ownCard = computed(() => {
    const suggestion = this.cardSuggestion();
    return !!suggestion && isOwnSuggestion(suggestion, this.store.userId());
  });
  readonly cardSectionTitle = computed(() => {
    const id = this.cardSuggestion()?.sectionId;
    return id ? (this.store.section(id)?.title ?? null) : null;
  });
  /** The card's suggestion's own blocks: recorded for it, and still holding it (`LiveSectionsStore.blocksOf`). */
  private readonly cardBlocks = computed(() => {
    const suggestion = this.cardSuggestion();
    return suggestion ? this.store.blocksOf(suggestion) : [];
  });
  readonly cardBlockCount = computed(() => this.cardBlocks().length || 1);
  /**
   * A card shows while its suggestion loads, then only over one of its own blocks: marks under a suggestion's ID
   * elsewhere, or under one that isn't waiting, get none.
   */
  readonly cardShown = computed(() => {
    const target = this.card();
    if (!target) return false;
    if (!this.cardSuggestion()) return this.store.suggestionsState() !== 'ready';
    return this.cardBlocks().includes(target.blockId);
  });
  readonly cardEdit = computed(() => {
    const block = this.card()?.blockId;
    return this.cardSuggestion()?.edits.find((e) => !!block && e.blocks.includes(block)) ?? null;
  });

  constructor() {
    effect((onCleanup) => {
      const editor = this.editor();
      untracked(() => {
        this.store.attach(editor, this.document());
        const stop = this.listen(editor);
        onCleanup(() => {
          stop();
          this.store.close();
          this.card.set(null);
        });
      });
    });
    effect(() => {
      const document = this.document();
      untracked(() => this.store.setDocument(document));
    });
    this.store.changesRequested.pipe(takeUntilDestroyed()).subscribe(() => {
      this.card.set(null);
      this.openChanges.emit();
    });
    this.route?.queryParamMap.pipe(takeUntilDestroyed()).subscribe((params) => {
      const id = params.get('section');
      this.wantedSection.set(isUuid(id) ? id : null);
    });
    // Brought into view once its node and settings are there.
    effect(() => {
      const wanted = this.wantedSection();
      if (!wanted || !this.store.sectionIds().includes(wanted) || !this.store.section(wanted))
        return;
      untracked(() => {
        this.wantedSection.set(null);
        this.store.reveal(wanted);
      });
    });
    // A card for a suggestion that's gone (accepted, rejected, superseded) closes.
    effect(() => {
      const listed = this.store.docSuggestions();
      untracked(() => {
        const target = this.card();
        if (target && !listed.some((s) => s.id === target.suggestionId)) this.card.set(null);
      });
    });
    inject(DestroyRef).onDestroy(() => {
      for (const timer of [this.showTimer, this.hideTimer]) if (timer) clearTimeout(timer);
    });
  }

  private listen(editor: Editor): () => void {
    const dom = editor.view.dom as HTMLElement;
    const over = (event: MouseEvent) => {
      const element = (event.target as Element | null)?.closest?.(SUGGESTION_SELECTOR);
      if (!element || !dom.contains(element) || !this.store.showsSuggestions()) return;
      const target = this.targetOf(editor, element, element.getBoundingClientRect());
      if (!target) return;
      this.keepCard();
      if (
        this.card()?.suggestionId === target.suggestionId &&
        this.card()?.blockId === target.blockId
      )
        return;
      if (this.showTimer) clearTimeout(this.showTimer);
      this.showTimer = setTimeout(() => this.show(target), SHOW_DELAY_MS);
    };
    const out = (event: MouseEvent) => {
      const from = (event.target as Element | null)?.closest?.(SUGGESTION_SELECTOR);
      const to = (event.relatedTarget as Element | null)?.closest?.(SUGGESTION_SELECTOR);
      if (from && from !== to) {
        if (this.showTimer) clearTimeout(this.showTimer);
        this.showTimer = null;
        this.hideSoon();
      }
    };
    // With the caret in a suggestion (keyboard, touch), its card shows too: only when the reader moved it, not when
    // a remote change (a run, someone typing) moved it along.
    const caret = ({ transaction }: { transaction: Transaction }) => {
      if (!this.store.showsSuggestions() || isChangeOrigin(transaction)) return;
      const { selection } = editor.state;
      if (!selection.empty || !editor.isFocused) return;
      const target = this.caretTarget(editor);
      if (target) this.show(target);
      else if (this.card() && !this.hovering) this.card.set(null);
    };
    dom.addEventListener('mouseover', over);
    dom.addEventListener('mouseout', out);
    editor.on('selectionUpdate', caret);
    return () => {
      dom.removeEventListener('mouseover', over);
      dom.removeEventListener('mouseout', out);
      editor.off('selectionUpdate', caret);
    };
  }

  /** The suggestion and patchable block behind a hovered element. */
  private targetOf(editor: Editor, element: Element, rect: DOMRect): CardTarget | null {
    const ids = patchableIds(editor.state.doc);
    let block: Element | null = element.closest('[data-id]');
    while (block && !ids.has(block.getAttribute('data-id') ?? ''))
      block = block.parentElement?.closest('[data-id]') ?? null;
    const blockId = block?.getAttribute('data-id');
    if (!blockId) return null;
    let suggestionId = element.getAttribute('data-suggestion-id');
    if (!isUuid(suggestionId)) {
      // Angular node views (callouts, diagrams, images) mark a block suggestion with its op only.
      const found = findPatchableBlock(editor.state.doc, blockId);
      suggestionId = found ? suggestionIn(found.node) : null;
    }
    return isUuid(suggestionId) ? { suggestionId, blockId, placement: cardPlacement(rect) } : null;
  }

  private caretTarget(editor: Editor): CardTarget | null {
    const { $from } = editor.state.selection;
    const mark = $from
      .marks()
      .find(
        (m) =>
          (m.type.name === 'suggestionInsert' || m.type.name === 'suggestionDelete') &&
          isUuid(m.attrs['suggestionId'])
      );
    if (!mark) return null;
    let blockId: string | null = null;
    for (let depth = $from.depth; depth >= 1; depth--) {
      const parent = $from.node(depth - 1).type.name;
      if (parent === 'doc' || parent === 'liveSection') {
        const id = $from.node(depth).attrs['id'];
        blockId = typeof id === 'string' ? id : null;
        break;
      }
    }
    if (!blockId) return null;
    const coords = editor.view.coordsAtPos($from.pos);
    return { suggestionId: mark.attrs['suggestionId'], blockId, placement: cardPlacement(coords) };
  }

  private show(target: CardTarget): void {
    this.showTimer = null;
    this.card.set(target);
    this.store.ensureSuggestions();
  }

  keepCard(): void {
    this.hovering = true;
    if (this.hideTimer) clearTimeout(this.hideTimer);
    this.hideTimer = null;
  }

  hideSoon(): void {
    this.hovering = false;
    if (this.hideTimer) clearTimeout(this.hideTimer);
    this.hideTimer = setTimeout(() => {
      this.hideTimer = null;
      if (!this.hovering) this.card.set(null);
    }, HIDE_DELAY_MS);
  }

  /** Accepts or rejects what the card is about: the block under it when the suggestion has several. */
  async resolve(action: 'accept' | 'reject'): Promise<void> {
    const target = this.card();
    const suggestion = this.cardSuggestion();
    if (!target || !suggestion || !(this.store.canControl() || this.ownCard())) return;
    const blocks = this.cardBlockCount() > 1 ? [target.blockId] : undefined;
    if (await this.store.resolve(suggestion, action, blocks)) this.card.set(null);
  }

  review(): void {
    const sectionId = this.cardSuggestion()?.sectionId ?? null;
    this.card.set(null);
    this.store.showChanges(sectionId);
  }
}
