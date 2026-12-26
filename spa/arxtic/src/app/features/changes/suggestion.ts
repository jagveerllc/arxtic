import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { SuggestionChange } from '@arxtic/doc-core';
import type { Suggestion, SuggestionEdit } from '@/api/sections';
import { CitationListComponent } from './citation-list';
import {
  authorLabel,
  citedSources,
  conflictLabel,
  conflicts,
  isOwnSuggestion,
  reasonLabel,
} from './suggestion-text';

/** Accept or Reject was pressed: for the whole suggestion, or only its change in one block. */
export interface Decision {
  action: 'accept' | 'reject';
  blocks?: string[];
}

/** Blocks without text to show, by type. */
const typeNames = (): Record<string, string> => ({
  image: $localize`An image`,
  mermaid: $localize`A diagram`,
  whiteboard: $localize`A whiteboard`,
  table: $localize`A table`,
  horizontalRule: $localize`A divider`,
  codeBlock: $localize`A code block`,
});

/**
 * A suggested change, in the editor's Changes tab and on the review page: who suggests it and why, what it changes block
 * by block (a click goes there), warnings for flagged edits, edits that couldn't be applied, and its sources. People who
 * can edit accept or reject all of it or one block; anyone withdraws their own.
 */
@Component({
  selector: 'app-suggestion',
  standalone: true,
  imports: [CitationListComponent, RelativeTimePipe],
  host: { class: 'live-change', '[attr.data-testid]': "'change-' + suggestion().id" },
  template: `
    <div class="live-change-meta">
      <span class="truncate">{{ author() }}</span>
      <span class="shrink-0">{{ suggestion().createdAt | relativeTime }}</span>
    </div>
    @if (suggestion().summary) {
      <p class="live-change-summary">{{ suggestion().summary }}</p>
    }
    <ul class="live-change-blocks">
      @for (change of changes(); track change.block) {
        <li class="live-change-block" [attr.data-kind]="change.op" data-testid="change-block">
          <button type="button" class="live-change-target" (click)="show.emit(change.block)">
            <span class="sr-only" i18n>Show in the document:</span>
            <span class="live-change-kind">{{ kinds[change.op] }}</span>
            <span class="live-change-words">
              @for (word of change.words; track $index) {
                @switch (word.op) {
                  @case ('insert') {
                    <ins>{{ word.text }}</ins>
                  }
                  @case ('delete') {
                    <del>{{ word.text }}</del>
                  }
                  @default {
                    <span>{{ word.text }}</span>
                  }
                }
              } @empty {
                {{ types[change.type] || text.block }}
              }
            </span>
          </button>
          @if (editOf(change); as edit) {
            @if (edit.verdict === 'Flagged') {
              <div class="live-flag" data-testid="change-flagged">
                <strong i18n>Check this change.</strong>
                @for (reason of edit.reasons; track reason) {
                  <span>{{ reasonLabel(reason) }}</span>
                }
              </div>
            }
          }
          @if (canResolve() && changes().length > 1) {
            <div class="live-change-block-actions">
              <button
                type="button"
                class="btn btn-ghost btn-sm"
                [disabled]="busy()"
                (click)="decide.emit({ action: 'accept', blocks: [change.block] })"
                data-testid="accept-block"
                i18n="one part of a suggested change"
              >
                Accept this
              </button>
              <button
                type="button"
                class="btn btn-ghost btn-sm"
                [disabled]="busy()"
                (click)="decide.emit({ action: 'reject', blocks: [change.block] })"
                data-testid="reject-block"
                i18n="one part of a suggested change"
              >
                Reject this
              </button>
            </div>
          }
        </li>
      } @empty {
        @if (conflictCount() === 0) {
          <li class="live-change-gone" data-testid="change-gone">{{ nothing() }}</li>
        }
      }
    </ul>
    @if (conflictCount(); as count) {
      <div class="live-conflict" data-testid="change-conflict">
        <strong>
          @if (count === 1) {
            <ng-container i18n>1 change couldn't be applied.</ng-container>
          } @else {
            <ng-container i18n>{{ count }} changes couldn't be applied.</ng-container>
          }
        </strong>
        @for (reason of conflictReasons(); track reason) {
          <span>{{ reason }}</span>
        }
        <span i18n>Reject this suggestion, or edit by hand.</span>
      </div>
    }
    @if (suggestion().alsoShownIn; as others) {
      <p class="mt-1 text-[12px] text-fg-3" data-testid="change-also">
        @if (others === 1) {
          <ng-container i18n>1 other document shows this too, and changes with it.</ng-container>
        } @else {
          <ng-container i18n
            >{{ others }} other documents show this too, and change with it.</ng-container
          >
        }
      </p>
    }
    @if (sourcesOpen()) {
      <app-citation-list [sources]="sources()" />
    }
    <div class="live-change-actions">
      @if (suggestion().author.kind !== 'Person' || sources().length > 0) {
        <button
          type="button"
          class="link text-[12px]"
          (click)="sourcesOpen.set(!sourcesOpen())"
          [attr.aria-expanded]="sourcesOpen()"
          data-testid="toggle-citations"
        >
          @if (sourcesOpen()) {
            <ng-container i18n>Hide sources</ng-container>
          } @else {
            <ng-container i18n>Sources ({{ sources().length }})</ng-container>
          }
        </button>
      }
      @if (canResolve() || own()) {
        <span class="ml-auto flex gap-1.5">
          <button
            type="button"
            class="btn btn-secondary btn-sm"
            [disabled]="busy()"
            (click)="decide.emit({ action: 'reject' })"
            [attr.data-testid]="own() ? 'withdraw' : 'reject'"
          >
            {{ own() ? text.withdraw : text.reject }}
          </button>
          @if (canResolve()) {
            <button
              type="button"
              class="btn btn-primary btn-sm"
              [disabled]="busy()"
              (click)="decide.emit({ action: 'accept' })"
              data-testid="accept"
              i18n="a suggested change"
            >
              Accept
            </button>
          }
        </span>
      }
    </div>
  `,
})
export class SuggestionComponent {
  readonly suggestion = input.required<Suggestion>();
  /** What it changes in the blocks where it waits, in document order. */
  readonly changes = input.required<SuggestionChange[]>();
  readonly sectionTitle = input<string | null>(null);
  /** The reader: rejecting their own suggestion is withdrawing it. */
  readonly userId = input<string | null>(null);
  readonly canResolve = input(false);
  readonly busy = input(false);
  /** Its sources show from the start. */
  readonly withSources = input(false);
  /** Said when there is nothing to show of it. */
  readonly nothing = input($localize`Its text is no longer in the document.`);

