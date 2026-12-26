import { Component, ElementRef, afterRenderEffect, computed, inject, input } from '@angular/core';
import type { Editor } from '@tiptap/core';
import { suggestionChanges, type SuggestionChange } from '@arxtic/doc-core';
import { scrollBehavior } from '@jagveerllc/platform/ui';
import type { Suggestion } from '@/api/sections';
import { RejectReasonsComponent } from '@/features/changes/reject-reasons';
import { SuggestionComponent } from '@/features/changes/suggestion';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { findPatchableBlock } from './suggestion-blocks';

interface ChangeGroup {
  /** Null: suggestions outside any of the document's live sections. */
  sectionId: string | null;
  title: string;
  suggestions: Suggestion[];
}

/**
 * The Changes tab: the document's waiting suggestions, grouped by live section. People who can edit accept or reject
 * one, one block of it, or a whole section's at once, and withdraw their own (suggesting mode, C20). Viewers read the
 * accepted document, so they get no suggestions here.
 */
@Component({
  selector: 'app-changes-panel',
  standalone: true,
  imports: [RejectReasonsComponent, SuggestionComponent],
  template: `
    @if (store?.rejected(); as rejected) {
      <div class="live-change-rejected" data-testid="change-rejected">
        <p i18n class="truncate">Rejected: {{ rejected.summary }}</p>
        <app-reject-reasons (choose)="store!.explainReject($event)" />
      </div>
    }
    @if (!store) {
      <div class="empty-state px-6 py-10">
        <h3 i18n class="empty-title">Changes</h3>
        <p i18n class="empty-text">
          Suggested changes from live sections, grouped by section, show up here.
        </p>
      </div>
    } @else if (!store.showsSuggestions()) {
      <div class="empty-state px-6 py-10" data-testid="changes-viewer">
        <h3 i18n class="empty-title">You're reading the accepted version</h3>
        <p i18n class="empty-text">
          Suggested changes wait for members who can edit. You see them once they're accepted.
        </p>
      </div>
    } @else if (store.suggestionsState() === 'loading' && groups().length === 0) {
      <div class="space-y-3 p-4" aria-busy="true">
        <div class="skeleton h-4 w-40"></div>
        <div class="skeleton h-16 w-full"></div>
        <div class="skeleton h-16 w-full"></div>
      </div>
    } @else if (store.suggestionsState() === 'error' && groups().length === 0) {
      <div class="empty-state px-6 py-10" data-testid="changes-error">
        <h3 i18n class="empty-title">The changes couldn't be loaded</h3>
        <p i18n class="empty-text">Check your connection and try again.</p>
        <button
          i18n
          type="button"
          class="btn btn-secondary btn-sm mt-4"
          (click)="store.loadSuggestions()"
        >
          Try again
        </button>
      </div>
    } @else if (groups().length === 0) {
      <div class="empty-state px-6 py-10" data-testid="changes-empty">
        <h3 i18n class="empty-title">Nothing waiting</h3>
        <p i18n class="empty-text">
          Changes that live sections and people suggest show up here for review.
        </p>
      </div>
    } @else {
      <div class="live-changes" data-testid="changes">
        @for (group of groups(); track group.sectionId ?? '') {
          <section
            class="live-change-group"
            [class.is-focused]="store.changesFocus() === group.sectionId"
            [attr.data-section]="group.sectionId"
            [attr.aria-label]="group.title"
            data-testid="change-group"
          >
            <header class="live-change-group-head">
              <h3 class="truncate">{{ group.title }}</h3>
              <span class="badge">{{ group.suggestions.length }}</span>
              @if (store.canControl() && group.sectionId && group.suggestions.length > 1) {
                <button
                  i18n
                  type="button"
                  class="btn btn-secondary btn-sm ml-auto"
                  [disabled]="store.isResolving('section:' + group.sectionId)"
                  (click)="store.acceptAll(group.sectionId)"
                  data-testid="accept-all"
                >
                  Accept all
                </button>
              }
            </header>
            @for (s of group.suggestions; track s.id) {
              <app-suggestion
                role="article"
                [suggestion]="s"
                [changes]="changesOf(s)"
                [sectionTitle]="group.sectionId ? group.title : null"
                [userId]="store.userId()"
                [canResolve]="store.canControl()"
                [busy]="store.isResolving(s.id)"
                (decide)="store.resolve(s, $event.action, $event.blocks)"
                (show)="goTo($event)"
              />
            }
          </section>
        }
      </div>
    }
  `,
})
export class ChangesPanelComponent {
  readonly store = inject(LiveSectionsStore, { optional: true });
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly editor = input.required<Editor>();

  readonly groups = computed<ChangeGroup[]>(() => {
    const store = this.store;
    if (!store) return [];
    const suggestions = store.suggestions();
    const groups: ChangeGroup[] = [];
    for (const section of store.sections()) {
      const list = suggestions.filter((s) => s.sectionId === section.id);
      if (list.length)
        groups.push({
          sectionId: section.id,
          title: section.title || $localize`Live section`,
          suggestions: list,
        });
    }
    const placed = new Set(groups.map((g) => g.sectionId));
    const rest = suggestions.filter((s) => !s.sectionId || !placed.has(s.sectionId));
    if (rest.length)
      groups.push({ sectionId: null, title: $localize`Other suggestions`, suggestions: rest });
    return groups;
  });

  /**
   * Each suggestion's own blocks (recorded for it, and still holding it) as the document holds them, read again a
   * moment after it changes.
   */
  private readonly changes = computed(() => {
    const store = this.store;
    const map = new Map<string, SuggestionChange[]>();
    if (!store) return map;
    store.docVersion();
    const all = suggestionChanges(this.editor().state.doc);
    for (const s of store.suggestions()) {
      const blocks = new Set(store.blocksOf(s));
      map.set(
        s.id,
        all.filter((change) => change.suggestionId === s.id && blocks.has(change.block))
      );
    }
    return map;
  });

  constructor() {
    this.store?.ensureSuggestions();
    // Opened from a section's "N changes waiting": its group comes into view.
    afterRenderEffect(() => {
      const focus = this.store?.changesFocus();
      if (!focus || this.groups().length === 0) return;
      const groups = Array.from(
        this.host.nativeElement.querySelectorAll<HTMLElement>('[data-section]')
      );
      const group = groups.find((g) => g.getAttribute('data-section') === focus);
      // Only the panel scrolls: scrollIntoView would move the page under the editor's sticky header too.
      const body = group?.closest<HTMLElement>('.editor-panel-body');
      if (group && body) {
        body.scrollTop += group.getBoundingClientRect().top - body.getBoundingClientRect().top - 12;
      }
    });
  }

  changesOf(suggestion: Suggestion): SuggestionChange[] {
    return this.changes().get(suggestion.id) ?? [];
  }

  /** Puts the caret in the block and brings it into view. */
  goTo(blockId: string): void {
    const editor = this.editor();
    const found = findPatchableBlock(editor.state.doc, blockId);
    if (!found) return;
    editor.commands.setTextSelection(Math.min(found.pos + 1, editor.state.doc.content.size));
    const element = editor.view.nodeDOM(found.pos);
    if (element instanceof Element)
      element.scrollIntoView?.({ block: 'center', behavior: scrollBehavior() });
  }
}
