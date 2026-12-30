import {
  Component,
  DestroyRef,
  ElementRef,
  Injector,
  afterNextRender,
  afterRenderEffect,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink, Scroll } from '@angular/router';
import {
  Observable,
  Subject,
  filter,
  finalize,
  firstValueFrom,
  forkJoin,
  map,
  merge,
  switchMap,
  take,
  timer,
} from 'rxjs';
import { Extension, type Editor } from '@tiptap/core';
import { isChangeOrigin } from '@tiptap/extension-collaboration';
import type { Transaction } from '@tiptap/pm/state';
import { isUuid, type SuggestRefusal } from '@arxtic/doc-core';
import { DocumentsApiService } from '@/core/services/documents-api';
import { AuthService, DeviceDrafts } from '@jagveerllc/platform/auth';
import {
  ConfirmDialogComponent,
  CopyField,
  ToastService,
  scrollBehavior,
} from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ProjectsStore } from '@/features/projects/projects.store';
import { type DocumentAccess, type DocumentDetail } from '@/api/documents';
import {
  COLLAB_PROVIDER_FACTORY,
  CollabSession,
  RESUME_GRACE_MS,
  type TokenAccess,
} from './collab/collab-session';
import { KeptEdits } from './collab/kept-edits';
import { DocumentEditorDirective } from './document-editor.directive';
import { DocumentHeaderComponent } from './document-header';
import { countWords, outlineOf, type OutlineEntry } from './document-io';
import { CommentsApiService } from './comments/comments-api';
import { CommentsStore } from './comments/comments.store';
import { AssistantStore } from './assistant/assistant.store';
import { EditorApiService, type CollabToken } from './editor-api';
import { EDITOR_DOCUMENT_API } from './editor-document-api';
import { createDocumentEditor } from './editor-setup';
import type { EmojiItem } from './extensions/emoji';
import { imageFiles, type UploadedImage } from './extensions/image-upload';
import { abortable, matchItems, type MentionItem } from './extensions/mention';
import { SLASH_ITEMS, SUGGESTER_SLASH_ITEMS, type SlashItem } from './extensions/slash-command';
import { FindBarComponent } from './find-bar';
import { EditorIconComponent } from './icons';
import { LiveLayerComponent } from './live-sections/live-layer';
import { EmbedPickerComponent } from './embeds/embed-picker';
import { WhiteboardEditorComponent } from './whiteboard/whiteboard-editor';
import { EmbedsStore } from './embeds/embeds.store';
import { LiveValuesComponent } from './values/live-values';
import { LiveSectionsStore } from './live-sections/live-sections.store';
import { findPatchableBlock } from './changes/suggestion-blocks';
import { CommentMenuComponent } from './menus/comment-menu';
import { LinkEditorComponent } from './menus/link-editor';
import { SelectionMenuComponent } from './menus/selection-menu';
import { SuggestionMenu, SuggestionMenuComponent, type MenuItem } from './menus/suggestion-menu';
import { EDITOR_EDITABLE } from './node-views/editable';
import { ImageCache } from './node-views/image-cache';
import { OpenDrafts } from './open-drafts';
import { DocumentOutlineComponent } from './outline';
import { EditorSidePanelComponent, type PanelTab } from './panel/side-panel';
import { PresenceComponent, SaveStatusComponent } from './presence';
import { RestrictedMarkComponent } from '@/features/sharing/restricted-mark';
import { DocumentSharingComponent } from '@/features/sharing/share-dialog';
import { StarButtonComponent } from '@/features/projects/star-button';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import { captureScrollAnchor } from './scroll-anchor';
import { DocumentMenuComponent } from './toolbar/document-menu';
import { EditorToolbarComponent } from './toolbar/editor-toolbar';
import { ModeSwitchComponent, type EditorMode } from './toolbar/mode-switch';
import { moveSuggestion, suggestionSize } from './extensions/suggesting-mode';
import { visit } from '@/shared/utils/visits';
import { ApiService } from '@/core/services/api.service';
import { openSectionsAround } from './node-views/open-sections';

type Phase = 'loading' | 'ready' | 'missing' | 'error';

/** What the page says when suggesting mode can't make a change (doc-core's refusals, C20.2). */
export const SUGGEST_REFUSALS: Record<SuggestRefusal, string> = {
  'inside-other-suggestion': $localize`That text is part of someone else's suggestion. Accept or reject it first, or change text outside it.`,
  'live-section-structure': $localize`Live sections can't be added, removed or moved in a suggestion.`,
  unsupported: $localize`That change can't be made as a suggestion.`,
};
/** ...and what it adds for someone who can edit, when that would help. */
export const EDIT_INSTEAD = $localize`Switch to Editing to make it.`;
/** What the page says when Suggesting couldn't start (the error itself is shown as a toast). */
export const SUGGEST_NOT_STARTED = $localize`Suggesting didn't start, so you're still editing: your changes go straight into the document.`;
/** ...to someone who can only suggest. */
export const SUGGEST_NOT_STARTED_READING = $localize`Suggesting didn't start, so you're reading for now. Choose Suggesting to try again.`;
const NO_IMAGES = $localize`Only people who can edit this document can add images.`;
/** How long the hint stays. */
const HINT_MS = 6000;
/** After a remote change shrank the held suggestion, its status is read this many times, this far apart. */
const HELD_CHECKS = 4;
const HELD_CHECK_MS = 1500;
/**
 * A new suggestion that couldn't be had (the API's per-user limit, an unreachable collab service) is asked for again
 * after the answer's `Retry-After`, else after this, doubling up to the cap, for as long as the person suggests.
 */
const RENEW_RETRY_MS = 2000;
const RENEW_RETRY_MAX_MS = 60_000;

/** A token's `acc` as the API names the level (C16). */
const LEVELS: Record<TokenAccess, DocumentAccess> = {
  view: 'View',
  comment: 'Comment',
  suggest: 'Suggest',
  edit: 'Edit',
};

/** A session waiting to take over from the shown one (see `replaceSession`). */
interface PendingSwap {
  session: CollabSession;
  editor: Editor | null;
  cancel: () => void;
}

interface PanelPrefs {
  panel: boolean;
  tab: PanelTab;
  outline: boolean;
}

const PREFS_KEY = 'arxtic.editorPanels';
/** From here up the side panel and the outline sit beside the document; below, they cover it. */
const WIDE_QUERY = '(min-width: 80rem)';
/** Below `sm`. */
const PHONE_QUERY = '(width < 40rem)';
const STATS_DELAY_MS = 300;
const MENTION_LIMIT = 5;

/**
 * `/w/:slug/d/:docId`: the collaborative editor. A top bar (breadcrumb, save state, people, panels),
 * the toolbar, the document with its title and brief, and the right panel. Edit access gets the editing tools, and
 * Suggest access most of them, for suggestions only;
 * View and Comment access (and a document in the trash) read the live document, with no caret of their own.
 */