  readonly decide = output<Decision>();
  /** A block to show in the document. */
  readonly show = output<string>();

  readonly author = computed(() =>
    authorLabel(this.suggestion(), this.sectionTitle(), this.userId())
  );
  readonly own = computed(() => isOwnSuggestion(this.suggestion(), this.userId()));
  readonly sources = computed(() => citedSources(this.suggestion().edits));
  /** A disagreement is only told by what both say. */
  readonly sourcesOpen = linkedSignal(
    () => this.withSources() || this.sources().some((s) => s.source.disagrees)
  );
  readonly conflictCount = computed(() => conflicts(this.suggestion()).length);
  readonly conflictReasons = computed(() => [
    ...new Set(conflicts(this.suggestion()).map((edit) => conflictLabel(edit.conflictReason))),
  ]);

  readonly reasonLabel = reasonLabel;
  readonly types = typeNames();
  readonly kinds: Record<SuggestionChange['op'], string> = {
    insert: $localize`Adds`,
    delete: $localize`Removes`,
    change: $localize`:it changes a block|:Changes`,
  };
  readonly text = {
    block: $localize`A block`,
    reject: $localize`:a suggested change:Reject`,
    withdraw: $localize`:a suggested change:Withdraw`,
  };

  editOf(change: SuggestionChange): SuggestionEdit | undefined {
    return this.suggestion().edits.find((edit) => edit.blocks.includes(change.block));
  }
}
