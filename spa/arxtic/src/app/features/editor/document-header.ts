import {
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { ActivatedRoute, Router } from '@angular/router';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { EMPTY, Observable, Subject, catchError, concatAll, defer, finalize, tap } from 'rxjs';
import { asProblem } from '@jagveerllc/platform/http';
import { DocumentsApiService } from '@/core/services/documents-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { ReviewBadgeComponent } from '@/features/reviews/review-badge';
import { ReviewDialogComponent } from '@/features/reviews/review-dialog';
import { MAX_TITLE_LENGTH, type DocumentDetail, type UpdateDocumentRequest } from '@/api/documents';
import type { DocumentReview } from '@/api/reviews';

/** The longest brief the API accepts. */
export const MAX_BRIEF_LENGTH = 2000;

type Field = 'title' | 'brief';

/**
 * The document's title and brief above its text. Editors change them in place: the title saves on Enter or when
 * it loses focus (Escape puts it back), the brief when it loses focus. Saved with `PUT documents/{id}`. When somebody
 * else changed it meanwhile, both versions show and the person picks one.
 *
 * Under them, its review (C12.2): the badge, who verified it and when, or when it is due and who owns it. Members
 * open the review dialog from it (also with `?review=open`, the reminder's link); guests see the line alone.
 * Editors of a document nobody reviews get a quiet button to start.
 */
@Component({
  selector: 'app-document-header',
  standalone: true,
  imports: [NgTemplateOutlet, RelativeTimePipe, ReviewBadgeComponent, ReviewDialogComponent],
  host: { class: 'editor-doc-header' },
  template: `
    @if (editable()) {
      <!-- The page's heading for screen readers; the field below edits it. -->
      <h1 class="sr-only">{{ title() || text.untitled }}</h1>
      <label i18n class="sr-only" for="document-title">Title</label>
      <textarea
        #titleInput
        id="document-title"
        class="editor-title"
        rows="1"
        i18n-placeholder
        placeholder="Untitled"
        [attr.maxlength]="maxTitle"
        [value]="title()"
        (input)="edit('title', $any($event.target).value)"
        (keydown)="onTitleKey($event)"
        (blur)="saveTitle()"
        data-testid="document-title"
      ></textarea>
      <ng-container *ngTemplateOutlet="changed; context: { $implicit: 'title' }" />
      @if (briefOpen() || brief() || theirs.brief()) {
        <label i18n class="sr-only" for="document-brief">Brief</label>
        <textarea
          #briefInput
          id="document-brief"
          class="editor-brief"
          rows="2"
          i18n-placeholder
          placeholder="What this document is for, and who reads it. Live sections and the assistant use it."
          [attr.maxlength]="maxBrief"
          [value]="brief()"
          (input)="edit('brief', $any($event.target).value)"
          (keydown.escape)="resetBrief()"
          (blur)="saveBrief()"
          data-testid="document-brief"
        ></textarea>
        <ng-container *ngTemplateOutlet="changed; context: { $implicit: 'brief' }" />
      } @else {
        <button
          i18n
          type="button"
          class="editor-add-brief"
          (click)="openBrief()"
          data-testid="add-brief"
        >
          Add a brief
        </button>
      }
    } @else {
      <h1 class="editor-title" data-testid="document-title">
        {{ document().title || text.untitled }}
      </h1>
      @if (document().brief; as text) {
        <p class="editor-brief" data-testid="document-brief">{{ text }}</p>
      }
    }
    @if (review(); as r) {
      @if (member()) {
        <button
          type="button"
          class="editor-review"
          aria-haspopup="dialog"
          (click)="openReview()"
          data-testid="document-review"
        >
          <ng-container *ngTemplateOutlet="line; context: { $implicit: r }" />
        </button>
      } @else {
        <p class="editor-review" data-testid="document-review">
          <ng-container *ngTemplateOutlet="line; context: { $implicit: r }" />
        </p>
      }
    } @else if (member() && editable() && !document().deletedAt) {
      <button
        type="button"
        class="editor-add-brief editor-review-start"
        aria-haspopup="dialog"
        (click)="openReview()"
        data-testid="review-start"
      >
        {{ workspaces.canManage() ? text.assign : text.verify }}
      </button>
    }
    <ng-template #changed let-field>
      @if (theirs[asField(field)](); as other) {
        <div class="notice notice-warning my-2" role="alert" data-testid="document-changed">
          <p>{{ field === 'title' ? text.titleChanged : text.briefChanged }}</p>
          <p class="mt-1 whitespace-pre-wrap font-medium">{{ other.value || text.empty }}</p>
          <div class="mt-2 flex gap-2">
            <button
              i18n
              type="button"
              class="btn btn-secondary btn-sm"
              (click)="useTheirs(field)"
              data-testid="use-theirs"
            >
              Use this one
            </button>
            <button
              i18n
              type="button"
              class="btn btn-ghost btn-sm"
              (click)="keepMine(field)"
              data-testid="keep-mine"
            >
              Keep mine
            </button>
          </div>
        </div>
      }
    </ng-template>
    <ng-template #line let-r>
      <app-review-badge [review]="r" />
      <span class="editor-review-text">
        @if (r.state === 'Verified') {
          <ng-container i18n>Verified {{ r.verifiedAt | relativeTime }}</ng-container>
          @if (r.verifiedBy; as person) {
            &ngsp;<ng-container i18n>by {{ person.name }}</ng-container>
          }
        } @else if (r.verifiedAt) {
          <ng-container i18n>Last verified {{ r.verifiedAt | relativeTime }}</ng-container>
          @if (r.owner; as person) {
            &ngsp;<ng-container i18n>· Owner: {{ person.name }}</ng-container>
          }
        } @else if (r.owner) {
          <ng-container i18n>Owner: {{ r.owner.name }}</ng-container>
        }
      </span>
      @if (r.changedSinceVerified) {
        <span i18n class="badge" data-testid="review-changed-badge">Edited since</span>
      }
    </ng-template>
    @if (reviewOpen()) {
      <app-review-dialog
        [documentId]="document().id"
        (changed)="reviewChanged($event)"
        (closed)="closeReview()"
      />
    }
  `,
})
export class DocumentHeaderComponent {
  /** Words the template chooses between. */
  readonly text = {
    assign: $localize`Assign a reviewer`,
    briefChanged: $localize`Somebody changed the brief while you were editing it. It now says:`,
    empty: $localize`(empty)`,
    titleChanged: $localize`Somebody renamed the document while you were editing its title. It's now called:`,
    untitled: $localize`Untitled`,
    verify: $localize`Verify document`,
  };
  private readonly api = inject(DocumentsApiService);
  private readonly route = inject(ActivatedRoute, { optional: true });
  private readonly router = inject(Router);
  readonly workspaces = inject(WorkspaceService);

  readonly document = input.required<DocumentDetail>();
  readonly editable = input(false);
  /** A member of the document's workspace (not a guest on the shared routes): they open the review. */
  readonly member = input(false);
  readonly saved = output<DocumentDetail>();
  /** Enter in the title: it is saved, and the page moves the focus on to the document's text. */
  readonly finished = output<void>();

  readonly review = computed(() => this.document().review ?? null);
  readonly reviewOpen = signal(false);

  readonly maxTitle = MAX_TITLE_LENGTH;
  readonly maxBrief = MAX_BRIEF_LENGTH;
  // A PUT returns both fields. Its response must never replace what the user is typing or has queued since.
  readonly draft = { title: signal<string | null>(null), brief: signal<string | null>(null) };
  private readonly pending = {
    title: signal<{ value: string } | null>(null),
    brief: signal<{ value: string } | null>(null),
  };
  /** What the document held when the person started, or has held since a save of theirs. */
  private readonly base = { title: '', brief: '' };
  /** A conflict invalidates all the edits queued against the previous value of that field. */
  private readonly generation = { title: 0, brief: 0 };
  /** What somebody else made of a field meanwhile, until the person has chosen. */
  readonly theirs = {
    title: signal<{ value: string } | null>(null),
    brief: signal<{ value: string } | null>(null),
  };
  private readonly writes = new Subject<Observable<DocumentDetail>>();
  private readonly destroyRef = inject(DestroyRef);
  readonly title = computed(
    () => this.draft.title() ?? this.pending.title()?.value ?? this.document().title
  );
  readonly brief = computed(
    () => this.draft.brief() ?? this.pending.brief()?.value ?? this.document().brief ?? ''
  );
  readonly unsaved = computed(() => {
    // The page's save indicator can read this before the header's first input binding.
    const title = this.draft.title();
    const brief = this.draft.brief();
    return (
      !!this.pending.title() ||
      !!this.pending.brief() ||
      (title !== null && title !== this.document().title) ||
      (brief !== null && brief !== (this.document().brief ?? ''))
    );
  });
  readonly briefOpen = signal(false);

  private readonly titleInput = viewChild<ElementRef<HTMLTextAreaElement>>('titleInput');
  private readonly briefInput = viewChild<ElementRef<HTMLTextAreaElement>>('briefInput');

  constructor() {
    // Send in blur order, including an edit back to a field's original value while its first PUT is pending.
    this.writes.pipe(concatAll()).subscribe();
    this.destroyRef.onDestroy(() => this.writes.complete());
    // The reminder's link (C23.1): `?review=open` opens the review for members.
    const wanted = signal(false);
    this.route?.queryParamMap
      .pipe(takeUntilDestroyed())
      .subscribe((params) => wanted.set(params.get('review') === 'open'));
    effect(() => {
      if (wanted() && this.member()) {
        untracked(() => {
          wanted.set(false);
          this.reviewOpen.set(true);
        });
      }
    });
  }

  openReview(): void {
    this.reviewOpen.set(true);
  }

  closeReview(): void {
    this.reviewOpen.set(false);
    // Leaves the deep link, so going back to the page doesn't open it again.
    if (this.route?.snapshot.queryParamMap.get('review')) {
      void this.router.navigate([], {
        relativeTo: this.route,
        queryParams: { review: null },
        queryParamsHandling: 'merge',
        replaceUrl: true,
      });
    }
  }

  reviewChanged(review: DocumentReview | null): void {
    this.saved.emit({ ...this.document(), review });
  }

  onTitleKey(event: KeyboardEvent): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      this.titleInput()?.nativeElement.blur();
      this.finished.emit();
    } else if (event.key === 'Escape') {
      event.preventDefault();
      this.draft.title.set(null);
      this.titleInput()?.nativeElement.blur();
    }
  }

  /** The template passes a plain string. */
  readonly asField = (field: string) => field as Field;

  edit(field: Field, value: string): void {
    if (this.draft[field]() === null && !this.pending[field]())
      this.base[field] = this.document()[field] ?? '';
    this.draft[field].set(value);
  }

  useTheirs(field: Field): void {
    this.theirs[field].set(null);
    this.draft[field].set(null);
  }

  keepMine(field: Field): void {
    this.theirs[field].set(null);
    if (field === 'title') this.saveTitle();
    else this.saveBrief();
  }

  saveTitle(): void {
    if (this.draft.title() === null || this.theirs.title() || !this.editable()) return;
    const title =
      this.title().replace(/\s+/g, ' ').trim().slice(0, MAX_TITLE_LENGTH) || $localize`Untitled`;
    this.save('title', title);
  }

  openBrief(): void {
    this.briefOpen.set(true);
    setTimeout(() => this.briefInput()?.nativeElement.focus());
  }

  resetBrief(): void {
    this.draft.brief.set(null);
    this.briefInput()?.nativeElement.blur();
  }

  saveBrief(): void {
    this.briefOpen.set(false);
    if (this.draft.brief() === null || this.theirs.brief() || !this.editable()) return;
    // An empty brief clears it (C12).
    this.save('brief', this.brief().trim().slice(0, MAX_BRIEF_LENGTH));
  }

  private save(field: Field, value: string): void {
    const pending = this.pending[field];
    const draft = this.draft[field];
    draft.set(null);
    if (value === (pending()?.value ?? this.document()[field] ?? '')) return;
    const write = { value };
    const generation = this.generation[field];
    pending.set(write);
    // Capture the workspace and document now, even if the preceding request is still in flight.
    const { id } = this.document();
    const request: UpdateDocumentRequest = { [field]: value };
    const update = this.api.update(id, request);
    this.writes.next(
      defer(() => {
        if (generation !== this.generation[field]) return EMPTY;
        // Known only now: the write before this one may have failed.
        request[field === 'title' ? 'previousTitle' : 'previousBrief'] = this.base[field];
        return update;
      }).pipe(
        tap((document) => {
          this.base[field] = document[field] ?? '';
          if (!this.destroyRef.destroyed && document.id === this.document().id)
            this.saved.emit(document);
        }),
        catchError((error: unknown) => {
          // The error interceptor explains the failure. Keep the text for a retry unless a newer edit replaced it.
          if (pending() === write && draft() === null) draft.set(value);
          const problem = asProblem(error) as { type?: string; current?: string | null } | null;
          if (problem?.type === 'document-changed') {
            this.generation[field]++;
            if (draft() === null) draft.set(pending()?.value ?? value);
            pending.set(null);
            const current = problem.current ?? '';
            this.base[field] = current;
            if (draft() === current) draft.set(null);
            else this.theirs[field].set({ value: current });
            if (!this.destroyRef.destroyed && this.document().id === id)
              this.saved.emit({ ...this.document(), [field]: current });
          }
          return EMPTY;
        }),
        finalize(() => {
          if (pending() === write) pending.set(null);
        })
      )
    );
  }
}
