import { DestroyRef, Injectable, InjectionToken, computed, inject, signal } from '@angular/core';
import { problemCode } from '@jagveerllc/platform/http';
import { Subject, Subscription, firstValueFrom } from 'rxjs';
import type { Fragment } from '@tiptap/pm/model';
import type { Editor } from '@tiptap/core';
import { isUuid, listSuggestions, type SuggestionListing } from '@arxtic/doc-core';
import { SectionsApiService } from '@/core/services/sections-api';
import { JobStreams } from '@/core/services/job-streams';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { DocumentDetail } from '@/api/documents';
import {
  SECTION_PROBLEMS,
  type CreateSectionRequest,
  type JobUpdate,
  type LiveSection,
  type RejectReason,
  type Suggestion,
  type UpdateSectionRequest,
} from '@/api/sections';
import { ReviewStore } from '@/features/changes/review.store';
import { resolvedLabel } from '@/features/changes/suggestion-text';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { placeSection, registerKeepCurrent, sectionScope, type SectionDraft } from './keep-current';
import { needsModel, type RunOutcome, type RunProgress } from './section-state';

/** How often sections are read again while the page is open: while one is running, and otherwise. */
export interface LivePollIntervals {
  running: number;
  idle: number;
}

export const LIVE_POLL_INTERVALS = new InjectionToken<LivePollIntervals>('LIVE_POLL_INTERVALS', {
  providedIn: 'root',
  factory: () => ({ running: 4000, idle: 30000 }),
});

/** How long a section brought into view ({@link LiveSectionsStore.reveal}) stays marked. */
export const REVEAL_MS = 4000;
/** How long a finished run's outcome stays in its header. */
const OUTCOME_MS = 6000;
/** Document changes are read this long after the last one (remote suggestions arrive in bursts). */
const SCAN_DELAY_MS = 300;
/**
 * The API lists a suggestion a moment after the collab service saved it (2 to 10 s for a person's, C20.4): while the
 * document holds suggestions the list doesn't, it's read again this often, this many times.
 */
export const SUGGESTIONS_LAG_RETRY_MS = 3000;
const SUGGESTIONS_LAG_TRIES = 4;

type LoadState = 'idle' | 'loading' | 'ready' | 'error';

/** The settings popover of one section, under the button that opened it. */
export interface SettingsRequest {
  sectionId: string;
  anchor: HTMLElement | null;
}

/**
 * The live sections of the open document: their settings and state from the API, runs this page
 * follows over the job stream, and the pending suggestions. One per editor page; the node views, the Changes panel
 * and the live layer read it.
 *
 * It reads lazily. Sections are loaded once the document holds one, and suggestions once it holds suggestion
 * marks (or the Changes panel opens). Both are read again when the document's sections or suggestions change, as
 * accepting, rejecting and new runs reach every editor through Yjs; sections are also polled while the page is
 * visible, faster while one runs, since a run started elsewhere only shows in the state.
 */
