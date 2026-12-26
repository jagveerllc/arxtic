import {
  Component,
  DestroyRef,
  ElementRef,
  afterNextRender,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { CommentsApiService } from './comments-api';
import { ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { CommentsStore, CommentComposition } from './comments.store';
import { mentionLabel, toBody } from './comment-body';
import { MAX_COMMENT_LENGTH, MAX_COMMENT_MENTIONS, type MentionCandidate } from './comment-types';

let nextId = 0;
const LOOKUP_DELAY_MS = 150;

/** The `@query` just before the caret: an `@` at the start or after a space, then up to 40 characters on one line. */
export function mentionQuery(text: string, caret: number): { start: number; query: string } | null {
  const before = text.slice(0, caret);
  const match = /(^|[\s(])@([^\s@[\]()]{0,40})$/u.exec(before);
  if (!match) return null;
  return { start: before.length - (match[2]?.length ?? 0) - 1, query: match[2] ?? '' };
}

/**
 * Writing a comment, a reply or an edit: a text area with `@` mentions (people who can comment on this document,
 * C19.5), Mod+Enter to send and Escape to cancel. The body is plain text; a person picked from the menu shows as
 * `@Name` and is sent as C2's mention syntax. What went wrong is said beside it, and the text stays.
 */
@Component({
  selector: 'app-comment-composer',
  standalone: true,
  imports: [ConfirmDialogComponent],
  host: { class: 'comment-composer' },
  template: `
    <div class="relative">
      <label class="sr-only" [for]="id">{{ label() }}</label>
      <textarea
        #area
        [id]="id"
        class="textarea comment-composer-input"
        rows="2"
        [placeholder]="placeholder()"
        [value]="body().text()"
        [readonly]="body().sending()"
        [attr.maxlength]="maxLength"
        role="combobox"
        aria-autocomplete="list"
        [attr.aria-expanded]="menuOpen()"
        [attr.aria-controls]="id + '-mentions'"
        [attr.aria-activedescendant]="
          menuOpen() && candidates().length ? id + '-mention-' + highlighted() : null
        "
        [attr.aria-invalid]="body().error() ? true : null"
        [attr.aria-describedby]="body().error() ? id + '-error' : null"
        (input)="onInput()"
        (keydown)="onKey($event)"
        (blur)="closeMenuSoon()"
        (click)="onInput()"
        data-testid="comment-input"
      ></textarea>
      @if (menuOpen()) {
        <ul
          class="menu comment-mentions"
          role="listbox"
          [id]="id + '-mentions'"
          i18n-aria-label
          aria-label="People to mention"
          data-testid="comment-mentions"
        >
          @for (person of candidates(); track person.userId; let i = $index) {
            <li
              role="option"
              class="menu-item"
              [id]="id + '-mention-' + i"
              [class.menu-item-active]="i === highlighted()"
              [attr.aria-selected]="i === highlighted()"
              (mousedown)="$event.preventDefault(); pick(person)"
            >
              <span class="truncate">{{ person.name }}</span>
              @if (person.isGuest) {
                <span i18n class="badge comment-guest">Guest</span>
              }
            </li>
          } @empty {
            <li
              class="menu-item text-fg-3"
              role="option"
              aria-disabled="true"
              aria-selected="false"
            >
              {{ looking() ? text.looking : text.nobody }}
            </li>
          }
        </ul>
      }
    </div>
    @if (body().error(); as message) {
      <p class="comment-error" role="alert" [id]="id + '-error'" data-testid="comment-error">
        {{ message }}
      </p>
    }
    <div class="comment-composer-actions">
      @if (cancellable()) {
        <button
          i18n
          type="button"
          class="btn btn-ghost btn-sm"
          (click)="cancel()"
          [disabled]="body().sending()"
          data-testid="comment-cancel"
        >
          Cancel
        </button>
      }
      <button
        type="button"
        class="btn btn-primary btn-sm"
        [disabled]="!canSend()"
        (click)="submit()"
        [attr.aria-keyshortcuts]="'Control+Enter Meta+Enter'"
        data-testid="comment-send"
      >
        @if (body().sending()) {
          <span class="spinner spinner-sm" aria-hidden="true"></span>
        }
        {{ submitLabel() }}
      </button>
    </div>
    @if (discarding()) {
      <app-confirm-dialog
        i18n-title
        title="Discard this draft?"
        i18n-message
        message="Your unsent text will be lost."
        i18n-confirmLabel
        confirmLabel="Discard"
        i18n-cancelLabel
        cancelLabel="Keep writing"
        (confirmed)="discard()"
        (cancelled)="discarding.set(false)"
      />
    }
  `,
})
export class CommentComposerComponent {
  /** Words the template chooses between. */
  readonly text = {
    looking: $localize`Looking…`,
    nobody: $localize`Nobody to mention`,
  };
  private readonly api = inject(CommentsApiService);
  private readonly store = inject(CommentsStore);
  private readonly destroyRef = inject(DestroyRef);
  readonly draftKey = input.required<string>();
  readonly discarding = signal(false);
  private readonly area = viewChild.required<ElementRef<HTMLTextAreaElement>>('area');

  readonly documentId = input.required<string>();
  /** Posts the body; resolves to null, or to what went wrong. */
  readonly send = input.required<(body: string) => Promise<string | null>>();
  /** An existing body (C2 mentions and all), for an edit. */
  readonly initial = input('');
  readonly label = input($localize`Comment`);
  readonly placeholder = input($localize`Add a comment. @ to mention someone.`);
  readonly submitLabel = input($localize`:the button that posts one|:Comment`);
  readonly cancellable = input(true);
  readonly autofocus = input(false);
  readonly cancelled = output<void>();
  readonly sent = output<void>();

  readonly id = `comment-composer-${++nextId}`;
  readonly maxLength = MAX_COMMENT_LENGTH;
  readonly body = computed(() => {
    const key = this.draftKey();
    return this.store.composition(key) ?? new CommentComposition(key, this.initial());
  });
  readonly menuOpen = signal(false);
  readonly candidates = signal<MentionCandidate[]>([]);
  readonly highlighted = signal(0);
  readonly looking = signal(false);
  private query: { start: number; query: string } | null = null;
  private lookupTimer: ReturnType<typeof setTimeout> | null = null;
  private blurTimer: ReturnType<typeof setTimeout> | null = null;
  private lookup = 0;

  readonly canSend = computed(
    () =>
      !this.body().sending() &&
      this.body().text().trim().length > 0 &&
      this.body().text().length <= MAX_COMMENT_LENGTH
  );

  constructor() {
    afterNextRender(() => {
      if (this.autofocus()) this.focus();
    });
    inject(DestroyRef).onDestroy(() => {
      for (const timer of [this.lookupTimer, this.blurTimer]) if (timer) clearTimeout(timer);
    });
  }

  focus(): void {
    const area = this.area().nativeElement;
    area.focus();
    area.setSelectionRange(area.value.length, area.value.length);
  }

  onInput(): void {
    const area = this.area().nativeElement;
    const body = this.body();
    body.text.set(area.value);
    this.store.remember(body);
    body.error.set(null);
    const query = mentionQuery(area.value, area.selectionStart ?? area.value.length);
    this.query = query;
    if (!query) {
      this.closeMenu();
      return;
    }
    this.menuOpen.set(true);
    this.highlighted.set(0);
    this.looking.set(true);
    if (this.lookupTimer) clearTimeout(this.lookupTimer);
    const lookup = ++this.lookup;
    this.lookupTimer = setTimeout(() => {
      firstValueFrom(this.api.mentionCandidates(this.documentId(), query.query))
        .then((list) => lookup === this.lookup && this.candidates.set(list.slice(0, 20)))
        .catch(() => lookup === this.lookup && this.candidates.set([]))
        .finally(() => lookup === this.lookup && this.looking.set(false));
    }, LOOKUP_DELAY_MS);
  }

  onKey(event: KeyboardEvent): void {
    if (this.menuOpen()) {
      const count = this.candidates().length;
      if (event.key === 'ArrowDown' && count) {
        event.preventDefault();
        this.highlighted.set((this.highlighted() + 1) % count);
        return;
      }
      if (event.key === 'ArrowUp' && count) {
        event.preventDefault();
        this.highlighted.set((this.highlighted() - 1 + count) % count);
        return;
      }
      if (
        (event.key === 'Enter' || event.key === 'Tab') &&
        count &&
        !event.metaKey &&
        !event.ctrlKey
      ) {
        event.preventDefault();
        this.pick(this.candidates()[this.highlighted()]!);
        return;
      }
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        this.closeMenu();
        return;
      }
    }
    if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
      event.preventDefault();
      void this.submit();
    } else if (event.key === 'Escape' && this.cancellable()) {
      event.preventDefault();
      event.stopPropagation();
      this.cancel();
    }
  }

  /** Puts `@Name ` in place of the `@query`, and remembers who it is. */
  pick(person: MentionCandidate): void {
    const query = this.query;
    if (!query) return;
    const area = this.area().nativeElement;
    const label = mentionLabel(person.name);
    const caret = query.start + 1 + query.query.length;
    const value = `${area.value.slice(0, query.start)}@${label} ${area.value.slice(caret)}`;
    area.value = value;
    const at = query.start + label.length + 2;
    area.setSelectionRange(at, at);
    const body = this.body();
    body.text.set(value);
    if (!body.picked.some((p) => p.id === person.userId && p.label === label))
      body.picked.push({ id: person.userId, label });
    this.store.remember(body);
    this.closeMenu();
    area.focus();
  }

  closeMenuSoon(): void {
    if (this.blurTimer) clearTimeout(this.blurTimer);
    this.blurTimer = setTimeout(() => this.closeMenu(), 150);
  }

  private closeMenu(): void {
    this.lookup++;
    if (this.lookupTimer) clearTimeout(this.lookupTimer);
    this.menuOpen.set(false);
    this.candidates.set([]);
    this.looking.set(false);
  }

  cancel(): void {
    if (this.body().sending()) return;
    if (this.store.composition(this.draftKey())) this.discarding.set(true);
    else this.discard();
  }

  discard(): void {
    this.store.forget(this.body());
    this.cancelled.emit();
  }

  async submit(): Promise<void> {
    if (!this.canSend()) return;
    const draft = this.body();
    const body = toBody(draft.text().trim(), draft.picked);
    const mentions = (body.match(/@\[[^\]\n]+\]\(arxtic-user:/g) ?? []).length;
    if (mentions > MAX_COMMENT_MENTIONS) {
      draft.error.set(
        $localize`A comment can mention at most ${MAX_COMMENT_MENTIONS}:max: people.`
      );
      return;
    }
    draft.sending.set(true);
    this.store.remember(draft);
    draft.error.set(null);
    try {
      const failure = await this.send()(body);
      if (failure) {
        draft.error.set(failure);
        return;
      }
      this.store.forget(draft);
      if (!this.destroyRef.destroyed) this.sent.emit();
    } finally {
      draft.sending.set(false);
    }
  }
}
