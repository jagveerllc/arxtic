import {
  Component,
  DestroyRef,
  ElementRef,
  afterNextRender,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { CommentsApiService } from './comments-api';
import type { MentionCandidate } from './comment-types';

let nextId = 0;
const LOOKUP_DELAY_MS = 150;

/**
 * Picks the person a thread is assigned to (C19.8): a name box over the people who can comment on the document (the
 * mention candidates, C19.5), with arrow keys to move, Enter to pick and Escape to cancel. "Assign to me" skips the
 * lookup.
 */
@Component({
  selector: 'app-comment-assign',
  standalone: true,
  host: { class: 'comment-assign' },
  template: `
    <div class="relative">
      <label i18n class="sr-only" [for]="id">Assign to</label>
      <input
        #box
        [id]="id"
        class="input comment-assign-input"
        type="text"
        autocomplete="off"
        i18n-placeholder
        placeholder="Assign to…"
        role="combobox"
        aria-autocomplete="list"
        aria-expanded="true"
        [attr.aria-controls]="id + '-people'"
        [attr.aria-activedescendant]="people().length ? id + '-person-' + highlighted() : null"
        (input)="onInput()"
        (keydown)="onKey($event)"
        data-testid="comment-assign-input"
      />
      <ul
        class="menu comment-mentions"
        role="listbox"
        [id]="id + '-people'"
        i18n-aria-label
        aria-label="People who can comment"
        data-testid="comment-assign-people"
      >
        @for (person of people(); track person.userId; let i = $index) {
          <li
            role="option"
            class="menu-item"
            [id]="id + '-person-' + i"
            [class.menu-item-active]="i === highlighted()"
            [attr.aria-selected]="i === highlighted()"
            (mousedown)="$event.preventDefault(); pick(person.userId)"
          >
            <span class="truncate">{{ person.name }}</span>
            @if (person.isGuest) {
              <span i18n class="badge comment-guest">Guest</span>
            }
          </li>
        } @empty {
          <li class="menu-item text-fg-3" role="option" aria-disabled="true" aria-selected="false">
            {{ looking() ? text.looking : text.nobody }}
          </li>
        }
      </ul>
    </div>
    <div class="comment-composer-actions">
      @if (me()) {
        <button
          i18n
          type="button"
          class="btn btn-ghost btn-sm mr-auto"
          (click)="pick(me()!)"
          data-testid="comment-assign-me"
        >
          Assign to me
        </button>
      }
      <button
        i18n
        type="button"
        class="btn btn-ghost btn-sm"
        (click)="cancelled.emit()"
        data-testid="comment-assign-cancel"
      >
        Cancel
      </button>
    </div>
  `,
})
export class CommentAssignComponent {
  /** Words the template chooses between. */
  readonly text = {
    looking: $localize`Looking…`,
    nobody: $localize`Nobody found`,
  };
  private readonly api = inject(CommentsApiService);
  private readonly box = viewChild.required<ElementRef<HTMLInputElement>>('box');

  readonly documentId = input.required<string>();
  /** The caller's own ID, for "Assign to me" (null hides it). */
  readonly me = input<string | null>(null);
  readonly picked = output<string>();
  readonly cancelled = output<void>();

  readonly id = `comment-assign-${++nextId}`;
  readonly people = signal<MentionCandidate[]>([]);
  readonly highlighted = signal(0);
  readonly looking = signal(false);
  private timer: ReturnType<typeof setTimeout> | null = null;
  private lookup = 0;

  constructor() {
    afterNextRender(() => {
      this.box().nativeElement.focus();
      this.onInput();
    });
    inject(DestroyRef).onDestroy(() => this.timer && clearTimeout(this.timer));
  }

  onInput(): void {
    const query = this.box().nativeElement.value.trim();
    this.looking.set(true);
    this.highlighted.set(0);
    if (this.timer) clearTimeout(this.timer);
    const lookup = ++this.lookup;
    this.timer = setTimeout(() => {
      firstValueFrom(this.api.mentionCandidates(this.documentId(), query))
        .then((list) => lookup === this.lookup && this.people.set(list.slice(0, 20)))
        .catch(() => lookup === this.lookup && this.people.set([]))
        .finally(() => lookup === this.lookup && this.looking.set(false));
    }, LOOKUP_DELAY_MS);
  }

  onKey(event: KeyboardEvent): void {
    const count = this.people().length;
    if (event.key === 'ArrowDown' && count) {
      event.preventDefault();
      this.highlighted.set((this.highlighted() + 1) % count);
    } else if (event.key === 'ArrowUp' && count) {
      event.preventDefault();
      this.highlighted.set((this.highlighted() - 1 + count) % count);
    } else if (event.key === 'Enter' && count) {
      event.preventDefault();
      this.pick(this.people()[this.highlighted()]!.userId);
    } else if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      this.cancelled.emit();
    }
  }

  pick(userId: string): void {
    this.picked.emit(userId);
  }
}
