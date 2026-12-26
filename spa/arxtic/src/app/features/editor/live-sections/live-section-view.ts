import {
  Component,
  ElementRef,
  computed,
  effect,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { AngularNodeViewComponent, TiptapNodeViewContentDirective } from 'ngx-tiptap';
import { blockSuggestion, isUuid } from '@arxtic/doc-core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { scrollBehavior } from '@jagveerllc/platform/ui';
import { unwrapSection } from './keep-current';
import { EmbedsStore } from '../embeds/embeds.store';
import { LiveSectionsStore } from './live-sections.store';
import { MODE_LABELS, headerStatus, inputSummary, outcomeLabel } from './section-state';

/**
 * `liveSection {sectionId}`: a part of the document Arxtic keeps current. A thin
 * header shows the section's title, state, when it last changed and what it reads, with Update now and the settings
 * for people who can edit. A Stale section gets a banner with "Suggest an update" and "Keep as it is"; one that fails
 * or can't be checked says why.
 *
 * Everything the header shows comes from `node()` (the section ID, the block suggestion) and the page's
 * {@link LiveSectionsStore}, never from ngx-tiptap's `attrs` binding, which keeps stale values. Viewers get the state
 * without any controls.
 */
@Component({
  selector: 'app-live-section-view',
  standalone: true,
  imports: [TiptapNodeViewContentDirective, RelativeTimePipe],
  host: {
    class: 'editor-node editor-node-live',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-section-id]': 'sectionId()',
    '[attr.data-id]': 'blockId()',
    '[attr.data-state]': 'status().state',
    '[class.is-highlighted]': 'highlighted()',
  },
  template: `
    <section class="editor-live-section" data-testid="live-section">
      <header
        class="editor-live-header live-header"
        contenteditable="false"
        data-drag-handle
        role="group"
        [attr.aria-label]="text.section(title())"
      >
        <span class="live-badge" aria-hidden="true">
          <span class="editor-live-dot" [attr.data-tone]="status().tone"></span>
          <ng-container i18n>Live</ng-container>
        </span>
        <span class="live-title" data-testid="live-title">{{ title() }}</span>
        @if (section(); as s) {
          <span class="live-mode" data-testid="live-mode">{{ modeLabels[s.mode] }}</span>
        }
        <span
          class="live-state"
          [hidden]="!status().label"
          [attr.data-tone]="status().tone"
          [attr.title]="
            status().state === 'kept' || status().state === 'waitingOnInput'
              ? section()?.stateReason
              : null
          "
          aria-live="polite"
          data-testid="live-state"
        >
          @switch (status().state) {
            @case ('running') {
              <span class="spinner spinner-sm" aria-hidden="true"></span>
              {{ status().label }}
            }
            @case ('waiting') {
              @if (store?.showsSuggestions()) {
                <button
                  type="button"
                  class="live-link"
                  (click)="showChanges()"
                  data-testid="live-show-changes"
                >
                  {{ status().label }}
                </button>
              } @else {
                {{ status().label }}
              }
            }
            @default {
              {{ status().label }}
            }
          }
        </span>
        @if (status().state === 'waiting' && store?.canAskReview()) {
          <button
            type="button"
            class="live-link"
            [disabled]="store!.reviewAsked()"
            (click)="store!.askReview()"
            data-testid="live-ask-review"
          >
            {{ store!.reviewAsked() ? text.asked : text.ask }}
          </button>
        }
        @if (section(); as s) {
          @if (store?.changedSinceVisit(s)) {
            <span
              class="live-meta live-new"
              [attr.title]="s.lastChangedAt | relativeTime"
              data-testid="live-new"
              i18n
              >Changed since your last visit</span
            >
          } @else if (s.lastChangedAt) {
            <span i18n class="live-meta" data-testid="live-updated"
              >Updated {{ s.lastChangedAt | relativeTime }}</span
            >
          }
          <span class="live-meta" [attr.title]="inputNames()" data-testid="live-inputs"
            >{{ inputs() }}
            @if (s.checkedAt) {
              <ng-container i18n>checked {{ s.checkedAt | relativeTime }}</ng-container>
            }
          </span>
        }
        <span class="live-actions">
          @if (canRun()) {
            <button
              type="button"
              class="live-action"
              [disabled]="!!progress()"
              (click)="runNow()"
              [attr.title]="isWatch() ? text.suggestHint : text.updateHint"
              data-testid="live-update-now"
            >
              <svg viewBox="0 0 20 20" fill="currentColor" aria-hidden="true">
                <path
                  fill-rule="evenodd"
                  d="M15.312 11.424a5.5 5.5 0 01-9.201 2.466l-.312-.311h2.433a.75.75 0 000-1.5H3.989a.75.75 0 00-.75.75v4.242a.75.75 0 001.5 0v-2.43l.31.31a7 7 0 0011.712-3.138.75.75 0 00-1.449-.39zm1.23-3.723a.75.75 0 00.219-.53V2.929a.75.75 0 00-1.5 0V5.36l-.31-.31A7 7 0 003.239 8.188a.75.75 0 101.448.389A5.5 5.5 0 0113.89 6.11l.311.31h-2.432a.75.75 0 000 1.5h4.243a.75.75 0 00.53-.219z"
                  clip-rule="evenodd"
                />
              </svg>
              <span class="live-action-label">{{ isWatch() ? text.suggest : text.update }}</span>
            </button>
          }
          @if (canShowElsewhere()) {
            <button
              type="button"
              class="live-action live-action-icon"
              i18n-aria-label
              aria-label="Show in another document"
              i18n-title
              title="Show in another document"
              aria-haspopup="dialog"
              (click)="showElsewhere()"
              data-testid="live-show-elsewhere"
            >
              <svg viewBox="0 0 20 20" fill="currentColor" aria-hidden="true">
                <path
                  d="M7 3.5A1.5 1.5 0 018.5 2h7A1.5 1.5 0 0117 3.5v7a1.5 1.5 0 01-1.5 1.5H14V8.5A2.5 2.5 0 0011.5 6H7V3.5z"
                />
                <path
                  d="M3 8.5A1.5 1.5 0 014.5 7h7A1.5 1.5 0 0113 8.5v7a1.5 1.5 0 01-1.5 1.5h-7A1.5 1.5 0 013 15.5v-7z"
                />
              </svg>
            </button>
          }
          @if (canControl() && section()) {
            <button
              #settingsButton
              type="button"
              class="live-action live-action-icon"
              i18n-aria-label
              aria-label="Live section settings"
              i18n-title
              title="Settings"
              aria-haspopup="dialog"
              [attr.aria-expanded]="settingsOpen()"
              (click)="openSettings()"
              data-testid="live-settings"
            >
              <svg viewBox="0 0 20 20" fill="currentColor" aria-hidden="true">
                <path
                  fill-rule="evenodd"
                  d="M7.84 1.804A1 1 0 018.82 1h2.36a1 1 0 01.98.804l.331 1.652a6.993 6.993 0 011.929 1.115l1.598-.54a1 1 0 011.186.447l1.18 2.044a1 1 0 01-.205 1.251l-1.267 1.113a7.047 7.047 0 010 2.228l1.267 1.113a1 1 0 01.206 1.25l-1.18 2.045a1 1 0 01-1.187.447l-1.598-.54a6.993 6.993 0 01-1.929 1.115l-.33 1.652a1 1 0 01-.98.804H8.82a1 1 0 01-.98-.804l-.331-1.652a6.993 6.993 0 01-1.929-1.115l-1.598.54a1 1 0 01-1.186-.447l-1.18-2.044a1 1 0 01.205-1.251l1.267-1.114a7.05 7.05 0 010-2.227L1.821 7.773a1 1 0 01-.206-1.25l1.18-2.045a1 1 0 011.187-.447l1.598.54A6.993 6.993 0 017.51 3.456l.33-1.652zM10 13a3 3 0 100-6 3 3 0 000 6z"
                  clip-rule="evenodd"
                />
              </svg>
            </button>
          }
        </span>
      </header>
      @if (note(); as text) {
        <p class="live-note" contenteditable="false" role="status" data-testid="live-note">
          {{ text }}
        </p>
      }
      @switch (status().state) {
        @case ('stale') {
          <div
            class="live-banner"
            data-tone="warning"
            contenteditable="false"
            data-testid="live-stale"
          >
            <p i18n>
              <strong>Its inputs changed.</strong>
              {{ section()?.stateReason || text.stale }}
            </p>
            @if (canRun()) {
              <button
                i18n
                type="button"
                class="btn btn-secondary btn-sm"
                [disabled]="!!progress()"
                (click)="runNow()"
                data-testid="live-suggest-update"
              >
                Suggest an update
              </button>
            }
            @if (canControl()) {
              <button
                i18n
                type="button"
                class="btn btn-ghost btn-sm"
                [disabled]="keeping()"
                (click)="keep()"
                data-testid="live-keep"
              >
                Keep as it is
              </button>
            }
          </div>
        }
        @case ('failing') {
          <div
            class="live-banner"
            data-tone="danger"
            contenteditable="false"
            data-testid="live-failing"
          >
            <p i18n>
              <strong>The last update didn't finish.</strong>
              {{ section()?.stateReason || text.failing }}
            </p>
            @if (canRun()) {
              <button
                i18n
                type="button"
                class="btn btn-secondary btn-sm"
                [disabled]="!!progress()"
                (click)="runNow()"
                data-testid="live-retry"
              >
                Try again
              </button>
            }
          </div>
        }
        @case ('cannotCheck') {
          <div
            class="live-banner"
            data-tone="warning"
            contenteditable="false"
            data-testid="live-cannot-check"
          >
            <p i18n>
              <strong>This section can’t be checked.</strong>
              {{ section()?.stateReason }}
            </p>
          </div>
        }
        @case ('paused') {
          @if (section()?.stateReason; as reason) {
            <div class="live-banner" contenteditable="false" data-testid="live-paused">
              <p>{{ reason }}</p>
            </div>
          }
        }
        @case ('due') {
          @if (section()?.stateReason; as reason) {
            <div class="live-banner" contenteditable="false" data-testid="live-due">
              <p>{{ reason }}</p>
            </div>
          }
        }
        @case ('detached') {
          <div class="live-banner" contenteditable="false" data-testid="live-detached">
            <p i18n>
              This section isn't kept current any more: it was removed from the document. Undo
              brings it back.
            </p>
          </div>
        }
        @case ('missing') {
          @if (canControl()) {
            <div class="live-banner" contenteditable="false" data-testid="live-missing">
              <p i18n>
                This section isn't kept current: it has no settings (it may have come from an import
                or an older version). Its text stays as it is.
              </p>
              <button
                i18n
                type="button"
                class="btn btn-secondary btn-sm"
                (click)="unwrap()"
                data-testid="live-unwrap"
              >
                Remove live section
              </button>
            </div>
          }
        }
      }
      <div tiptapNodeViewContent class="editor-live-body"></div>
    </section>
  `,
})
export class LiveSectionViewComponent extends AngularNodeViewComponent {
  /** Words the template chooses between. */
  readonly text = {
    section: (title: string) => $localize`Live section: ${title}:title:`,
    asked: $localize`Review asked for`,
    ask: $localize`Ask for a review`,
    suggestHint: $localize`Suggest an update from the inputs, as a suggestion`,
    updateHint: $localize`Check the sources and update now`,
    suggest: $localize`Suggest`,
    update: $localize`Update now`,
    stale: $localize`Review what this section says, or ask for a suggested update.`,
    failing: $localize`It is tried again when the inputs change.`,
  };
  readonly store = inject(LiveSectionsStore, { optional: true });
  private readonly embeds = inject(EmbedsStore, { optional: true });
  readonly modeLabels = MODE_LABELS;
  private readonly settingsButton = viewChild<ElementRef<HTMLButtonElement>>('settingsButton');
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly sectionId = computed(() => {
    const id = this.node().attrs['sectionId'];
    return isUuid(id) ? id : null;
  });
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);

  readonly section = computed(() => this.store?.section(this.sectionId()));
  readonly progress = computed(() => this.store?.progress(this.sectionId()) ?? null);
  readonly status = computed(() =>
    headerStatus(this.section(), this.store?.sectionsState() === 'ready', this.progress())
  );
  readonly title = computed(() => this.section()?.title || $localize`Live section`);
  readonly isWatch = computed(() => this.section()?.mode === 'Watch');
  readonly inputs = computed(() => inputSummary(this.section()?.inputs ?? []));
  readonly inputNames = computed(() =>
    (this.section()?.inputs ?? [])
      .filter((i) => i.enabled)
      .map((i) => i.name)
      .join(', ')
  );
  readonly canControl = computed(() => !!this.store?.canControl() && !!this.sectionId());
  readonly canRun = computed(() => !!this.store?.canRun(this.section()));
  /** "Show in another document" (C42.7): editors of a section the API knows, in the workspace. */
  readonly canShowElsewhere = computed(
    () => this.canControl() && !!this.section() && this.embeds?.scope === 'workspace'
  );
  readonly settingsOpen = computed(() => {
    const id = this.sectionId();
    return !!id && this.store?.settings()?.sectionId === id;
  });
  readonly highlighted = computed(() => {
    const id = this.sectionId();
    return !!id && this.store?.highlighted() === id;
  });
  /** A finished run's outcome, or a note that another run follows this one. */
  readonly note = computed(() => {
    const id = this.sectionId();
    const outcome = this.store?.outcome(id);
    if (outcome) return outcomeLabel(outcome);
    return this.progress()?.followUp
      ? $localize`Already updating: another update runs after this one.`
      : null;
  });
  readonly keeping = signal(false);

  constructor() {
    super();
    // A notification's link (`?section=`) brings this section into view.
    effect(() => {
      if (this.highlighted()) {
        untracked(() =>
          this.host.nativeElement.scrollIntoView?.({ block: 'start', behavior: scrollBehavior() })
        );
      }
    });
  }

  runNow(): void {
    const id = this.sectionId();
    if (id && this.canRun()) void this.store?.run(id);
  }

  async keep(): Promise<void> {
    const id = this.sectionId();
    if (!id || !this.canControl()) return;
    this.keeping.set(true);
    await this.store?.keep(id);
    this.keeping.set(false);
  }

  openSettings(): void {
    const id = this.sectionId();
    if (!id || !this.store || !this.section()) return;
    if (this.settingsOpen()) {
      this.store.settings.set(null);
    } else {
      this.store.openSettings(id, this.settingsButton()?.nativeElement ?? null);
    }
  }

  showChanges(): void {
    this.store?.showChanges(this.sectionId());
  }

  /** Picks a document to show this section in (embeds/embed-picker.ts). */
  showElsewhere(): void {
    const id = this.sectionId();
    const documentId = this.store?.document()?.id;
    if (id && documentId && this.canShowElsewhere())
      this.embeds?.showElsewhere.set({ sectionId: id, title: this.title(), documentId });
  }

  /** For a section the API doesn't know: its text becomes ordinary text (undoable). */
  unwrap(): void {
    const id = this.sectionId();
    // The focus goes back to the text, so Undo works at once.
    if (id && this.canControl() && !this.section() && unwrapSection(this.editor(), id))
      this.editor().commands.focus();
  }
}