@Injectable()
export class LiveSectionsStore {
  /** Reading the document's sections and suggestions: members' and guests' routes alike. */
  private readonly documentApi = inject(EDITOR_DOCUMENT_API);
  /** Everything else (one section, runs, settings, accepting): people who can edit only. */
  private readonly api = inject(SectionsApiService);
  private readonly jobs = inject(JobStreams);
  private readonly toast = inject(ToastService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly review = inject(ReviewStore);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });
  private readonly intervals = inject(LIVE_POLL_INTERVALS);

  readonly document = signal<DocumentDetail | null>(null);
  readonly editor = signal<Editor | null>(null);
  /** The person at this end (their collab token's user): their own suggestions can be withdrawn. */
  readonly userId = signal<string | null>(null);
  /** When the person last had the document open in this browser, and when they opened it now. */
  readonly visit = signal<{ last: number | null; opened: number } | null>(null);
  /**
   * The person is suggesting (C20): a live section can't be made then (its node would be a structure change, which a
   * suggestion refuses), so "Keep this current" and `/live` aren't offered.
   */
  readonly suggesting = signal(false);

  private readonly byId = signal<ReadonlyMap<string, LiveSection>>(new Map());
  private readonly progressById = signal<ReadonlyMap<string, RunProgress>>(new Map());
  private readonly outcomeById = signal<ReadonlyMap<string, RunOutcome>>(new Map());

  /** The live sections in the document now, in document order (IDs from the nodes). */
  readonly sectionIds = signal<string[]>([]);
  /** The suggestions in the document now, with the blocks that hold them (doc-core's `listSuggestions`). */
  readonly docSuggestions = signal<SuggestionListing[]>([]);
  /** Counts the document's changes, read {@link SCAN_DELAY_MS} after they happen. */
  readonly docVersion = signal(0);
  readonly sectionsState = signal<LoadState>('idle');
  /** Pending suggestions, from the API. */
  readonly suggestions = signal<Suggestion[]>([]);
  readonly suggestionsState = signal<LoadState>('idle');
  /** Suggestions (and sections, for Accept all) being accepted or rejected. */
  readonly resolving = signal<ReadonlySet<string>>(new Set());
  /** The live section's suggestion the person just rejected: the Changes tab asks why. */
  readonly rejected = signal<Suggestion | null>(null);

  /** "Keep this current" waiting for its settings. */
  readonly draft = signal<SectionDraft | null>(null);
  readonly settings = signal<SettingsRequest | null>(null);
  /** The section the Changes panel should show first. */
  readonly changesFocus = signal<string | null>(null);
  /** The section a notification's link points at (`?section=`): brought into view and marked for a moment. */
  readonly highlighted = signal<string | null>(null);
  /** Asks the page to open the Changes panel. */
  readonly changesRequested = new Subject<void>();

  /** The document's sections the API knows, in document order. */
  readonly sections = computed(() => {
    const map = this.byId();
    return this.sectionIds()
      .map((id) => map.get(id))
      .filter((s): s is LiveSection => !!s);
  });
  /** Viewers read the accepted view: no pending suggestions for them. Commenters see them. */
  readonly showsSuggestions = computed(() => {
    const access = this.document()?.access;
    return !!access && access !== 'View';
  });
  private readonly canEdit = computed(
    () => this.document()?.access === 'Edit' && !this.document()?.deletedAt
  );
  /** Editing now (Edit access, synced, not read-only): run, accept, change settings. */
  readonly canControl = computed(() => !!this.editableNow?.() && this.canEdit());
  /** Members who can't accept changes themselves may ask for a review of the ones waiting. */
  readonly canAskReview = computed(
    () =>
      this.documentApi.scope === 'workspace' &&
      !!this.document() &&
      !this.canEdit() &&
      !this.document()?.deletedAt
  );
  /** They asked while this document is open. */
  readonly reviewAsked = signal(false);

  private generation = 0;
  private scanTimer: ReturnType<typeof setTimeout> | null = null;
  private pollTimer: ReturnType<typeof setTimeout> | null = null;
  private pollFast: boolean | null = null;
  private readonly streams = new Map<string, Subscription>();
  private readonly outcomeTimers = new Map<string, ReturnType<typeof setTimeout>>();
  private sectionsInFlight: Promise<void> | null = null;
  /**
   * Section IDs the document holds that the last list didn't have (imported Markdown, a restored version, Undo
   * after Stop). They're asked for once each; after that only the poll reads them again.
   */
  private unlisted = new Set<string>();
  private sectionsAgain = false;
  private suggestionsInFlight: Promise<void> | null = null;
  private suggestionsAgain = false;
  private lagTimer: ReturnType<typeof setTimeout> | null = null;
  private revealTimer: ReturnType<typeof setTimeout> | null = null;
  private lagTries = 0;
  private lagKey = '';
  private detach: (() => void) | null = null;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.close());
  }

  // ─── Lifecycle ────────────────────────────────────────────────────────────────────────────────────────────

  /** Follows `editor`'s document (the page's). Replaces whatever it followed before. */
  attach(editor: Editor, document: DocumentDetail): void {
    this.close();
    const generation = ++this.generation;
    this.editor.set(editor);
    this.document.set(document);
    const schedule = ({ transaction }: { transaction: { docChanged: boolean } }) => {
      if (transaction.docChanged && !this.scanTimer)
        this.scanTimer = setTimeout(() => this.scan(), SCAN_DELAY_MS);
    };
    editor.on('transaction', schedule);
    const unregister = registerKeepCurrent(editor, {
      available: () => this.canControl() && !this.suggesting(),
      start: (draft) => {
        this.settings.set(null);
        this.draft.set(draft);
      },
    });
    const onVisible = () => {
      if (globalThis.document?.visibilityState === 'visible' && this.generation === generation)
        this.poll(true);
    };
    globalThis.document?.addEventListener('visibilitychange', onVisible);
    this.detach = () => {
      editor.off('transaction', schedule);
      unregister();
      globalThis.document?.removeEventListener('visibilitychange', onVisible);
    };
    this.scan();
  }

  /** The section changed after the person's last visit and before this one. */
  changedSinceVisit(section: LiveSection): boolean {
    const visit = this.visit();
    const changed = Date.parse(section.lastChangedAt ?? '');
    return !!visit?.last && changed > visit.last && changed <= visit.opened;
  }

  /** The page's document changed (its title or brief was saved). */
  setDocument(document: DocumentDetail): void {
    this.document.set(document);
  }

  close(): void {
    this.sectionsInFlight = null;
    this.sectionsAgain = false;
    this.suggestionsInFlight = null;
    this.suggestionsAgain = false;
    this.generation++;
    this.detach?.();
    this.detach = null;
    for (const timer of [this.scanTimer, this.pollTimer, this.lagTimer, this.revealTimer])
      if (timer) clearTimeout(timer);
    this.scanTimer = this.pollTimer = this.lagTimer = this.revealTimer = null;
    this.rejected.set(null);
    this.reviewAsked.set(false);
    this.lagTries = 0;
    this.lagKey = '';
    this.pollFast = null;
    for (const stream of this.streams.values()) stream.unsubscribe();
    this.streams.clear();
    for (const timer of this.outcomeTimers.values()) clearTimeout(timer);
    this.outcomeTimers.clear();
    this.byId.set(new Map());
    this.unlisted = new Set();
    this.progressById.set(new Map());
    this.outcomeById.set(new Map());
    this.sectionIds.set([]);
    this.docSuggestions.set([]);
    this.suggestions.set([]);
    this.sectionsState.set('idle');
    this.suggestionsState.set('idle');
    this.resolving.set(new Set());
    this.draft.set(null);
    this.settings.set(null);
    this.changesFocus.set(null);
    this.highlighted.set(null);
    this.editor.set(null);
  }

  /**
   * Brings a section into view and marks it for {@link REVEAL_MS} (its node view scrolls to it): a notification's
   * link, or a section named in the Sources tab. Asked again while it's marked, it scrolls again.
   */
  reveal(sectionId: string): void {
    if (this.revealTimer) clearTimeout(this.revealTimer);
    const mark = () => {
      this.highlighted.set(sectionId);
      this.revealTimer = setTimeout(() => {
        this.revealTimer = null;
        this.highlighted.set(null);
      }, REVEAL_MS);
    };
    if (this.highlighted() === sectionId) {
      this.highlighted.set(null);
      this.revealTimer = setTimeout(mark, 0);
    } else {
      mark();
    }
  }

  // ─── Reading ──────────────────────────────────────────────────────────────────────────────────────────────

  section(id: string | null | undefined): LiveSection | undefined {
    return id ? this.byId().get(id) : undefined;
  }

  progress(id: string | null | undefined): RunProgress | null {
    return (id && this.progressById().get(id)) || null;
  }

  outcome(id: string | null | undefined): RunOutcome | null {
    return (id && this.outcomeById().get(id)) || null;
  }

  /** Pending suggestions of a section, newest first. */
  suggestionsOf(sectionId: string | null): Suggestion[] {
    return this.suggestions().filter((s) => s.sectionId === sectionId);
  }

  suggestion(id: string | null | undefined): Suggestion | undefined {
    return id ? this.suggestions().find((s) => s.id === id) : undefined;
  }

  /**
   * The blocks a suggestion changes, as the card and the Changes tab show them: those the API recorded for it that
   * the document still holds it in. Marks anyone put under its ID in other blocks aren't its own (CONTRACTS C11):
   * Accept and Reject never reach them, so they aren't shown as part of it.
   */
  blocksOf(suggestion: Suggestion): string[] {
    const held = this.docSuggestions().find((s) => s.id === suggestion.id)?.blocks ?? [];
    // A person's suggestion is what the document holds under its ID: only their connection can write those marks
    // (the collab service's registry, C20.3), and its recorded blocks follow the stored projection, a moment behind.
    if (suggestion.author.kind === 'Person') return held;
    const heldSet = new Set(held);
    return (suggestion.blocks ?? []).filter((block) => heldSet.has(block));
  }

  /** Update now: someone editing, and AI available when the run needs the model. */
  canRun(section: LiveSection | undefined): boolean {
    return (
      !!section &&
      section.status !== 'Detached' &&
      this.canControl() &&
      (this.workspaces.aiAvailable() || !needsModel(section, 'Manual'))
    );
  }

  /** Reads the document's sections and suggestions as the editor holds them, and loads what's new. */
  scan(): void {
    this.scanTimer = null;
    const editor = this.editor();
    if (!editor || editor.isDestroyed) return;
    const doc = editor.state.doc;
    const ids: string[] = [];
    doc.forEach((node) => {
      const id = node.attrs['sectionId'];
      if (node.type.name === 'liveSection' && isUuid(id) && !ids.includes(id)) ids.push(id);
    });
    const suggestions = listSuggestions(doc);
    this.docVersion.update((n) => n + 1);

    const previous = this.docSuggestions();
    if (!sameList(ids, this.sectionIds())) this.sectionIds.set(ids);
    const key = (list: SuggestionListing[]) => list.map((s) => `${s.id}:${s.blocks.join(',')}`);
    if (!sameList(key(suggestions), key(previous))) this.docSuggestions.set(suggestions);

    // A suggestion arriving or going (a run, someone accepting) changes the list and its section's state.
    const suggestionsCame = !sameSet(
      suggestions.map((s) => s.id),
      previous.map((s) => s.id)
    );
    const known = this.byId();
    const unknownSection = ids.some((id) => !known.has(id) && !this.unlisted.has(id));
    if (unknownSection || (suggestionsCame && ids.length > 0 && this.sectionsState() !== 'idle')) {
      void this.loadSections();
    }
    if (
      this.showsSuggestions() &&
      suggestionsCame &&
      (suggestions.length > 0 || this.suggestionsState() !== 'idle')
    ) {
      void this.loadSuggestions();
    }
    this.schedulePoll();
  }

  /** `GET documents/{id}/sections`. One at a time: a request made meanwhile reads again when it's done. */
  loadSections(): Promise<void> {
    if (this.sectionsInFlight) {
      this.sectionsAgain = true;
      return this.sectionsInFlight;
    }
    const document = this.document();
    if (!document) return Promise.resolve();
    const generation = this.generation;
    if (this.sectionsState() !== 'ready') this.sectionsState.set('loading');
    this.sectionsInFlight = firstValueFrom(this.documentApi.sections(document.id, { quiet: true }))
      .then((list) => {
        if (generation !== this.generation) return;
        const listed = new Map(list.map((s) => [s.id, s]));
        this.byId.set(listed);
        this.unlisted = new Set(this.sectionIds().filter((id) => !listed.has(id)));
        this.sectionsState.set('ready');
      })
      .catch(() => {
        if (generation !== this.generation) return;
        // What the headers show stays; the next poll tries again.
        if (this.sectionsState() !== 'ready') this.sectionsState.set('error');
      })
      .finally(() => {
        if (generation !== this.generation) return;
        this.sectionsInFlight = null;
        this.schedulePoll();
        if (this.sectionsAgain) {
          this.sectionsAgain = false;
          void this.loadSections();
        }
      });
    return this.sectionsInFlight;
  }

  /** `GET documents/{id}/suggestions?status=Pending`. Never for Viewers, who read the accepted view. */
  loadSuggestions(): Promise<void> {
    if (!this.showsSuggestions()) return Promise.resolve();
    if (this.suggestionsInFlight) {
      this.suggestionsAgain = true;
      return this.suggestionsInFlight;
    }
    const document = this.document();
    if (!document) return Promise.resolve();
    const generation = this.generation;
    if (this.suggestionsState() !== 'ready') this.suggestionsState.set('loading');
    this.suggestionsInFlight = firstValueFrom(
      this.documentApi.suggestions(document.id, 'Pending', { quiet: true })
    )
      .then((list) => {
        if (generation !== this.generation) return;
        this.suggestions.set(list.filter((s) => s.status === 'Pending'));
        this.suggestionsState.set('ready');
        this.followLag();
      })
      .catch(() => {
        if (generation !== this.generation) return;
        this.suggestionsState.set('error');
      })
      .finally(() => {
        if (generation !== this.generation) return;
        this.suggestionsInFlight = null;
        if (this.suggestionsAgain) {
          this.suggestionsAgain = false;
          void this.loadSuggestions();
        }
      });
    return this.suggestionsInFlight;
  }

  /** Reads the list again a little later while the document holds suggestions it doesn't list (yet). */
  private followLag(): void {
    const listed = new Set(this.suggestions().map((s) => s.id));
    const key = this.docSuggestions()
      .map((s) => s.id)
      .filter((id) => !listed.has(id))
      .sort()
      .join(',');
    if (key !== this.lagKey) {
      this.lagKey = key;
      this.lagTries = 0;
    }
    if (!key || this.lagTimer || this.lagTries >= SUGGESTIONS_LAG_TRIES) return;
    this.lagTries++;
    const generation = this.generation;
    this.lagTimer = setTimeout(() => {
      this.lagTimer = null;
      if (generation === this.generation) void this.loadSuggestions();
    }, SUGGESTIONS_LAG_RETRY_MS);
  }

  /** For the Changes panel: suggestions are read once it opens, even before the document shows any. */
  ensureSuggestions(): void {
    if (this.suggestionsState() === 'idle' || this.suggestionsState() === 'error')
      void this.loadSuggestions();
  }

  /** Reads one section again (after its run, or a change elsewhere). */
  async refreshSection(id: string): Promise<void> {
    // Guests read only the list.
    if (this.documentApi.scope === 'shared') return this.loadSections();
    const generation = this.generation;
    try {
      const section = await firstValueFrom(this.api.get(id, { quiet: true }));
      if (generation === this.generation) this.put(section);
    } catch {
      // The next poll reads it with the rest.
    }
  }

  async askReview(): Promise<void> {
    const document = this.document();
    if (!document || this.reviewAsked()) return;
    this.reviewAsked.set(true);
    try {
      await firstValueFrom(this.api.requestReview(document.id));
    } catch {
      this.reviewAsked.set(false);
    }
  }

  private put(section: LiveSection): void {
    this.unlisted.delete(section.id);
    const next = new Map(this.byId());
    next.set(section.id, section);
    this.byId.set(next);
    if (this.sectionsState() !== 'ready') this.sectionsState.set('ready');
  }

  private forget(id: string): void {
    const next = new Map(this.byId());
    next.delete(id);
    this.byId.set(next);
  }

  // ─── Polling ──────────────────────────────────────────────────────────────────────────────────────────────

  /** Keeps a poll pending while the document has sections: the faster one while a section runs. */
  private schedulePoll(): void {
    const stop = () => {
      if (this.pollTimer) clearTimeout(this.pollTimer);
      this.pollTimer = null;
      this.pollFast = null;
    };
    if (!this.editor() || this.sectionIds().length === 0) return stop();
    const fast = this.sections().some((s) => s.state === 'Running') || this.progressById().size > 0;
    if (this.pollTimer && this.pollFast === fast) return;
    stop();
    this.pollFast = fast;
    this.pollTimer = setTimeout(
      () => this.poll(false),
      fast ? this.intervals.running : this.intervals.idle
    );
  }

  private poll(now: boolean): void {
    if (this.pollTimer) clearTimeout(this.pollTimer);
    this.pollTimer = null;
    this.pollFast = null;
    if (!now && globalThis.document?.visibilityState === 'hidden') {
      this.schedulePoll();
      return;
    }
    if (this.sectionIds().length === 0) return;
    const pendingBefore = this.pendingIds();
    void this.loadSections().then(() => {
      // Suggestions made or resolved elsewhere that the document doesn't show yet.
      if (this.suggestionsState() !== 'idle' && !sameSet(this.pendingIds(), pendingBefore))
        void this.loadSuggestions();
    });
  }

  private pendingIds(): string[] {
    return this.sections().flatMap((s) => s.pendingSuggestionIds);
  }

  // ─── Runs ─────────────────────────────────────────────────────────────────────────────────────────────────

  /**
   * Update now (on a Watch section, "Suggest an update"): queues a manual run and follows its job stream. When
   * the section was already running, the API records a follow-up run and returns the running job.
   */
  async run(sectionId: string): Promise<void> {
    if (this.progress(sectionId)) return;
    const generation = this.generation;
    this.setProgress(sectionId, { jobId: null, event: 'starting', followUp: false });
    this.clearOutcome(sectionId);
    let requested;
    try {
      requested = await firstValueFrom(this.api.run(sectionId));
    } catch (error) {
      if (generation !== this.generation) return;
      this.setProgress(sectionId, null);
      // The error interceptor said why. A detached section (409) is read again so its header says so.
      if (problemCode(error) === SECTION_PROBLEMS.detached) void this.refreshSection(sectionId);
      return;
    }
    if (generation !== this.generation) return;
    this.setProgress(sectionId, {
      jobId: requested.jobId,
      event: 'queued',
      followUp: requested.followUp === true,
    });
    this.follow(sectionId, requested.jobId, generation);
  }

  /** "Keep as it is": someone looked at a stale section, and its text stays. */
  async keep(sectionId: string): Promise<void> {
    const generation = this.generation;
    try {
      const kept = await firstValueFrom(this.api.keep(sectionId));
      if (generation === this.generation) this.put(kept);
    } catch {
      // The error interceptor said why.
    }
  }

  private follow(sectionId: string, jobId: string, generation: number): void {
    this.streams.get(sectionId)?.unsubscribe();
    let last: JobUpdate | null = null;
    const finish = (outcome: RunOutcome | null) => {
      this.streams.get(sectionId)?.unsubscribe();
      this.streams.delete(sectionId);
      if (generation !== this.generation) return;
      this.setProgress(sectionId, null);
      if (outcome) this.showOutcome(sectionId, outcome);
      void this.refreshSection(sectionId);
      void this.loadSuggestions();
    };
    const subscription = this.jobs.follow(jobId).subscribe({
      next: (update) => {
        if (generation !== this.generation) return;
        last = update;
        const current = this.progress(sectionId);
        if (current) this.setProgress(sectionId, { ...current, event: update.event });
      },
      // The stream broke (or can't be read): the section's state tells the rest, polled while it runs.
      error: () => finish({ event: 'lost', message: null, suggestionId: null }),
      complete: () =>
        finish({
          event: (last?.event ?? 'lost') as RunOutcome['event'],
          message: last?.data.message ?? null,
          suggestionId: last?.data.suggestionId ?? null,
        }),
    });
    if (!subscription.closed) this.streams.set(sectionId, subscription);
  }

  private setProgress(sectionId: string, progress: RunProgress | null): void {
    const next = new Map(this.progressById());
    if (progress) next.set(sectionId, progress);
    else next.delete(sectionId);
    this.progressById.set(next);
    this.schedulePoll();
  }

  private showOutcome(sectionId: string, outcome: RunOutcome): void {
    const next = new Map(this.outcomeById());
    next.set(sectionId, outcome);
    this.outcomeById.set(next);
    clearTimeout(this.outcomeTimers.get(sectionId));
    this.outcomeTimers.set(
      sectionId,
      setTimeout(() => this.clearOutcome(sectionId), OUTCOME_MS)
    );
  }

  private clearOutcome(sectionId: string): void {
    clearTimeout(this.outcomeTimers.get(sectionId));
    this.outcomeTimers.delete(sectionId);
    if (!this.outcomeById().has(sectionId)) return;
    const next = new Map(this.outcomeById());
    next.delete(sectionId);
    this.outcomeById.set(next);
  }

  // ─── Creating and changing sections ───────────────────────────────────────────────────────────────────────

  /**
   * Creates the section ("Keep this current") and puts its node where the draft says (`clientInserted`). If the
   * blocks it was to wrap are gone, the section is removed again. Resolves to the section, or null.
   */
  async create(
    draft: SectionDraft,
    request: Omit<CreateSectionRequest, 'placement'>,
    reviewed?: Fragment
  ): Promise<LiveSection | null> {
    const document = this.document();
    const editor = this.editor();
    if (!document || !editor) return null;
    const generation = this.generation;
    const section = await firstValueFrom(
      this.api.create(document.id, { ...request, placement: { clientInserted: true } })
    );
    if (generation !== this.generation || editor.isDestroyed) return null;
    const editable = editor.isEditable;
    // A collaborator may have edited the authorized text while the POST was in flight.
    const unchanged = !reviewed || sectionScope(editor.state.doc, draft.target)?.eq(reviewed);
    const placed = editable && unchanged && placeSection(editor, section.id, draft.target);
    if (!placed) {
      this.api.remove(section.id, { quiet: true }).subscribe({ error: () => undefined });
      this.toast.warning(
        editable
          ? $localize`The section couldn't be added: the text has changed or moved. Try again.`
          : $localize`The section couldn't be added: this document can't be edited right now.`
      );
      return null;
    }
    this.put(section);
    this.scan();
    return section;
  }

  /** `PUT sections/{sid}` with only what changed. Rejects with the API's error (already shown). */
  async update(sectionId: string, request: UpdateSectionRequest): Promise<LiveSection> {
    const section = await firstValueFrom(this.api.update(sectionId, request));
    this.put(section);
    this.schedulePoll();
    return section;
  }

  /** Stops keeping the section current: the API unwraps it, keeping its content. */
  async remove(sectionId: string): Promise<void> {
    await firstValueFrom(this.api.remove(sectionId));
    this.forget(sectionId);
    if (this.settings()?.sectionId === sectionId) this.settings.set(null);
  }

  openSettings(sectionId: string, anchor: HTMLElement | null): void {
    this.draft.set(null);
    this.settings.set({ sectionId, anchor });
  }

  /** Opens the Changes panel, at this section's suggestions. */
  showChanges(sectionId: string | null): void {
    this.changesFocus.set(sectionId);
    this.changesRequested.next();
  }

  // ─── Suggestions ──────────────────────────────────────────────────────────────────────────────────────────

  /**
   * Accepts or rejects a suggestion, or only its changes in some blocks, and offers to take that back. Someone who
   * can't edit withdraws their own this way, for good: only people who can edit undo. The collab service changes the marks, so the document updates through Yjs; the list and the section are read again. A
   * suggestion someone else resolved first (409) is dropped from the list.
   */
  async resolve(
    suggestion: Suggestion,
    action: 'accept' | 'reject',
    blocks?: string[]
  ): Promise<boolean> {
    if (this.resolving().has(suggestion.id)) return false;
    this.markResolving(suggestion.id, true);
    this.rejected.set(null);
    const undoable = blocks ?? this.undoableBlocks(suggestion);
    try {
      const updated = await firstValueFrom(
        action === 'accept'
          ? this.api.accept(suggestion.id, blocks)
          : this.documentApi.rejectSuggestion(suggestion.id, blocks)
      );
      this.suggestions.update((list) =>
        updated.status === 'Pending'
          ? list.map((s) => (s.id === updated.id ? updated : s))
          : list.filter((s) => s.id !== updated.id)
      );
      if (action === 'reject' && suggestion.author.kind === 'Section') this.rejected.set(updated);
      if (updated.status !== 'Pending') this.review.adjust(-1);
      this.offerUndo(resolvedLabel(updated, action), [{ suggestion: updated, blocks: undoable }]);
      // "Update ready to review" is out of date once someone has.
      if (suggestion.sectionId) this.clearOutcome(suggestion.sectionId);
      return true;
    } catch (error) {
      // Already resolved (409, shown once by the error interceptor). For only some blocks, the rest may still be
      // waiting: the list read below says.
      if (problemCode(error) === SECTION_PROBLEMS.resolved && !blocks?.length) {
        this.suggestions.update((list) => list.filter((s) => s.id !== suggestion.id));
      }
      return false;
    } finally {
      this.markResolving(suggestion.id, false);
      void this.loadSuggestions();
      if (suggestion.sectionId) void this.refreshSection(suggestion.sectionId);
    }
  }

  /** Accept all of a section's pending suggestions. */
  async acceptAll(sectionId: string): Promise<boolean> {
    const key = `section:${sectionId}`;
    if (this.resolving().has(key)) return false;
    this.markResolving(key, true);
    const accepted = this.suggestionsOf(sectionId).map((s) => ({
      suggestion: { ...s, status: 'Accepted' as const },
      blocks: this.undoableBlocks(s),
    }));
    try {
      await firstValueFrom(this.api.acceptAll(sectionId));
      this.suggestions.update((list) => list.filter((s) => s.sectionId !== sectionId));
      this.review.adjust(-accepted.length);
      this.offerUndo($localize`Accepted all`, accepted);
      this.clearOutcome(sectionId);
      return true;
    } catch {
      return false;
    } finally {
      this.markResolving(key, false);
      void this.loadSuggestions();
      void this.refreshSection(sectionId);
    }
  }

  /** Says why the last one was rejected. */
  async explainReject(reason: RejectReason): Promise<void> {
    const suggestion = this.rejected();
    if (!suggestion) return;
    this.rejected.set(null);
    await firstValueFrom(this.api.explainReject(suggestion.id, reason)).catch(() => undefined);
  }

  /** What Undo asks back: the blocks it still changes, or those recorded for it until the document has been read. */
  private undoableBlocks(suggestion: Suggestion): string[] {
    const held = this.blocksOf(suggestion);
    return held.length > 0 ? held : (suggestion.blocks ?? []);
  }

  private offerUndo(label: string, resolved: { suggestion: Suggestion; blocks: string[] }[]): void {
    const undoable = resolved.filter((r) => r.blocks.length > 0);
    if (undoable.length === 0 || !this.canEdit()) this.toast.success(label);
    else this.toast.undo(label, () => void this.undo(undoable));
  }

  /** Puts suggestions back as they waited. The error interceptor says when one can't be any more. */
  private async undo(resolved: { suggestion: Suggestion; blocks: string[] }[]): Promise<void> {
    const generation = this.generation;
    this.rejected.set(null);
    for (const { suggestion, blocks } of resolved) {
      try {
        await firstValueFrom(this.api.undo(suggestion.id, blocks));
        if (suggestion.status !== 'Pending') this.review.adjust(1);
      } catch {
        // The others may still be possible.
      }
    }
    if (generation !== this.generation) return;
    void this.loadSuggestions();
    for (const id of new Set(resolved.map((r) => r.suggestion.sectionId)))
      if (id) void this.refreshSection(id);
  }

  isResolving(id: string): boolean {
    return this.resolving().has(id);
  }

  private markResolving(id: string, on: boolean): void {
    const next = new Set(this.resolving());
    if (on) next.add(id);
    else next.delete(id);
    this.resolving.set(next);
  }
}

function sameList(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((v, i) => v === b[i]);
}

function sameSet(a: readonly string[], b: readonly string[]): boolean {
  const set = new Set(a);
  return set.size === new Set(b).size && b.every((v) => set.has(v));
}