@Component({
  selector: 'app-editor-page',
  standalone: true,
  imports: [
    RouterLink,
    CommentMenuComponent,
    ConfirmDialogComponent,
    CopyField,
    DocumentEditorDirective,
    DocumentHeaderComponent,
    DocumentMenuComponent,
    DocumentOutlineComponent,
    EditorIconComponent,
    EditorSidePanelComponent,
    EditorToolbarComponent,
    EmbedPickerComponent,
    LiveValuesComponent,
    FindBarComponent,
    WhiteboardEditorComponent,
    LinkEditorComponent,
    LiveLayerComponent,
    ModeSwitchComponent,
    PresenceComponent,
    RestrictedMarkComponent,
    SaveStatusComponent,
    SelectionMenuComponent,
    DocumentSharingComponent,
    StarButtonComponent,
    SuggestionMenuComponent,
  ],
  providers: [
    ImageCache,
    LiveSectionsStore,
    EmbedsStore,
    CommentsApiService,
    CommentsStore,
    AssistantStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(false) },
    OpenDrafts,
  ],
  host: {
    class: 'editor-page',
    '(window:beforeunload)': 'onBeforeUnload($event)',
    '(document:visibilitychange)': 'onVisibility()',
    '(document:keydown)': 'onKeydown($event)',
  },
  template: `
    @switch (phase()) {
      @case ('loading') {
        <div class="flex justify-center py-24" data-testid="editor-loading">
          <span role="status"
            ><span class="spinner text-accent-fg" aria-hidden="true"></span
            ><span class="sr-only" i18n>Loading</span></span
          >
        </div>
      }
      @case ('missing') {
        <div class="page">
          <div class="panel empty-state" data-testid="editor-missing">
            <h2 i18n class="empty-title">Document not found</h2>
            <p i18n class="empty-text">
              It may have been deleted for good, or you don't have access to it.
            </p>
            <a
              i18n
              [routerLink]="shared ? '/shared' : ['/w', slug()]"
              class="btn btn-secondary mt-6"
              >Back to home</a
            >
          </div>
        </div>
      }
      @case ('error') {
        <div class="page">
          <div class="panel empty-state" data-testid="editor-error">
            <h2 i18n class="empty-title">The document can't be opened</h2>
            <p i18n class="empty-text">
              Something went wrong on the way. Check your connection and try again.
            </p>
            <button i18n type="button" class="btn btn-secondary mt-6" (click)="open(docId())">
              Try again
            </button>
          </div>
        </div>
      }
      @case ('ready') {
        @if (document(); as doc) {
          @if (session(); as s) {
            @if (editor(); as ed) {
              <div
                class="editor-shell"
                #shell
                [class.has-panel]="panelOpen()"
                [class.has-outline]="outlineOpen()"
              >
                <header class="editor-header" #header>
                  <div class="editor-topbar" #topbar>
                    <nav class="editor-crumbs" i18n-aria-label aria-label="Breadcrumb">
                      @if (shared) {
                        <a i18n routerLink="/shared" data-testid="crumb-shared">Shared with me</a>
                      } @else if (projectName(); as name) {
                        <a
                          [routerLink]="['/w', slug(), 'projects', doc.projectId]"
                          class="truncate"
                          >{{ name }}</a
                        >
                      } @else {
                        <a i18n [routerLink]="['/w', slug()]">Home</a>
                      }
                      <span aria-hidden="true">/</span>
                      <span class="truncate text-fg-2" data-testid="crumb-title">{{
                        doc.title || untitled
                      }}</span>
                      @if (doc.restricted) {
                        <app-restricted-mark />
                      }
                    </nav>
                    @if (doc.deletedAt) {
                      <span i18n class="badge badge-warning">In the trash</span>
                    } @else if (writable()) {
                      <app-mode-switch
                        [mode]="mode()"
                        [canEdit]="canChange()"
                        [busy]="modeBusy()"
                        (changed)="setMode($event)"
                      />
                    } @else if (doc.access === 'Comment') {
                      <span class="badge" data-testid="comment-only" i18n>Can comment</span>
                    } @else {
                      <span class="badge" data-testid="view-only" i18n>View only</span>
                    }
                    <app-save-status
                      [state]="s.saveState()"
                      [readOnly]="!editable()"
                      [unsaved]="unsaved()"
                      [kept]="kept()"
                    />
                    <app-presence [peers]="s.peers()" />
                    <div class="editor-topbar-actions">
                      @if (!shared) {
                        <!-- On phones the star is in the More menu: the bar has no room for it. -->
                        <app-star-button class="max-sm:hidden" [document]="doc" />
                        <button
                          type="button"
                          class="btn btn-secondary btn-sm mr-1"
                          aria-haspopup="dialog"
                          (click)="sharing.set(true)"
                          data-testid="share-button"
                        >
                          <svg
                            fill="none"
                            viewBox="0 0 24 24"
                            stroke="currentColor"
                            stroke-width="1.6"
                            aria-hidden="true"
                          >
                            <path
                              stroke-linecap="round"
                              stroke-linejoin="round"
                              d="M7.217 10.907a2.25 2.25 0 100 2.186m0-2.186c.18.324.283.696.283 1.093s-.103.77-.283 1.093m0-2.186l9.566-5.314m-9.566 7.5l9.566 5.314m0 0a2.25 2.25 0 103.935 2.186 2.25 2.25 0 00-3.935-2.186zm0-12.814a2.25 2.25 0 103.933-2.185 2.25 2.25 0 00-3.933 2.185z"
                            />
                          </svg>
                          <span i18n class="max-sm:sr-only">Share</span>
                        </button>
                      }
                      <button
                        #outlineButton
                        type="button"
                        class="btn btn-ghost btn-icon btn-sm"
                        i18n-aria-label
                        aria-label="Outline"
                        i18n-title
                        title="Outline and word count"
                        [attr.aria-pressed]="outlineOpen()"
                        (click)="toggleOutline()"
                        data-testid="toggle-outline"
                      >
                        <app-editor-icon name="outline" />
                      </button>
                      <button
                        type="button"
                        class="btn btn-ghost btn-icon btn-sm"
                        i18n-aria-label
                        aria-label="Find"
                        i18n-title
                        title="Find (Mod+F)"
                        [attr.aria-pressed]="findOpen()"
                        (click)="openFind()"
                        data-testid="open-find"
                      >
                        <app-editor-icon name="search" />
                      </button>
                      <app-document-menu
                        [document]="doc"
                        [editor]="ed"
                        [editing]="canChange() && editing()"
                        (changed)="onChanged($event)"
                      />
                      <button
                        type="button"
                        class="btn btn-ghost btn-icon btn-sm"
                        i18n-aria-label
                        aria-label="Panel"
                        i18n-title
                        title="Changes, comments, sources and history"
                        [attr.aria-pressed]="panelOpen()"
                        (click)="openPanel()"
                        data-testid="toggle-panel"
                      >
                        <app-editor-icon name="panel" />
                      </button>
                    </div>
                  </div>
                  @if (editing()) {
                    <app-editor-toolbar
                      [editor]="ed"
                      [images]="canChange()"
                      (pickImage)="pickImage()"
                      (openLink)="openLink()"
                    />
                  }
                  @if (findOpen()) {
                    <app-find-bar
                      [editor]="ed"
                      [editable]="editable()"
                      (closed)="findOpen.set(false)"
                    />
                  }
                  @if (suggestHint(); as hint) {
                    <div
                      class="notice notice-info editor-connection-notice"
                      role="status"
                      data-testid="suggest-refused"
                    >
                      <p>{{ hint }}</p>
                    </div>
                  }
                  @if (s.lost().length) {
                    <div
                      class="notice notice-warning editor-connection-notice"
                      role="alert"
                      data-testid="lost-text"
                    >
                      <p i18n>
                        Some of what you wrote isn't in the document: somebody changed that part
                        meanwhile, or you can't write there any more. You can copy it here:
                      </p>
                      <app-copy-field
                        block
                        class="mt-2 max-h-60 overflow-y-auto"
                        i18n-label
                        label="Your text"
                        [text]="
                          s.lost().join(
                            '

'
                          )
                        "
                        testId="lost"
                      />
                      <button
                        i18n
                        type="button"
                        class="btn btn-secondary btn-sm mt-2"
                        (click)="s.dismissLost()"
                        data-testid="lost-dismiss"
                      >
                        Discard this text
                      </button>
                    </div>
                  }
                  @if (s.saveState() === 'removed') {
                    <div
                      class="notice notice-danger editor-connection-notice"
                      role="alert"
                      data-testid="access-removed"
                    >
                      <p>
                        <ng-container i18n
                          ><strong>Access removed.</strong> You no longer have access to this
                          document.</ng-container
                        >&ngsp;
                        <button i18n type="button" class="link" (click)="s.retry()">
                          Try again
                        </button>
                      </p>
                    </div>
                  } @else if (s.saveState() === 'denied') {
                    <div
                      class="notice notice-danger editor-connection-notice"
                      role="alert"
                      data-testid="connection-denied"
                    >
                      <p>
                        <ng-container i18n
                          >This document refused the connection. You may no longer have access to
                          it.</ng-container
                        >&ngsp;
                        <button i18n type="button" class="link" (click)="s.retry()">
                          Try again
                        </button>
                      </p>
                    </div>
                  } @else if (s.changeRefused()) {
                    <div
                      class="notice notice-danger editor-connection-notice"
                      role="alert"
                      data-testid="change-refused"
                    >
                      @if (s.refusal() === 'malformed-text') {
                        <p i18n>
                          Your last change holds text the document can't store (a broken character),
                          so editing stopped. Reloading the page drops the change that wasn't saved;
                          copy anything you want to keep first.
                        </p>
                      } @else if (s.refusal() === 'not-a-suggestion') {
                        <p i18n>
                          You can suggest changes here, and your last change wasn't a suggestion, so
                          it wasn't saved and editing stopped. Reloading the page drops it; copy
                          anything you want to keep first.
                        </p>
                      } @else {
                        <p i18n>
                          Your last change is too large to save (a change can be at most 2 MiB, and
                          a document 20,000 blocks or 8 MiB), so editing stopped. Reloading the page
                          drops the change that wasn't saved; copy anything you want to keep first.
                        </p>
                      }
                    </div>
                  } @else if (s.busy()) {
                    <div
                      class="notice notice-warning editor-connection-notice"
                      role="status"
                      data-testid="connection-busy"
                    >
                      <p i18n>
                        Too many connections or attempts just now. Trying again shortly; your
                        changes stay in this tab.
                      </p>
                    </div>
                  } @else if (s.tooLarge()) {
                    <div
                      class="notice notice-warning editor-connection-notice"
                      role="status"
                      data-testid="document-too-large"
                    >
                      <p i18n>
                        This document is over the size limit (20,000 blocks or 8 MiB), so it's
                        read-only for everyone. Restoring an earlier version from History makes it
                        editable again.
                      </p>
                    </div>
                  }
                </header>
                <div class="editor-body">
                  @if (outlineOpen()) {
                    <app-document-outline
                      [entries]="outline()"
                      [words]="words()"
                      [current]="currentHeading()"
                      (selected)="goTo($event)"
                      (closed)="toggleOutline(false); outlineButton.focus()"
                    />
                  }
                  <div class="editor-column">
                    <article class="editor-paper" [attr.aria-busy]="!s.loaded()">
                      <app-document-header
                        [document]="doc"
                        [editable]="canChange() && editable()"
                        [member]="!shared"
                        (saved)="onChanged($event)"
                        (finished)="ed.commands.focus('start')"
                      />
                      @if (!s.loaded()) {
                        <div class="space-y-3 py-2" aria-hidden="true">
                          <div class="skeleton h-4 w-11/12"></div>
                          <div class="skeleton h-4 w-9/12"></div>
                          <div class="skeleton h-4 w-10/12"></div>
                        </div>
                      }
                      <div
                        appDocumentEditor
                        [editor]="ed"
                        class="editor-host"
                        [class.is-loading]="!s.loaded()"
                        [class.is-accepted-view]="hideSuggestions()"
                        (click)="onEditorClick($event)"
                        data-testid="editor"
                      ></div>
                    </article>
                  </div>
                  @if (panelOpen()) {
                    <app-editor-side-panel
                      [documentId]="doc.id"
                      [editor]="ed"
                      [editable]="canChange()"
                      [member]="!shared"
                      [(tab)]="panelTab"
                      [(version)]="wantedVersion"
                      (closed)="togglePanel(false)"
                    />
                  }
                </div>
                @if (editable()) {
                  <!-- One set per editor: the selection menu registers its plugin on the editor it starts with. -->
                  @for (current of [ed]; track current) {
                    <app-selection-menu [editor]="current" (openLink)="openLink()" />
                  }
                  <app-suggestion-menu [menu]="slashMenuView" testId="slash-menu" />
                  <app-suggestion-menu [menu]="mentionMenuView" testId="mention-menu" />
                  <app-suggestion-menu [menu]="emojiMenuView" testId="emoji-menu" />
                } @else if (comments.canComment()) {
                  @for (current of [ed]; track current) {
                    <app-comment-menu [editor]="current" />
                  }
                }
                @if (linkOpen()) {
                  <app-link-editor [editor]="ed" (close)="linkOpen.set(false)" />
                }
                <app-live-layer
                  [editor]="ed"
                  [document]="doc"
                  (openChanges)="panelTab.set('changes'); togglePanel(true)"
                />
                <app-embed-picker [editor]="ed" />
                <app-live-values [editor]="ed" />
                <app-whiteboard-editor [editor]="ed" />
              </div>
            }
          }
        }
      }
    }
    @if (leaveDecision(); as decision) {
      <app-confirm-dialog
        title="Leave this document?"
        i18n-title
        [message]="leaveMessage()"
        confirmLabel="Leave anyway"
        i18n-confirmLabel
        cancelLabel="Stay"
        i18n-cancelLabel
        (confirmed)="decision.next(true)"
        (cancelled)="decision.next(false)"
      />
    }
    @if (sharing()) {
      @if (document(); as doc) {
        <app-document-sharing
          [documentId]="doc.id"
          [documentTitle]="doc.title"
          (restricted)="setRestricted(doc, $event)"
          (closed)="sharing.set(false)"
        />
      }
    }
    <input
      #imageInput
      type="file"
      class="hidden"
      accept="image/png,image/jpeg,image/gif,image/webp"
      multiple
      (change)="onImagesChosen($event)"
      data-testid="image-input"
    />
  `,
})
export class EditorPageComponent {
  readonly untitled = $localize`Untitled`;
  private readonly documentApi = inject(EDITOR_DOCUMENT_API);
  /** Word imports, duplicates, stars and visits: the workspace's routes (never on the shared ones). */
  private readonly documentsApi = inject(DocumentsApiService);
  private readonly api = inject(EditorApiService);
  private readonly workspaceApi = inject(ApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly projects = inject(ProjectsStore);
  private readonly router = inject(Router);
  private readonly toast = inject(ToastService);
  private readonly auth = inject(AuthService);
  private readonly drafts = inject(DeviceDrafts);
  private readonly injector = inject(Injector);
  private readonly images = inject(ImageCache);
  private readonly embeds = inject(EmbedsStore);
  private readonly editableNow = inject(EDITOR_EDITABLE);
  private readonly openDrafts = inject(OpenDrafts);
  private readonly createProvider = inject(COLLAB_PROVIDER_FACTORY);
  private readonly route = inject(ActivatedRoute, { optional: true });
  private readonly live = inject(LiveSectionsStore);
  readonly comments = inject(CommentsStore);
  /** The Assistant tab's conversation: kept here, so another tab or a closed panel doesn't end it. */
  private readonly assistant = inject(AssistantStore);
  /** The star in the top bar, and the sidebar's list it keeps current. */
  private readonly starred = inject(StarredDocumentsStore);

  /** The `:docId` route parameter. */
  readonly docId = input.required<string>();

  readonly phase = signal<Phase>('loading');
  readonly document = signal<DocumentDetail | null>(null);
  readonly session = signal<CollabSession | null>(null);
  readonly editor = signal<Editor | null>(null);
  private readonly documentHeader = viewChild(DocumentHeaderComponent);
  readonly leaveDecision = signal<Subject<boolean> | null>(null);
  readonly leaveMessage = computed(() =>
    this.openDrafts.any()
      ? $localize`A whiteboard or a diagram is still open. If you leave now, what you changed in it will be lost.`
      : this.comments.hasDrafts()
        ? $localize`If you leave now, unsent comments and any unsaved changes will be lost.`
        : this.kept()
          ? $localize`Your latest changes are only on this device. They are added when you open this document here again with a connection.`
          : $localize`Some changes have not been saved. If you leave now, you may lose them.`
  );
  /** Everything that isn't saved is on this device: nothing waits in a field, a whiteboard or a diagram. */
  readonly kept = computed(
    () =>
      !!this.session()?.keptOnDevice() &&
      !this.documentHeader()?.unsaved() &&
      !this.openDrafts.any()
  );
  readonly unsaved = computed(() => {
    const session = this.session();
    // Hocuspocus also counts the initial handshake as an outstanding change, even for readers.
    return (
      this.openDrafts.any() ||
      !!this.documentHeader()?.unsaved() ||
      (!!session?.loaded() && !session.user.readOnly && session.hasUnsavedChanges())
    );
  });
  private readonly pending = computed(() => this.unsaved() || this.comments.hasDrafts());
  private readonly unsaved$ = toObservable(this.pending);

  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');
  /** A guest's page (`/shared/d/:docId`): no workspace around the document. */
  readonly shared = this.documentApi.scope === 'shared';
  readonly projectName = computed(() => {
    const document = this.document();
    return document ? this.projects.nameOf(document.projectId) : null;
  });
  /** What the person may write in the document: anything, suggestions only, or nothing. */
  private readonly writes = computed(() => writesWith(this.document(), this.session()));
  /** Edit access, the document not in the trash, and a token that allows editing: changes through the API too. */
  readonly canChange = computed(() => this.writes() === 'Edit');
  /**
   * The collab service takes their changes, or at least their suggestions: not while the document is over its size limit
   * (a restore still works), nor after it refused a change.
   */
  readonly writable = computed(
    () => !!this.writes() && !this.session()?.tooLarge() && !this.session()?.changeRefused()
  );
  /** ...and the person isn't just viewing (the mode switch). Who can only suggest does so in suggesting mode. */
  readonly editable = computed(
    () =>
      this.writable() &&
      (this.mode() === 'suggesting' || (this.mode() === 'editing' && this.canChange()))
  );
  /**
   * Editable now: they may write, and the document has arrived. Until the first sync the local copy is empty, and
   * anything done to it (an import, an image, a toolbar command) would merge at the top of the real document.
   */
  readonly editing = computed(() => this.editable() && !!this.session()?.loaded());
  /** Viewers, and anyone in viewing mode, read the accepted view: pending suggestions are hidden. Commenters see them. */
  readonly hideSuggestions = computed(
    () => this.document()?.access === 'View' || this.mode() === 'viewing'
  );

  /** Editing, suggesting (C20) or viewing; the switch is there for people who can edit or suggest. */
  readonly mode = signal<EditorMode>('editing');
  /** Suggesting mode is starting: the API gives the person's suggestion first. */
  readonly modeBusy = signal(false);
  /** Why the last change wasn't made in suggesting mode; it goes after a few seconds. */
  readonly suggestHint = signal<string | null>(null);
  /** The person's suggestion while they suggest (C20.4). */
  private suggestionId: string | null = null;
  /** The API has listed it as pending: when it stops, it may have been resolved. */
  private heldListed = false;
  /** The person's suggestion is being asked for again. */
  private renewing = false;
  private heldTimer: ReturnType<typeof setTimeout> | null = null;
  /**
   * The held suggestion is known to be resolved: a new one is asked for once the person writes under it, not before,
   * so a person who stops suggesting after a resolve costs no request (C20.4).
   */
  private heldResolved = false;
  private renewAttempts = 0;
  private renewTimer: ReturnType<typeof setTimeout> | null = null;
  private hintTimer: ReturnType<typeof setTimeout> | null = null;

  readonly slashMenu = new SuggestionMenu<SlashItem>($localize`Insert block`);
  readonly mentionMenu = new SuggestionMenu<MentionItem>($localize`Mention`);
  readonly emojiMenu = new SuggestionMenu<EmojiItem>($localize`Emoji`);
  readonly slashMenuView = this.slashMenu as unknown as SuggestionMenu<MenuItem>;
  readonly mentionMenuView = this.mentionMenu as unknown as SuggestionMenu<MenuItem>;
  readonly emojiMenuView = this.emojiMenu as unknown as SuggestionMenu<MenuItem>;

  readonly findOpen = signal(false);
  readonly linkOpen = signal(false);
  /** The share dialog is open. */
  readonly sharing = signal(false);
  readonly panelOpen = signal(false);
  readonly outlineOpen = signal(false);
  readonly panelTab = signal<PanelTab>('history');
  readonly wantedVersion = signal<string | null>(null);

  readonly outline = signal<OutlineEntry[]>([]);
  readonly words = signal(0);
  readonly currentHeading = signal<number | null>(null);

  private readonly toolbar = viewChild(EditorToolbarComponent);
  private readonly findBar = viewChild(FindBarComponent);
  private readonly shell = viewChild<ElementRef<HTMLElement>>('shell');
  private readonly header = viewChild<ElementRef<HTMLElement>>('header');
  private readonly topbar = viewChild<ElementRef<HTMLElement>>('topbar');
  private readonly imageInput = viewChild.required<ElementRef<HTMLInputElement>>('imageInput');

  private generation = 0;
  private members: Promise<MentionItem[]> | null = null;
  private statsTimer: ReturnType<typeof setTimeout> | null = null;
  private detach: (() => void) | null = null;
  private pendingSwap: PendingSwap | null = null;
  /** A quiet re-read of the document after the level changed, at most one at a time. */
  private refreshing = false;
  private headerReads: { current: DocumentDetail; requested: number; applied: number } | null =
    null;

  constructor() {
    this.restorePrefs();
    // Angular can reuse the page with a different workspace and the same document id. Follow the committed
    // parent route, not a workspace selection that a guard may still cancel.
    const workspace =
      !this.shared && this.route?.parent
        ? toSignal(this.route.parent.paramMap.pipe(map((params) => params.get('slug'))))
        : null;
    effect(() => {
      workspace?.();
      const id = this.docId();
      untracked(() => {
        // The breadcrumb's project; a guest's page has no workspace to read it from.
        if (!this.shared) this.projects.ensureLoaded();
        this.open(id);
      });
    });
    // The side panel and outline stick below the header, whatever its height (toolbar, find bar, notices).
    afterRenderEffect((onCleanup) => {
      const header = this.header()?.nativeElement;
      const shell = this.shell()?.nativeElement;
      const topbar = this.topbar()?.nativeElement;
      if (!header || !shell || !topbar || typeof ResizeObserver === 'undefined') return;
      const observer = new ResizeObserver(() => {
        shell.style.setProperty('--editor-header-h', `${header.offsetHeight}px`);
        shell.style.setProperty('--editor-topbar-h', `${topbar.offsetHeight}px`);
      });
      observer.observe(header);
      observer.observe(topbar);
      onCleanup(() => observer.disconnect());
    });
    // The editor (and its node views) can be changed only while `editing`: from the first sync, and until the server
    // makes the connection read-only (its `readonly` scope). Nor while Suggesting starts: until the person's suggestion
    // arrives, what they type would go into the document directly.
    effect(() => {
      const editing = this.editing() && !this.modeBusy();
      this.editableNow.set(editing);
      const editor = this.editor();
      if (editor && !editor.isDestroyed && editor.isEditable !== editing)
        editor.setEditable(editing);
    });
    // A session that can't go on (a reader reconnecting, or a level change) hands over to a new one (C17, C18).
    effect(() => {
      const session = this.session();
      const token = session?.replacement();
      if (session && token) untracked(() => this.replaceSession(session, token));
    });
    // A token with another level than the page knows (Edit and Comment share `doc:`): the document is read again,
    // so what the page offers follows (suggestions shown, editing, the panel).
    effect(() => {
      const access = this.session()?.access();
      if (access) untracked(() => this.levelChanged(LEVELS[access]));
    });
    // Live sections can't be made while suggesting.
    effect(() => this.live.suggesting.set(this.mode() === 'suggesting'));
    // The held suggestion was resolved: a new one for what comes next.
    effect(() => {
      this.live.suggestions();
      this.live.suggestionsState();
      this.mode();
      untracked(() => this.followHeldSuggestion());
    });
    // Who can only suggest starts right away. A phone opened the document in viewing mode: there, they ask for it.
    effect(() => {
      if (this.writable() && !this.canChange() && this.mode() === 'editing')
        untracked(() => {
          this.mode.set('viewing');
          this.setMode('suggesting', false);
        });
    });
    // When nothing can be written (a level change, the trash, a size limit) there's nothing to suggest or view as: editing.
    effect(() => {
      if (!this.writable() && untracked(this.mode) !== 'editing') {
        untracked(() => {
          this.mode.set('editing');
          this.clearHint();
        });
      }
    });
    // Comments follow the page's document (a level change, a saved title).
    effect(() => {
      const document = this.document();
      if (document) untracked(() => this.comments.setDocument(document));
    });
    // A click on a comment's text, or "Comment" on a selection: the Comments panel opens.
    this.comments.panelRequested.pipe(takeUntilDestroyed()).subscribe(() => {
      this.panelTab.set('comments');
      this.togglePanel(true);
    });
    this.followLinks();
    inject(DestroyRef).onDestroy(() => this.close());
  }

  /**
   * Deep links from notifications and emails (C23.1): `?panel=comments&thread=<id>` opens the thread,
   * `?panel=changes&suggestion=<id>` the Changes panel at its suggestion, `?panel=history` the history, with
   * `&version=<id>` or `report` (the latest weekly report) open. An answer's citation (C49.7) links `?block=<id>`: the
   * block is brought into view once the document has loaded.
   */
  private followLinks(): void {
    const wantedThread = signal<string | null>(null);
    const wantedSuggestion = signal<string | null>(null);
    const wantedBlock = signal<string | null>(null);
    this.route?.queryParamMap.pipe(takeUntilDestroyed()).subscribe((params) => {
      const panel = params.get('panel');
      const thread = params.get('thread');
      const suggestion = params.get('suggestion');
      const version = params.get('version');
      if (panel === 'comments' || panel === 'changes' || (panel === 'history' && !this.shared)) {
        this.panelTab.set(panel);
        this.togglePanel(true);
      }
      wantedThread.set(isUuid(thread) ? thread : null);
      wantedSuggestion.set(isUuid(suggestion) ? suggestion : null);
      this.wantedVersion.set(version === 'report' || isUuid(version) ? version : null);
      const block = params.get('block');
      wantedBlock.set(isUuid(block) ? block : null);
    });
    effect(() => {
      const id = wantedBlock();
      const editor = this.editor();
      // The collab binding fills the editor just after the session syncs: the word count follows every change of the
      // document, so the block is looked for again once the content is there.
      this.words();
      if (!id || !editor || editor.isDestroyed || !this.session()?.loaded()) return;
      untracked(() => {
        const found = findPatchableBlock(editor.state.doc, id);
        if (!found) {
          // A document with content but not this block (deleted since the answer): nothing to show.
          if (editor.state.doc.textContent.length > 0) wantedBlock.set(null);
          return;
        }
        wantedBlock.set(null);
        // The caret at the block (where a reader's next comment or a writer's typing goes), and the block in view: once
        // the editor is shown (hidden, it has no height) and the router has scrolled the page it opened to its top.
        editor.commands.setTextSelection(Math.min(found.pos + 1, editor.state.doc.content.size));
        this.router.events
          .pipe(
            filter((event) => event instanceof Scroll && event.scrollBehavior === 'manual'),
            take(1)
          )
          .subscribe(() => {
            if (editor.isDestroyed || this.editor() !== editor) return;
            if (this.editing()) editor.view.focus();
            const element = editor.view.nodeDOM(found.pos);
            if (element instanceof Element) element.scrollIntoView({ block: 'center' });
          });
        // Followed: the same link works again after scrolling away.
        void this.router.navigate([], {
          relativeTo: this.route,
          queryParams: { block: null },
          queryParamsHandling: 'merge',
          replaceUrl: true,
          scroll: 'manual',
        });
      });
    });
    effect(() => {
      const id = wantedThread();
      if (!id || this.comments.state() !== 'ready' || !this.comments.thread(id)) return;
      untracked(() => {
        wantedThread.set(null);
        const thread = this.comments.thread(id)!;
        this.comments.filter.set(thread.status);
        this.comments.activate(id, { reveal: true });
      });
    });
    effect(() => {
      const id = wantedSuggestion();
      if (!id || this.live.suggestionsState() !== 'ready') return;
      untracked(() => {
        wantedSuggestion.set(null);
        const suggestion = this.live.suggestion(id);
        if (suggestion) this.live.showChanges(suggestion.sectionId);
      });
    });
  }

  /**
   * Switches between editing, suggesting and viewing. Suggesting asks the API for the person's suggestion each time
   * (their open one, or a new one, registered with the collab service, C20.4); the editor takes no changes until it
   * arrives. If that fails, the mode stays as it was and the page says so.
   */
  setMode(mode: EditorMode, focus = true): void {
    if (mode !== 'suggesting') {
      this.mode.set(mode);
      this.clearHint();
      return;
    }
    if (this.modeBusy()) return;
    this.modeBusy.set(true);
    this.holdSuggestion(
      () => {
        this.mode.set('suggesting');
        const editor = this.editor();
        if (!editor || editor.isDestroyed) return;
        // Editable again now rather than when the effect runs, so the focus takes.
        if (this.editing() && !editor.isEditable) editor.setEditable(true);
        if (focus) editor.commands.focus();
      },
      () => this.hint(this.canChange() ? SUGGEST_NOT_STARTED : SUGGEST_NOT_STARTED_READING)
    );
  }

  /**
   * `POST …/person-suggestion`: the person's open suggestion, or a new one (C20.4). Asked when Suggesting starts, and
   * again when the held one may have been resolved, so new changes go under a pending suggestion. The error
   * interceptor says why one fails; the held suggestion stays.
   */
  private holdSuggestion(
    done: (suggestionId: string) => void,
    failed?: (retryAfterMs: number | null) => void,
    options?: { quiet?: boolean }
  ): void {
    const document = this.document();
    const finish = () => {
      this.modeBusy.set(false);
      this.renewing = false;
    };
    if (!document) return finish();
    const generation = this.generation;
    this.documentApi.startPersonSuggestion(document.id, options).subscribe({
      next: ({ suggestionId }) => {
        if (generation !== this.generation) return;
        finish();
        if (!isUuid(suggestionId)) return;
        this.suggestionId = suggestionId;
        this.heldListed = false;
        this.heldResolved = false;
        this.renewAttempts = 0;
        done(suggestionId);
      },
      error: (error: unknown) => {
        if (generation !== this.generation) return;
        finish();
        failed?.(retryAfterMs(error));
      },
    });
  }

  /**
   * The held suggestion may have been resolved (accepted, rejected or withdrawn) when the API stops listing it as
   * pending, or when a remote change takes some of its marks away (the resolve itself, or someone deleting its text).
   * The server is the judge: the pending list is read, and only when it doesn't hold the suggestion is a new one asked
   * for. What the person typed in the meantime went under the resolved ID, so it moves to the new one.
   */
  private followHeldSuggestion(): void {
    const held = this.suggestionId;
    if (this.mode() !== 'suggesting' || !held || this.renewing || this.heldResolved) return;
    const ready = this.live.suggestionsState() === 'ready';
    const listed = ready && this.live.suggestions().some((s) => s.id === held);
    if (listed) this.heldListed = true;
    if (this.heldListed && ready && !listed) void this.checkHeld(held);
  }

  /** At once, on the remote change that took marks of the held suggestion away: before the person's next keystroke. */
  private followHeldMarks(transaction: Transaction): void {
    const held = this.suggestionId;
    if (this.mode() !== 'suggesting' || !held || this.renewing) return;
    if (this.heldResolved) {
      // The person (or an undo) wrote under the resolved ID: now it needs a successor.
      if (!isChangeOrigin(transaction)) this.renewHeld();
      return;
    }
    if (!isChangeOrigin(transaction)) return;
    if (suggestionSize(transaction.before, held) > suggestionSize(transaction.doc, held))
      void this.checkHeld(held);
  }

  /**
   * Reads whether the held suggestion is still pending. A remote change that shrank it may arrive before the resolve
   * that caused it is saved, so a "still pending" is read again a few times, a moment apart.
   */
  private async checkHeld(held: string, attempt = 0): Promise<void> {
    const document = this.document();
    if (!document || this.renewing || this.heldResolved) return;
    if (this.heldTimer) clearTimeout(this.heldTimer);
    this.heldTimer = null;
    this.renewing = true;
    const generation = this.generation;
    let pending: boolean;
    try {
      const list = await firstValueFrom(
        this.documentApi.suggestions(document.id, 'Pending', { quiet: true })
      );
      pending = list.some((s) => s.id === held && s.status === 'Pending');
    } catch {
      // It can't be told now; the next change or list read tries again.
      pending = true;
    }
    if (generation !== this.generation) return;
    if (this.suggestionId !== held || this.mode() !== 'suggesting') {
      this.renewing = false;
      return;
    }
    this.renewing = false;
    if (pending) {
      if (attempt < HELD_CHECKS - 1)
        this.heldTimer = setTimeout(() => void this.checkHeld(held, attempt + 1), HELD_CHECK_MS);
      return;
    }
    this.heldResolved = true;
    this.renewHeld();
  }

  /**
   * Asks for the successor of a resolved held suggestion once something is written under it, and moves that there.
   * The request is quiet: a refusal (the per-user limit, collab unreachable) is retried after `Retry-After` or with a
   * growing delay while the person suggests, so their typing never stays under a resolved ID, where nobody could
   * review it.
   */
  private renewHeld(): void {
    const held = this.suggestionId;
    const editor = this.editor();
    if (
      !this.heldResolved ||
      !held ||
      this.renewing ||
      this.renewTimer ||
      this.mode() !== 'suggesting'
    )
      return;
    if (!editor || editor.isDestroyed || suggestionSize(editor.state.doc, held) === 0) return;
    this.renewing = true;
    this.holdSuggestion(
      (next) => {
        if (next === held) return;
        const current = this.editor();
        const tr =
          current && !current.isDestroyed ? moveSuggestion(current.state, held, next) : null;
        if (tr) current!.view.dispatch(tr);
      },
      (retryAfter) => {
        if (this.suggestionId !== held || !this.heldResolved) return;
        const delay =
          retryAfter ?? Math.min(RENEW_RETRY_MAX_MS, RENEW_RETRY_MS * 2 ** this.renewAttempts);
        this.renewAttempts++;
        this.renewTimer = setTimeout(() => {
          this.renewTimer = null;
          this.renewHeld();
        }, delay);
      },
      { quiet: true }
    );
  }

  private refused(reason: SuggestRefusal): void {
    const editing = this.canChange() && reason !== 'inside-other-suggestion';
    this.hint(SUGGEST_REFUSALS[reason] + (editing ? ` ${EDIT_INSTEAD}` : ''));
  }

  private hint(text: string): void {
    this.suggestHint.set(text);
    if (this.hintTimer) clearTimeout(this.hintTimer);
    this.hintTimer = setTimeout(() => this.clearHint(), HINT_MS);
  }

  private clearHint(): void {
    if (this.hintTimer) clearTimeout(this.hintTimer);
    this.hintTimer = null;
    this.suggestHint.set(null);
  }

  /** Loads the document and its first collab token, then connects. */
  open(id: string): void {
    this.close();
    this.mode.set('editing');
    this.suggestionId = null;
    this.heldListed = false;
    this.renewing = false;
    this.clearHeldTimers();
    const generation = ++this.generation;
    this.phase.set('loading');
    this.images.attach(id);
    this.embeds.attach(id);
    this.assistant.attach(id);
    forkJoin([this.documentApi.document(id), this.documentApi.collabToken(id)]).subscribe({
      next: ([document, token]) => {
        if (generation !== this.generation) return;
        this.document.set(document);
        const session = this.newSession(id, token);
        const editor = this.newEditor(id, session, document);
        this.session.set(session);
        // Phones open a document for reading: a finger on its way down the page changes nothing. Not a new one.
        if (
          this.writable() &&
          document.title !== $localize`Untitled` &&
          window.matchMedia?.(PHONE_QUERY).matches
        )
          this.mode.set('viewing');
        this.watch(editor);
        this.editor.set(editor);
        this.live.userId.set(session.user.id || null);
        this.live.visit.set({ last: visit(document.id, window), opened: Date.now() });
        this.comments.attach(editor, document, session.user.id || null);
        this.phase.set('ready');
        this.focusNewDocument(document, session);
        this.noteVisit(document);
      },
      error: (error: unknown) => {
        if (generation !== this.generation) return;
        const status = error instanceof HttpErrorResponse ? error.status : 0;
        this.phase.set(status === 404 || status === 403 ? 'missing' : 'error');
      },
    });
  }

  /**
   * On a workspace's page: the star's list, and the visit for the person's recent documents (C12.1), which nobody
   * hears about if it fails.
   */
  private noteVisit(document: DocumentDetail): void {
    if (this.shared) return;
    this.starred.ensureLoaded();
    if (!document.deletedAt)
      this.documentsApi.recordVisit(document.id).subscribe({ error: () => undefined });
  }

  /** The title, brief or project changed: the page and the starred list show it. */
  onChanged(document: DocumentDetail): void {
    const current = this.document();
    if (current?.id !== document.id) return;
    // A title response can arrive after a new token already lowered access or moved the document to the trash.
    const updated = { ...document, access: current.access, deletedAt: current.deletedAt };
    this.document.set(updated);
    this.starred.update(updated);
  }

  /** The share dialog read who may open the document: the lock next to its title follows. */
  protected setRestricted(document: DocumentDetail, restricted: boolean): void {
    if (document.restricted !== restricted) this.onChanged({ ...document, restricted });
  }

  private newSession(id: string, first: CollabToken): CollabSession {
    return new CollabSession({
      first,
      fetchToken: () => firstValueFrom(this.documentApi.collabToken(id, { quiet: true })),
      location: window.location,
      createProvider: this.createProvider,
      kept: new KeptEdits(this.drafts, id, this.auth.signingOut),
      onRestored: () =>
        this.toast.success($localize`Added the changes you made on this device while offline.`),
    });
  }

  private newEditor(id: string, session: CollabSession, document: DocumentDetail): Editor {
    return createDocumentEditor({
      session,
      editable: !!writesWith(document, session),
      injector: this.injector,
      uploadImage: (file) => this.uploadImage(file, id),
      mentionItems: (query, signal) => this.mentionItems(query, id, signal),
      pickImage: () => this.pickImage(),
      slashItems: () => (this.canChange() ? SLASH_ITEMS : SUGGESTER_SLASH_ITEMS),
      menus: { slash: this.slashMenu, mention: this.mentionMenu, emoji: this.emojiMenu },
      extensions: [this.shortcuts()],
      acceptedView: () => this.hideSuggestions(),
      comments: { shown: () => this.comments.highlighted(), active: () => this.comments.active() },
      suggesting: {
        suggestionId: () => (this.mode() === 'suggesting' ? this.suggestionId : null),
        refused: (reason) => this.refused(reason),
      },
    });
  }

  /**
   * Builds the session that takes over from `old` on `token`, with its own editor, and shows it once it holds the
   * document (or can't get it), so a reader's page doesn't go blank on every reconnect. The page around the editor
   * stays, and the scroll position follows the block that was at the top. When the level changed, the document is
   * read again first: what the page offers depends on it.
   */
  private replaceSession(old: CollabSession, token: CollabToken): void {
    if (this.pendingSwap || this.session() !== old) return;
    const generation = this.generation;
    const id = this.docId();
    const session = this.newSession(id, token);
    let timer: ReturnType<typeof setTimeout> | null = null;
    let watch: { destroy(): void } | null = null;
    const pending: PendingSwap = {
      session,
      editor: null,
      cancel: () => {
        if (timer) clearTimeout(timer);
        watch?.destroy();
      },
    };
    this.pendingSwap = pending;
    const level = LEVELS[session.access()];
    const current = this.document();
    const document =
      current && current.access === level
        ? Promise.resolve(current)
        : firstValueFrom(this.documentApi.document(id, { quiet: true })).catch(() => current);
    void document.then((detail) => {
      if (generation !== this.generation || this.pendingSwap !== pending || !detail) return;
      const editor = this.newEditor(id, session, detail);
      pending.editor = editor;
      const swap = () => {
        if (this.pendingSwap !== pending) return;
        pending.cancel();
        this.pendingSwap = null;
        // A header refresh can finish while the new reader is syncing. Only an access
        // change with a fresh document should replace what's on the page.
        const latest = detail === current ? (this.document() ?? detail) : detail;
        this.swap(old, session, editor, latest);
      };
      if (!old.loaded()) return swap();
      watch = effect(
        () => {
          const settled =
            session.loaded() ||
            session.saveState() === 'denied' ||
            session.saveState() === 'removed' ||
            session.changeRefused() ||
            !!session.replacement();
          if (settled) untracked(swap);
        },
        { injector: this.injector }
      );
      timer = setTimeout(swap, RESUME_GRACE_MS);
    });
  }

  private swap(
    old: CollabSession,
    session: CollabSession,
    editor: Editor,
    document: DocumentDetail
  ): void {
    const previous = this.editor();
    const restore = captureScrollAnchor(previous?.isDestroyed === false ? previous.view.dom : null);
    this.detach?.();
    this.detach = null;
    this.document.set(document);
    this.session.set(session);
    this.watch(editor);
    this.editor.set(editor);
    this.live.userId.set(session.user.id || null);
    this.comments.attach(editor, document, session.user.id || null);
    this.linkOpen.set(false);
    afterNextRender(
      () => {
        restore(editor.isDestroyed ? null : editor.view.dom);
        previous?.destroy();
        old.destroy();
      },
      { injector: this.injector }
    );
  }

  /** The token carries another level than the document the page read: read it again (quietly). */
  private levelChanged(level: DocumentAccess): void {
    const document = this.document();
    if (!document || document.access === level || this.refreshing || this.pendingSwap) return;
    const generation = this.generation;
    this.refreshing = true;
    this.documentApi.document(document.id, { quiet: true }).subscribe({
      next: (detail) => {
        if (generation !== this.generation) return;
        this.refreshing = false;
        if (
          detail.id === this.document()?.id &&
          !this.pendingSwap &&
          this.session()?.access() === level.toLowerCase()
        )
          this.document.set(detail);
      },
      // Keep what the page shows; the next token tries again.
      error: () => {
        if (generation === this.generation) this.refreshing = false;
      },
    });
  }

  /** Stops following the held suggestion: no status read or renewal is waiting any more. */
  private clearHeldTimers(): void {
    if (this.heldTimer) clearTimeout(this.heldTimer);
    this.heldTimer = null;
    if (this.renewTimer) clearTimeout(this.renewTimer);
    this.renewTimer = null;
    this.heldResolved = false;
    this.renewAttempts = 0;
  }

  private close(): void {
    this.generation++;
    this.noteLeaving();
    this.detach?.();
    this.detach = null;
    if (this.statsTimer) clearTimeout(this.statsTimer);
    this.clearHeldTimers();
    const pending = this.pendingSwap;
    this.pendingSwap = null;
    pending?.cancel();
    pending?.editor?.destroy();
    pending?.session.destroy();
    this.editor()?.destroy();
    this.session()?.destroy();
    this.comments.close();
    this.editor.set(null);
    this.session.set(null);
    this.document.set(null);
    this.headerReads = null;
    this.modeBusy.set(false);
    this.sharing.set(false);
    this.findOpen.set(false);
    this.linkOpen.set(false);
    this.members = null;
    this.refreshing = false;
    this.clearHint();
    this.images.clear();
  }

  /** Keyboard shortcuts for the page's own tools: the link popover, find, and Alt+F10 to the toolbar. */
  private shortcuts() {
    const openLink = () => {
      if (!this.editing()) return false;
      this.openLink();
      return true;
    };
    const openFind = () => {
      this.openFind();
      return true;
    };
    const focusToolbar = () => {
      const toolbar = this.toolbar();
      if (!toolbar) return false;
      toolbar.focus();
      return true;
    };
    return Extension.create({
      name: 'editorPageShortcuts',
      addKeyboardShortcuts: () => ({
        'Mod-k': openLink,
        'Mod-f': openFind,
        'Alt-F10': focusToolbar,
      }),
    });
  }

  /** Outline, word count and the current heading follow the document, a little behind the typing. */
  private watch(editor: Editor): void {
    const stats = () => {
      this.statsTimer = null;
      if (editor.isDestroyed) return;
      this.outline.set(outlineOf(editor.state.doc, this.hideSuggestions()));
      this.words.set(countWords(editor.state.doc));
      this.updateCurrentHeading(editor);
    };
    const schedule = () => {
      if (!this.statsTimer) this.statsTimer = setTimeout(stats, STATS_DELAY_MS);
    };
    const selection = () => this.updateCurrentHeading(editor);
    editor.on('update', schedule);
    editor.on('selectionUpdate', selection);
    // Remote changes arrive as transactions too.
    const onTransaction = ({ transaction }: { transaction: Transaction }) => {
      if (!transaction.docChanged) return;
      schedule();
      this.followHeldMarks(transaction);
    };
    editor.on('transaction', onTransaction);
    stats();
    this.detach = () => {
      editor.off('update', schedule);
      editor.off('selectionUpdate', selection);
      editor.off('transaction', onTransaction);
    };
  }

  private updateCurrentHeading(editor: Editor): void {
    const from = editor.state.selection.from;
    let current: number | null = null;
    for (const entry of this.outline()) {
      if (entry.pos > from) break;
      current = entry.pos;
    }
    this.currentHeading.set(current);
  }

  /** A blank document straight from "New document": the title is selected, ready to type over. */
  private focusNewDocument(document: DocumentDetail, session: CollabSession): void {
    if (!this.canChange() || !this.editable() || document.title !== $localize`Untitled`) return;
    const watch = effect(
      () => {
        if (!session.loaded()) return;
        watch.destroy();
        const editor = this.editor();
        if (editor && editor.state.doc.textContent.trim() === '') {
          const title = globalThis.document?.getElementById(
            'document-title'
          ) as HTMLTextAreaElement | null;
          title?.focus();
          title?.select();
        }
      },
      { injector: this.injector }
    );
    // Another document opened first: stop waiting for this one.
    const detach = this.detach;
    this.detach = () => {
      watch.destroy();
      detach?.();
    };
  }

  /**
   * People (the workspace's members, loaded once) and documents (looked up per query, at most every 150 ms) for the
   * `@` menu. A lookup the next keystroke made unnecessary is cancelled; a failed one finds nothing, without a toast.
   * Guests, who can't look into the workspace, mention nobody.
   */
  private async mentionItems(
    query: string,
    documentId: string,
    signal?: AbortSignal
  ): Promise<MentionItem[]> {
    if (this.shared) return [];
    this.members ??= this.loadMembers();
    const people = matchItems(await this.members, query, MENTION_LIMIT);
    let documents: MentionItem[] = [];
    const q = query.trim();
    if (q.length > 0) {
      try {
        // One more than shown: this document may be among them.
        const list = await abortable(
          this.documentsApi.list({ q, limit: MENTION_LIMIT + 1 }, { quiet: true }),
          signal
        );
        documents = list
          .filter((d) => d.id !== documentId)
          .slice(0, MENTION_LIMIT)
          .map((d) => ({
            key: `document:${d.id}`,
            kind: 'document',
            id: d.id,
            label: d.title || $localize`Untitled`,
            hint: $localize`Document`,
            group: $localize`Documents`,
          }));
      } catch (error) {
        if (signal?.aborted) throw error;
        documents = [];
      }
    }
    return [...people, ...documents];
  }

  private async loadMembers(): Promise<MentionItem[]> {
    try {
      const detail = await firstValueFrom(
        this.workspaceApi.getWorkspaceDetail(this.workspaces.current()?.slug ?? '', { quiet: true })
      );
      return detail.members.map((m) => ({
        key: `user:${m.userId}`,
        kind: 'user' as const,
        id: m.userId,
        label: m.name || $localize`Someone`,
        group: $localize`People`,
      }));
    } catch {
      // Tried again at the next `@`.
      this.members = null;
      return [];
    }
  }

  // ─── Panels ───────────────────────────────────────────────────────────────────────────────────────────────

  /** The toolbar's Panel button. Changes that wait come first; else it opens on the tab it was left on. */
  openPanel(): void {
    const waiting = this.live.showsSuggestions() && this.live.docSuggestions().length > 0;
    if (waiting && !this.panelOpen()) this.panelTab.set('changes');
    this.togglePanel(!this.panelOpen());
  }

  togglePanel(open: boolean): void {
    this.panelOpen.set(open);
    if (open && !this.wide()) this.outlineOpen.set(false);
    this.savePrefs();
  }

  toggleOutline(open = !this.outlineOpen()): void {
    this.outlineOpen.set(open);
    if (open && !this.wide()) this.panelOpen.set(false);
    this.savePrefs();
  }

  goTo(entry: OutlineEntry): void {
    const editor = this.editor();
    if (!editor) return;
    openSectionsAround(editor.view, entry.pos);
    editor
      .chain()
      .focus()
      .setTextSelection(entry.pos + 1)
      .run();
    const element = entry.id
      ? editor.view.dom.querySelector(`[data-id="${CSS.escape(entry.id)}"]`)
      : (editor.view.nodeDOM(entry.pos) as Element | null);
    element?.scrollIntoView?.({ block: 'start', behavior: scrollBehavior() });
    if (!this.wide()) this.outlineOpen.set(false);
  }

  openFind(): void {
    if (this.findOpen()) {
      this.findBar()?.focus();
    } else {
      this.findOpen.set(true);
    }
  }

  openLink(): void {
    if (this.editing()) this.linkOpen.set(true);
  }

  private wide(): boolean {
    return !!window.matchMedia?.(WIDE_QUERY).matches;
  }

  private restorePrefs(): void {
    let prefs: Partial<PanelPrefs>;
    try {
      prefs = JSON.parse(localStorage.getItem(PREFS_KEY) ?? '{}') as Partial<PanelPrefs>;
    } catch {
      prefs = {};
    }
    const wide = this.wide();
    this.panelOpen.set(wide && prefs.panel === true);
    this.outlineOpen.set(wide && prefs.outline === true);
    const tabs: PanelTab[] = ['changes', 'comments', 'sources', 'history', 'assistant'];
    if (prefs.tab && tabs.includes(prefs.tab)) this.panelTab.set(prefs.tab);
  }

  private savePrefs(): void {
    if (!this.wide()) return;
    try {
      const prefs: PanelPrefs = {
        panel: this.panelOpen(),
        tab: this.panelTab(),
        outline: this.outlineOpen(),
      };
      localStorage.setItem(PREFS_KEY, JSON.stringify(prefs));
    } catch {
      // Storage can be unavailable (private mode); remembering is a convenience.
    }
  }

  // ─── Images, import and export ────────────────────────────────────────────────────────────────────────────

  pickImage(): void {
    if (!this.editing()) return;
    this.imageInput().nativeElement.click();
  }

  /** Pasting and dropping come here too. */
  private async uploadImage(file: File, documentId: string): Promise<UploadedImage> {
    if (!this.canChange()) {
      this.hint(NO_IMAGES);
      throw new Error(NO_IMAGES);
    }
    const { id } = await firstValueFrom(this.api.uploadFile(file, documentId));
    return { fileId: id, alt: '' };
  }

  onImagesChosen(event: Event): void {
    const input = event.target as HTMLInputElement;
    const files = imageFiles(input.files);
    // Read first: clearing the input, so the same file can be chosen again, empties its list too.
    const chosen = input.files?.length ?? 0;
    input.value = '';
    if (!this.editing()) return;
    if (files.length > 0) {
      this.editor()?.chain().focus().uploadImages(files).run();
    } else if (chosen > 0) {
      this.toast.warning($localize`Images can be PNG, JPEG, GIF or WebP.`);
    }
  }

  // ─── Document events ──────────────────────────────────────────────────────────────────────────────────────

  /** A comment's text opens its thread; a document mention opens that document. */
  onEditorClick(event: MouseEvent): void {
    const target = event.target as Element | null;
    const highlight = target
      ?.closest?.('[data-comment-highlight]')
      ?.getAttribute('data-comment-highlight');
    if (isUuid(highlight) && this.comments.highlighted().has(highlight) && !this.editorSelects())
      this.comments.activate(highlight);
    const mention = target?.closest?.('[data-mention][data-kind="document"]');
    const id = mention?.getAttribute('data-mention-id');
    if (!id || !/^[0-9a-f-]{36}$/i.test(id)) return;
    if (this.editable() && !(event.metaKey || event.ctrlKey)) return;
    event.preventDefault();
    void this.router.navigate(this.shared ? ['/shared', 'd', id] : ['/w', this.slug(), 'd', id]);
  }

  /** Selecting text by dragging over a comment isn't a click on it. */
  private editorSelects(): boolean {
    const editor = this.editor();
    return !!editor && !editor.isDestroyed && !editor.state.selection.empty;
  }

  /**
   * Mod+Alt+M comments on the selection, in an editable or a read-only document alike: a read-only document takes no
   * focus, so this listens on the whole page (but not inside another field).
   */
  onKeydown(event: KeyboardEvent): void {
    if (
      event.code !== 'KeyM' ||
      !event.altKey ||
      !(event.metaKey || event.ctrlKey) ||
      event.shiftKey
    )
      return;
    const target = event.target as HTMLElement | null;
    if (target?.closest?.('input, textarea, select') && !target.closest('.ProseMirror')) return;
    if (!this.comments.canComment() || !this.session()?.loaded()) return;
    event.preventDefault();
    this.comments.startDraft();
  }

  /** Internal navigation destroys the Y.Doc just like closing the tab. Give ordinary saves time to finish first. */
  canLeave(): true | Observable<boolean> {
    const header = this.documentHeader();
    // Back and keyboard shortcuts can navigate without blurring the focused field.
    header?.saveTitle();
    header?.saveBrief();
    if (!this.pending()) return true;
    const decision = new Subject<boolean>();
    return merge(
      this.unsaved$.pipe(
        filter(() => !this.pending()),
        map(() => true)
      ),
      timer(750).pipe(
        switchMap(() => {
          this.leaveDecision.set(decision);
          return decision;
        })
      )
    ).pipe(
      take(1),
      finalize(() => {
        if (this.leaveDecision() === decision) this.leaveDecision.set(null);
      })
    );
  }

  /** A tab that goes to the back may close there. One that comes back shows the title and brief of now. */
  onVisibility(): void {
    if (window.document.visibilityState === 'hidden') this.noteLeaving();
    else this.refreshHeader();
  }

  /** Nothing tells the page when somebody else saves the title or the brief. */
  private refreshHeader(): void {
    const document = this.document();
    if (!document || this.phase() !== 'ready') return;
    // Overlapping reads can replace one another, but never a local save or a new session.
    if (this.headerReads?.current !== document)
      this.headerReads = { current: document, requested: 0, applied: 0 };
    const reads = this.headerReads;
    const request = ++reads.requested;
    this.documentApi.document(document.id, { quiet: true }).subscribe({
      next: (now) => {
        if (request <= reads.applied || this.document() !== reads.current) return;
        // A failed request must not disqualify the last successful response.
        reads.applied = request;
        if (this.documentHeader()?.unsaved()) return;
        this.onChanged(now);
        reads.current = this.document()!;
      },
      error: () => undefined,
    });
  }

  private noteLeaving(): void {
    const document = this.document();
    if (document) visit(document.id, window);
  }

  onBeforeUnload(event: BeforeUnloadEvent): void {
    this.session()?.keepEdits();
    if (this.pending()) {
      event.preventDefault();
      event.returnValue = '';
    }
  }
}

/**
 * What someone may write: what both the document as the page read it and the session's token allow. A moment after a
 * change of level, they differ.
 */
function writesWith(
  document: DocumentDetail | null,
  session: CollabSession | null
): 'Edit' | 'Suggest' | null {
  if (!document || !session || document.deletedAt || session.replacement() || session.reader)
    return null;
  const levels = [document.access, LEVELS[session.access()]];
  if (session.serverReadOnly() || levels.includes('View') || levels.includes('Comment'))
    return null;
  return levels.includes('Suggest') ? 'Suggest' : 'Edit';
}

/** A refusal's `Retry-After` (seconds), in milliseconds, or null when it has none. */
function retryAfterMs(error: unknown): number | null {
  if (!(error instanceof HttpErrorResponse)) return null;
  const seconds = Number.parseInt(error.headers?.get('Retry-After') ?? '', 10);
  return Number.isFinite(seconds) && seconds > 0 ? seconds * 1000 : null;
}
