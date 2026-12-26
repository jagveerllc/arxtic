import {
  Component,
  DestroyRef,
  ElementRef,
  afterRenderEffect,
  computed,
  inject,
  input,
  signal,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { ConfirmDialogComponent, scrollBehavior } from '@jagveerllc/platform/ui';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { counted } from '@/shared/utils/words';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import { bodyParts } from './comment-body';
import { CommentAssignComponent } from './comment-assign';
import { CommentComposerComponent } from './comment-composer';
import { CommentReactionsComponent } from './comment-reactions';
import { CommentsStore } from './comments.store';
import type { Comment, CommentThread, CommentThreadStatus } from './comment-types';

/** What a delete asks for first. */
type PendingDelete =
  { kind: 'comment'; comment: Comment } | { kind: 'thread'; thread: CommentThread };

/**
 * The Comments tab (C19): open and resolved threads, newest activity first, each with its quote, its comments and a
 * reply box; resolve and reopen, edit and delete one's own, react to comments, assign a thread to someone who can
 * comment (C19.8), and start a thread on the selection or the whole document. Choosing a thread's quote shows its
 * text in the document. Keyboard: the filter is a radio group (arrow keys), every action is a button, and the
 * composers send with Mod+Enter and close with Escape.
 */
@Component({
  selector: 'app-comments-panel',
  standalone: true,
  imports: [
    CommentAssignComponent,
    CommentComposerComponent,
    CommentReactionsComponent,
    ConfirmDialogComponent,
    RelativeTimePipe,
    RouterLink,
  ],
  host: { class: 'comments-panel' },
  template: `
    @if (!store.canComment()) {
      <div class="empty-state px-6 py-10" data-testid="comments-unavailable">
        <h3 i18n class="empty-title">Comments</h3>
        <p class="empty-text">
          @if (store.document()?.deletedAt) {
            <ng-container i18n
              >Comments are closed while the document is in the trash.</ng-container
            >
          } @else {
            <ng-container i18n
              >Comments are for people who can comment on this document. Ask its owner for comment
              access to read and write them.</ng-container
            >
          }
        </p>
      </div>
    } @else {
      <div class="comments-toolbar">
        <div
          class="segmented"
          role="radiogroup"
          i18n-aria-label
          aria-label="Show threads"
          (keydown)="onFilterKey($event)"
        >
          @for (status of statuses; track status) {
            <button
              type="button"
              role="radio"
              class="segment"
              [class.segment-active]="store.filter() === status"
              [attr.aria-checked]="store.filter() === status"
              [attr.tabindex]="store.filter() === status ? 0 : -1"
              (click)="store.filter.set(status)"
              [attr.data-testid]="'comments-filter-' + status"
            >
              {{ status === 'Open' ? text.open : text.resolved }}
              @if (status === 'Open' && store.openCount() > 0) {
                <span class="comments-count" [attr.aria-label]="counted.open(store.openCount())">{{
                  store.openCount()
                }}</span>
              }
            </button>
          }
        </div>
        @if (!store.draft()) {
          <button
            i18n
            type="button"
            class="btn btn-secondary btn-sm ml-auto"
            (click)="store.startDocumentDraft()"
            data-testid="comment-new"
          >
            New comment
          </button>
        }
      </div>

      @if (store.draft(); as draft) {
        <section
          class="comment-card is-draft"
          i18n-aria-label
          aria-label="New comment"
          data-testid="comment-draft"
        >
          @if (draft.quote; as quote) {
            <blockquote class="comment-quote">{{ quote }}</blockquote>
          } @else {
            <p i18n class="comment-scope">On the whole document</p>
          }
          <app-comment-composer
            [documentId]="documentId()"
            draftKey="new"
            [send]="sendDraft"
            [autofocus]="true"
            i18n-label
            label="New comment"
            (cancelled)="store.cancelDraft()"
          />
        </section>
      }

      @switch (store.state()) {
        @case ('error') {
          <div class="notice notice-warning m-4" role="status" data-testid="comments-error">
            <p>
              <ng-container i18n>Comments can't be read right now.</ng-container>&ngsp;
              <button i18n type="button" class="link" (click)="store.load()">Try again</button>
            </p>
          </div>
        }
        @case ('ready') {
          <ul
            class="comments-list"
            i18n-aria-label
            aria-label="Comment threads"
            data-testid="comment-threads"
          >
            @for (thread of store.shown(); track thread.id) {
              <li
                class="comment-card"
                [class.is-active]="store.active() === thread.id"
                [class.is-resolved]="thread.status === 'Resolved'"
                [attr.data-thread-id]="thread.id"
                [attr.aria-label]="text.threadBy(thread.createdBy.name)"
                data-testid="comment-thread"
              >
                @if (thread.anchor; as anchor) {
                  @if (anchor.state === 'Anchored') {
                    <button
                      type="button"
                      class="comment-quote comment-quote-button"
                      [attr.aria-label]="text.show(anchor.quote)"
                      (click)="store.activate(thread.id, { reveal: true })"
                      data-testid="comment-quote"
                    >
                      {{ anchor.quote }}
                    </button>
                  } @else {
                    <blockquote class="comment-quote is-detached">{{ anchor.quote }}</blockquote>
                    <p i18n class="comment-scope">The text was deleted</p>
                  }
                } @else {
                  <p i18n class="comment-scope">On the whole document</p>
                }

                <ol class="comment-list">
                  @for (comment of thread.comments; track comment.id) {
                    <li class="comment" [attr.data-comment-id]="comment.id" data-testid="comment">
                      <div class="comment-meta">
                        <span class="comment-author">{{ comment.author.name }}</span>
                        @if (comment.viaAgent) {
                          <span i18n class="comment-via" data-testid="comment-via"
                            >via {{ comment.viaAgent }}</span
                          >
                        }
                        @if (comment.author.isGuest) {
                          <span i18n class="badge comment-guest">Guest</span>
                        }
                        <span class="comment-time" [title]="comment.createdAt">{{
                          comment.createdAt | relativeTime
                        }}</span>
                        @if (comment.editedAt && !comment.deleted) {
                          <span i18n class="comment-time">(edited)</span>
                        }
                      </div>
                      @if (comment.deleted) {
                        <p i18n class="comment-body is-deleted">Comment deleted</p>
                      } @else if (editing() === comment.id) {
                        <app-comment-composer
                          [documentId]="documentId()"
                          [draftKey]="'edit:' + comment.id"
                          [send]="editSender(comment)"
                          [initial]="comment.body"
                          [autofocus]="true"
                          i18n-label
                          label="Edit comment"
                          i18n-submitLabel
                          submitLabel="Save"
                          (cancelled)="editing.set(null)"
                          (sent)="editing.set(null)"
                        />
                      } @else {
                        <p class="comment-body" data-testid="comment-body">
                          @for (part of parts(comment.body); track $index) {
                            @switch (part.kind) {
                              @case ('link') {
                                <a
                                  [href]="part.href"
                                  target="_blank"
                                  rel="nofollow ugc noopener noreferrer"
                                  >{{ part.text }}</a
                                >
                              }
                              @case ('mention') {
                                @if (part.mention === 'document') {
                                  <a class="comment-mention" [routerLink]="documentLink(part.id)">{{
                                    part.label
                                  }}</a>
                                } @else {
                                  <span class="comment-mention" data-testid="comment-mention"
                                    >&#64;{{ part.label }}</span
                                  >
                                }
                              }
                              @default {
                                {{ part.text }}
                              }
                            }
                          }
                        </p>
                        <app-comment-reactions [comment]="comment" />
                        @if (store.isOwn(comment) || (store.canModerate() && !comment.deleted)) {
                          <div class="comment-actions">
                            @if (store.isOwn(comment)) {
                              <button
                                type="button"
                                class="link"
                                (click)="editing.set(comment.id)"
                                i18n-aria-label
                                aria-label="Edit your comment"
                                data-testid="comment-edit"
                              >
                                {{
                                  store.composition('edit:' + comment.id)
                                    ? text.resumeEdit
                                    : text.edit
                                }}
                              </button>
                            }
                            <button
                              i18n
                              type="button"
                              class="link"
                              [disabled]="store.isBusy(comment.id)"
                              (click)="pendingDelete.set({ kind: 'comment', comment })"
                              [attr.aria-label]="text.deleteBy(comment.author.name)"
                              data-testid="comment-delete"
                            >
                              Delete
                            </button>
                          </div>
                        }
                      }
                    </li>
                  }
                </ol>

                @if (thread.assignee; as assignee) {
                  <p class="comment-scope comment-assignee" data-testid="comment-assignee">
                    <ng-container i18n
                      >Assigned to
                      <span class="comment-author">{{
                        store.userId() === assignee.id ? text.you : assignee.name
                      }}</span></ng-container
                    >
                    @if (thread.assignedBy && thread.assignedBy.id !== assignee.id) {
                      &ngsp;<ng-container i18n
                        >by
                        {{
                          store.userId() === thread.assignedBy.id
                            ? text.youBy
                            : thread.assignedBy.name
                        }}</ng-container
                      >
                    }
                  </p>
                }

                @if (thread.status === 'Resolved') {
                  <p class="comment-scope">
                    @if (thread.resolvedBy; as by) {
                      <ng-container i18n>Resolved by {{ by.name }}</ng-container>
                    } @else {
                      <ng-container i18n>Resolved</ng-container>
                    }
                    @if (thread.resolvedAt) {
                      · {{ thread.resolvedAt | relativeTime }}
                    }
                  </p>
                }

                @if (assignError()?.thread === thread.id) {
                  <p class="comment-error" role="alert" data-testid="comment-assign-error">
                    {{ assignError()!.message }}
                  </p>
                }
                @if (assigning() === thread.id) {
                  <app-comment-assign
                    [documentId]="documentId()"
                    [me]="store.userId()"
                    (picked)="assign(thread, $event)"
                    (cancelled)="stopAssigning()"
                  />
                } @else if (replying() === thread.id) {
                  <app-comment-composer
                    [documentId]="documentId()"
                    [draftKey]="'reply:' + thread.id"
                    [send]="replySender(thread)"
                    [autofocus]="true"
                    i18n-label
                    label="Reply"
                    i18n-placeholder
                    placeholder="Reply. @ to mention someone."
                    i18n-submitLabel
                    submitLabel="Reply"
                    (cancelled)="replying.set(null)"
                    (sent)="replying.set(null)"
                  />
                } @else {
                  <div class="comment-thread-actions">
                    <button
                      type="button"
                      class="btn btn-ghost btn-sm"
                      (click)="replying.set(thread.id)"
                      data-testid="comment-reply"
                    >
                      {{ store.composition('reply:' + thread.id) ? text.resumeReply : text.reply }}
                    </button>
                    @if (thread.status === 'Open' && thread.canResolve) {
                      <button
                        i18n
                        type="button"
                        class="btn btn-ghost btn-sm"
                        [disabled]="store.isBusy(thread.id)"
                        (click)="store.resolve(thread)"
                        data-testid="comment-resolve"
                      >
                        Resolve
                      </button>
                    } @else if (thread.status === 'Resolved') {
                      <button
                        i18n
                        type="button"
                        class="btn btn-ghost btn-sm"
                        [disabled]="store.isBusy(thread.id)"
                        (click)="store.reopen(thread)"
                        data-testid="comment-reopen"
                      >
                        Reopen
                      </button>
                    }
                    @if (thread.assignee) {
                      <button
                        i18n
                        type="button"
                        class="btn btn-ghost btn-sm"
                        [disabled]="store.isBusy(thread.id)"
                        (click)="assign(thread, null)"
                        data-testid="comment-unassign"
                      >
                        Unassign
                      </button>
                    } @else {
                      <button
                        i18n
                        type="button"
                        class="btn btn-ghost btn-sm"
                        [disabled]="store.isBusy(thread.id)"
                        (click)="startAssigning(thread)"
                        data-testid="comment-assign"
                      >
                        Assign
                      </button>
                    }
                    @if (store.canDeleteThread(thread)) {
                      <button
                        i18n
                        type="button"
                        class="btn btn-ghost btn-sm ml-auto"
                        [disabled]="store.isBusy(thread.id)"
                        (click)="pendingDelete.set({ kind: 'thread', thread })"
                        data-testid="comment-thread-delete"
                      >
                        Delete thread
                      </button>
                    }
                  </div>
                }
              </li>
            } @empty {
              <li class="empty-state px-6 py-10" data-testid="comments-empty">
                <p class="empty-text">
                  @if (store.filter() === 'Open') {
                    <ng-container i18n
                      >No open comments. Select text and choose Comment, or start one on the whole
                      document.</ng-container
                    >
                  } @else {
                    <ng-container i18n>No resolved comments.</ng-container>
                  }
                </p>
              </li>
            }
          </ul>
          @if (store.nextCursor()) {
            <div class="flex justify-center pb-4">
              <button
                i18n
                type="button"
                class="btn btn-ghost btn-sm"
                (click)="store.loadMore()"
                data-testid="comments-more"
              >
                Show more
              </button>
            </div>
          }
        }
        @default {
          <div class="space-y-3 p-4" aria-hidden="true" data-testid="comments-loading">
            <div class="skeleton h-16 w-full"></div>
            <div class="skeleton h-16 w-full"></div>
          </div>
        }
      }
    }

    @if (pendingDelete(); as pending) {
      <app-confirm-dialog
        [title]="pending.kind === 'thread' ? text.deleteThread : text.deleteComment"
        [message]="pending.kind === 'thread' ? text.threadGoes : text.commentGoes"
        i18n-confirmLabel
        confirmLabel="Delete"
        [destructive]="true"
        (confirmed)="confirmDelete(pending)"
        (cancelled)="pendingDelete.set(null)"
      />
    }
  `,
})
export class CommentsPanelComponent {
  /** Words the template chooses between. */
  readonly counted = counted;
  readonly text = {
    open: $localize`:comment threads|:Open`,
    resolved: $localize`:comment threads|:Resolved`,
    threadBy: (person: string) => $localize`Thread by ${person}:person:`,
    show: (quote: string) => $localize`Show in the document: ${quote}:quote:`,
    deleteBy: (person: string) => $localize`Delete the comment by ${person}:person:`,
    resumeEdit: $localize`Resume edit`,
    edit: $localize`Edit`,
    you: $localize`you`,
    youBy: $localize`:who did it, after "by"|:you`,
    resumeReply: $localize`Resume reply`,
    reply: $localize`Reply`,
    deleteThread: $localize`Delete this thread?`,
    deleteComment: $localize`Delete this comment?`,
    threadGoes: $localize`The thread and every reply go, and its text is no longer marked.`,
    commentGoes: $localize`The comment shows as deleted in its thread.`,
  };
  readonly store = inject(CommentsStore);
  private readonly documentApi = inject(EDITOR_DOCUMENT_API);
  private readonly workspaces = inject(WorkspaceService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly documentId = input.required<string>();

  readonly statuses: CommentThreadStatus[] = ['Open', 'Resolved'];
  readonly editing = signal<string | null>(null);
  readonly replying = signal<string | null>(null);
  readonly assigning = signal<string | null>(null);
  /** Why the last assignment failed, on its thread (the route is quiet: this says it). */
  readonly assignError = signal<{ thread: string; message: string } | null>(null);
  readonly pendingDelete = signal<PendingDelete | null>(null);
  readonly parts = bodyParts;

  readonly sendDraft = (body: string) => this.store.submitDraft(body);
  private readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  constructor() {
    this.store.watch(true);
    inject(DestroyRef).onDestroy(() => this.store.watch(false));
    // The current thread's card comes into view (a click on its text, a deep link).
    afterRenderEffect(() => {
      const id = this.store.active();
      if (!id || this.store.state() !== 'ready') return;
      // Thread IDs are UUIDs (the store only takes those), so they go into the selector as they are.
      const card = this.host.nativeElement.querySelector(`[data-thread-id="${id}"]`);
      card?.scrollIntoView?.({ block: 'nearest', behavior: scrollBehavior() });
    });
  }

  replySender(thread: CommentThread): (body: string) => Promise<string | null> {
    return (body) => this.store.reply(thread, body);
  }

  editSender(comment: Comment): (body: string) => Promise<string | null> {
    return (body) => this.store.edit(comment, body);
  }

  startAssigning(thread: CommentThread): void {
    this.replying.set(null);
    this.assignError.set(null);
    this.assigning.set(thread.id);
  }

  stopAssigning(): void {
    this.assigning.set(null);
    this.assignError.set(null);
  }

  /** Assigns the thread (or takes the assignment off); the picker stays open with the reason when it fails. */
  async assign(thread: CommentThread, userId: string | null): Promise<void> {
    const error = await this.store.assign(thread, userId);
    this.assignError.set(error ? { thread: thread.id, message: error } : null);
    if (!error && this.assigning() === thread.id) {
      this.assigning.set(null);
      setTimeout(() =>
        this.host.nativeElement
          .querySelector<HTMLElement>(
            `[data-thread-id="${thread.id}"] [data-testid="comment-unassign"]`
          )
          ?.focus()
      );
    }
  }

  documentLink(id: string): string[] {
    return this.documentApi.scope === 'shared'
      ? ['/shared', 'd', id]
      : ['/w', this.slug(), 'd', id];
  }

  /** Arrow keys move between Open and Resolved, as in any radio group. */
  onFilterKey(event: KeyboardEvent): void {
    if (!['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(event.key)) return;
    event.preventDefault();
    const next: CommentThreadStatus = this.store.filter() === 'Open' ? 'Resolved' : 'Open';
    this.store.filter.set(next);
    setTimeout(() =>
      this.host.nativeElement
        .querySelector<HTMLElement>(`[data-testid="comments-filter-${next}"]`)
        ?.focus()
    );
  }

  confirmDelete(pending: PendingDelete): void {
    this.pendingDelete.set(null);
    if (pending.kind === 'thread') void this.store.deleteThread(pending.thread);
    else void this.store.deleteComment(pending.comment);
  }
}
