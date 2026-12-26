import { Component, DestroyRef, ElementRef, inject, input, signal } from '@angular/core';
import { CommentsStore } from './comments.store';
import {
  COMMENT_REACTIONS,
  reactionInfo,
  type Comment,
  type CommentReaction,
  type CommentReactionKey,
} from './comment-types';
import { listOf } from '@/shared/utils/words';

let nextId = 0;

/**
 * A comment's reactions (C19.8): one chip per reaction someone added, with how many people did (pressed when the
 * caller is one of them; a click takes theirs back or adds it), and a button that opens the six reactions to pick
 * from. The chip's name is its count and the reaction's name ("2 Thumbs up"); its title names the people.
 * Keyboard: the picker opens with Enter or Space, arrow keys move between the reactions, Escape closes it.
 */
@Component({
  selector: 'app-comment-reactions',
  standalone: true,
  host: { class: 'comment-reactions', '(keydown.escape)': 'close($event)' },
  template: `
    @for (r of comment().reactions; track r.reaction) {
      <button
        type="button"
        class="comment-reaction"
        [class.is-mine]="r.reacted"
        [attr.aria-pressed]="r.reacted"
        [disabled]="store.isBusy(comment().id + ':' + r.reaction)"
        [title]="who(r)"
        (click)="toggle(r.reaction)"
        [attr.data-reaction]="r.reaction"
        data-testid="comment-reaction"
      >
        <span aria-hidden="true">{{ info(r.reaction).emoji }}</span>
        <span class="comment-reaction-count">{{ r.count }}</span>
        <!-- The space keeps the name "3 Thumbs up": inline spans are read without one. -->
        <span class="sr-only">{{ ' ' + info(r.reaction).label }}</span>
      </button>
    }
    <div class="relative">
      <button
        type="button"
        class="comment-reaction comment-reaction-add"
        [attr.aria-expanded]="open()"
        [attr.aria-controls]="open() ? id : null"
        i18n-title
        title="Add a reaction"
        (click)="setOpen(!open())"
        data-testid="comment-react"
      >
        <svg
          class="size-3.5"
          fill="none"
          viewBox="0 0 24 24"
          stroke="currentColor"
          stroke-width="2"
          aria-hidden="true"
        >
          <circle cx="12" cy="12" r="9" />
          <path stroke-linecap="round" d="M8.5 14.5a4.5 4.5 0 0 0 7 0M9 9.5h.01M15 9.5h.01" />
        </svg>
        <span i18n class="sr-only">Add a reaction</span>
      </button>
      @if (open()) {
        <div
          class="menu comment-reaction-menu"
          role="group"
          i18n-aria-label
          aria-label="Reactions"
          [id]="id"
          (keydown)="onKey($event)"
          data-testid="comment-reaction-menu"
        >
          @for (r of reactions; track r.key) {
            <button
              type="button"
              class="comment-reaction-choice"
              [attr.aria-pressed]="mine(r.key)"
              [title]="r.label"
              (click)="pick(r.key)"
              [attr.data-testid]="'comment-react-' + r.key"
            >
              <span aria-hidden="true">{{ r.emoji }}</span>
              <span class="sr-only">{{ r.label }}</span>
            </button>
          }
        </div>
      }
    </div>
  `,
})
export class CommentReactionsComponent {
  readonly store = inject(CommentsStore);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly comment = input.required<Comment>();

  readonly id = `comment-reactions-${++nextId}`;
  readonly reactions = COMMENT_REACTIONS;
  readonly open = signal(false);
  readonly info = reactionInfo;

  constructor() {
    // A click anywhere else closes the picker.
    const outside = (event: Event) => {
      if (this.open() && !this.host.nativeElement.contains(event.target as Node))
        this.open.set(false);
    };
    globalThis.document?.addEventListener('pointerdown', outside, true);
    inject(DestroyRef).onDestroy(() =>
      globalThis.document?.removeEventListener('pointerdown', outside, true)
    );
  }

  mine(key: CommentReactionKey): boolean {
    return this.comment().reactions.some((r) => r.reaction === key && r.reacted);
  }

  /** "Max, Olivia and 3 others": the people the API named (the first ten), and how many more. */
  who(reaction: CommentReaction): string {
    const names = reaction.people.map((p) => p.name);
    const more = reaction.count - names.length;
    const label = reactionInfo(reaction.reaction).label;
    if (!names.length) return label;
    if (more > 0)
      names.push(more === 1 ? $localize`1 other` : $localize`:people:${more}:count: others`);
    return `${label}: ${listOf(names)}`;
  }

  toggle(key: CommentReactionKey): void {
    void this.store.toggleReaction(this.comment(), key);
  }

  pick(key: CommentReactionKey): void {
    this.setOpen(false);
    this.toggle(key);
  }

  setOpen(on: boolean): void {
    this.open.set(on);
    if (on) setTimeout(() => this.choices()[0]?.focus());
  }

  close(event: Event): void {
    if (!this.open()) return;
    event.preventDefault();
    event.stopPropagation();
    this.open.set(false);
    this.host.nativeElement.querySelector<HTMLElement>('[data-testid="comment-react"]')?.focus();
  }

  /** Arrow keys, Home and End move between the reactions. */
  onKey(event: KeyboardEvent): void {
    const choices = this.choices();
    const at = choices.indexOf(globalThis.document?.activeElement as HTMLElement);
    const moves: Record<string, number> = {
      ArrowRight: at + 1,
      ArrowDown: at + 1,
      ArrowLeft: at - 1,
      ArrowUp: at - 1,
      Home: 0,
      End: choices.length - 1,
    };
    if (!(event.key in moves) || !choices.length) return;
    event.preventDefault();
    choices[(moves[event.key]! + choices.length) % choices.length]?.focus();
  }

  private choices(): HTMLElement[] {
    return [...this.host.nativeElement.querySelectorAll<HTMLElement>('.comment-reaction-choice')];
  }
}
