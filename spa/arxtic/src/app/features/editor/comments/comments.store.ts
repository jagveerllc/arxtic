import { DestroyRef, Injectable, InjectionToken, computed, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { Subject, firstValueFrom } from 'rxjs';
import type { Editor } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { TextSelection } from '@tiptap/pm/state';
import { isUuid, listCommentThreads, pointsFromSelection } from '@arxtic/doc-core';
import { scrollBehavior } from '@jagveerllc/platform/ui';
import type { DocumentDetail } from '@/api/documents';
import { commentHighlightsKey } from './comment-highlights';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import { fromBody, type PickedMention } from './comment-body';
import { CommentsApiService } from './comments-api';
import {
  COMMENT_PROBLEMS,
  type Comment,
  type CommentReactionKey,
  type CommentThread,
  type CommentThreadStatus,
} from './comment-types';
import { trackRange, type TrackedRange } from './range-tracker';
import { openSectionsAround } from '../node-views/open-sections';

/** How often the threads are read again while the Comments panel is open and the page visible. */
export const COMMENTS_POLL_MS = new InjectionToken<number>('COMMENTS_POLL_MS', {
  providedIn: 'root',
  factory: () => 20_000,
});

/** The document's comment marks are read this long after a change (remote changes arrive in bursts). */
const SCAN_DELAY_MS = 300;

type LoadState = 'idle' | 'loading' | 'ready' | 'error';

/** A comment being written: on the text it was started on (followed as the document changes), or on the whole document. */
export interface CommentDraft {
  range: TrackedRange | null;
  /** The selected text, as the thread will quote it. */
  quote: string | null;
}

/** In memory only. A pending request can finish while its panel is closed. */
export class CommentComposition {
  readonly text;
  readonly sending = signal(false);
  readonly error = signal<string | null>(null);
  readonly original: string;
  picked: PickedMention[];

  constructor(
    readonly key: string,
    initial: string
  ) {
    const { text, picked } = fromBody(initial);
    this.original = text;
    this.text = signal(text);
    this.picked = picked;
  }
}

/**
 * The open document's comment threads (C19): read from the API, kept in step with the document's comment marks (a
 * new mark means someone started a thread), and changed through the comment routes. One per editor page; the
 * Comments panel, the highlights and the selection menu read it.
 */
@Injectable()
export class CommentsStore {
  private readonly api = inject(CommentsApiService);
  private readonly routes = inject(EDITOR_DOCUMENT_API);
  private routeBase = '';
  private readonly compositions = signal<ReadonlyMap<string, CommentComposition>>(new Map());
  readonly hasDrafts = computed(() => this.compositions().size > 0);

  composition(key: string): CommentComposition | undefined {
    return this.compositions().get(key);
  }

  remember(body: CommentComposition): void {
    if (body.text() === body.original && !body.sending()) return this.forget(body);
    if (this.composition(body.key) !== body)
      this.compositions.update((map) => new Map(map).set(body.key, body));
  }

  forget(body: CommentComposition): void {
    if (this.composition(body.key) !== body) return;
    const next = new Map(this.compositions());
    next.delete(body.key);
    this.compositions.set(next);
  }

  private readonly pollMs = inject(COMMENTS_POLL_MS);

  readonly document = signal<DocumentDetail | null>(null);
  readonly editor = signal<Editor | null>(null);
  /** The person at this end, from their collab token. */
  readonly userId = signal<string | null>(null);

  readonly threads = signal<CommentThread[]>([]);
  readonly state = signal<LoadState>('idle');
  readonly nextCursor = signal<string | null>(null);
  readonly filter = signal<CommentThreadStatus>('Open');
  /** The thread shown as current: its text is marked more strongly, and its card in the panel. */
  readonly active = signal<string | null>(null);
  /** The threads the document has marks for now, in document order. */
  readonly docThreads = signal<string[]>([]);
  readonly draft = signal<CommentDraft | null>(null);
  /** Threads and comments being changed: their buttons wait. */
  readonly busy = signal<ReadonlySet<string>>(new Set());
  /** Asks the page to open the Comments panel. */
  readonly panelRequested = new Subject<void>();

  /** Comment access and above, and not in the trash: reading and writing comments (C16.1). */
  readonly canComment = computed(() => {
    const document = this.document();
    return !!document && document.access !== 'View' && !document.deletedAt;
  });
  /** Edit access: resolving any thread, deleting any comment or thread. */
  readonly canModerate = computed(
    () => this.document()?.access === 'Edit' && !this.document()?.deletedAt
  );

  readonly shown = computed(() => this.threads().filter((t) => t.status === this.filter()));
  readonly openCount = computed(() => this.threads().filter((t) => t.status === 'Open').length);
  /** Threads highlighted in the document: the open ones the list holds (marks of unknown threads are ignored). */
  readonly highlighted = computed(
    () =>
      new Set(
        this.threads()
          .filter((t) => t.status === 'Open')
          .map((t) => t.id)
      )
  );

  private generation = 0;
  private detach: (() => void) | null = null;
  private scanTimer: ReturnType<typeof setTimeout> | null = null;
  private pollTimer: ReturnType<typeof setTimeout> | null = null;
  private inFlight: Promise<void> | null = null;
  private again = false;
  private watching = false;
  /** Threads read from pages after the first. */
  private readonly laterPage = new Set<string>();
  /**
   * Threads the document marks that the last read didn't list (past its first page, or deleted): edits don't ask for
   * them again, only a read made for another reason does.
   */
  private unlisted = new Set<string>();

  constructor() {
    inject(DestroyRef).onDestroy(() => this.close());
  }

  // ─── Lifecycle ────────────────────────────────────────────────────────────────────────────────────────────

  /** Follows the page's editor and document. Replaces whatever it followed before. */
  attach(editor: Editor, document: DocumentDetail, userId: string | null): void {
    const base = this.routes.routesBase();
    const sameDocument =
      this.document()?.id === document.id && this.userId() === userId && this.routeBase === base;
    this.routeBase = base;
    this.detachEditor();
    if (!sameDocument) this.reset();
    this.editor.set(editor);
    this.setDocument(document);
    this.userId.set(userId);
    const schedule = ({ transaction }: { transaction: { docChanged: boolean } }) => {
      if (transaction.docChanged && !this.scanTimer)
        this.scanTimer = setTimeout(() => this.scan(), SCAN_DELAY_MS);
    };
    const select = () => this.followCaret(editor);
    editor.on('transaction', schedule);
    editor.on('selectionUpdate', select);
    const onVisible = () => {
      if (globalThis.document?.visibilityState === 'visible' && this.watching) void this.load();
    };
    globalThis.document?.addEventListener('visibilitychange', onVisible);
    this.detach = () => {
      editor.off('transaction', schedule);
      editor.off('selectionUpdate', select);
      globalThis.document?.removeEventListener('visibilitychange', onVisible);
    };
    this.scan();
    this.refreshHighlights();
  }

  /** The page's document changed (a level change, its title saved). */
  setDocument(document: DocumentDetail): void {
    const could = this.canComment();
    this.document.set(document);
    // A reader reconnect can keep the same document id. Forget its comments, drafts and outstanding requests.
    if (could && !this.canComment()) this.reset();
    if (!could && this.canComment() && this.watching) void this.load();
  }

  /** The Comments panel is open: threads are read now, and again every so often. */
  watch(on: boolean): void {
    this.watching = on;
    if (on) {
      if (this.state() !== 'loading') void this.load();
    } else if (this.pollTimer) {
      clearTimeout(this.pollTimer);
      this.pollTimer = null;
    }
  }

  close(): void {
    this.detachEditor();
    this.reset();
    this.editor.set(null);
    this.document.set(null);
  }

  private detachEditor(): void {
    this.detach?.();
    this.detach = null;
    if (this.scanTimer) clearTimeout(this.scanTimer);
    this.scanTimer = null;
  }

  private reset(): void {
    this.generation++;
    this.compositions.set(new Map());
    if (this.pollTimer) clearTimeout(this.pollTimer);
    this.pollTimer = null;
    this.draft()?.range?.stop();
    this.draft.set(null);
    this.threads.set([]);
    this.state.set('idle');
    this.nextCursor.set(null);
    this.active.set(null);
    this.docThreads.set([]);
    this.busy.set(new Set());
    this.inFlight = null;
    this.again = false;
    this.laterPage.clear();
    this.unlisted = new Set();
  }

  // ─── Reading ──────────────────────────────────────────────────────────────────────────────────────────────

  thread(id: string | null | undefined): CommentThread | undefined {
    return id ? this.threads().find((t) => t.id === id) : undefined;
  }

  isBusy(id: string): boolean {
    return this.busy().has(id);
  }

  /** The person may change this comment: theirs, not deleted, and they can still comment. */
  isOwn(comment: Comment): boolean {
    return this.canComment() && !comment.deleted && comment.author.id === this.userId();
  }

  /** The thread may be deleted: by its author while nobody else has replied, or by someone who can edit (C19.5). */
  canDeleteThread(thread: CommentThread): boolean {
    if (!this.canComment()) return false;
    if (this.canModerate()) return true;
    const me = this.userId();
    return thread.createdBy.id === me && thread.comments.every((c) => c.author.id === me);
  }

  /**
   * Reads the document's comment marks, and the threads when the document has one the list doesn't (the first time,
   * or someone started a thread): the highlights need them. A document without comments reads none until the
   * Comments tab opens.
   */
  scan(): void {
    this.scanTimer = null;
    const editor = this.editor();
    if (!editor || editor.isDestroyed) return;
    const ids = listCommentThreads(editor.state.doc).map((t) => t.threadId);
    const before = this.docThreads();
    if (ids.length !== before.length || ids.some((id, i) => id !== before[i]))
      this.docThreads.set(ids);
    const known = new Set(this.threads().map((t) => t.id));
    if (
      this.canComment() &&
      this.state() !== 'error' &&
      ids.some((id) => !known.has(id) && !this.unlisted.has(id))
    )
      void this.load();
  }

  /** The first page of threads, read again; one request at a time. Quiet: the panel says when it can't read them. */
  load(): Promise<void> {
    const document = this.document();
    if (!document || !this.canComment()) return Promise.resolve();
    if (this.inFlight) {
      this.again = true;
      return this.inFlight;
    }
    const generation = this.generation;
    if (this.state() !== 'ready') this.state.set('loading');
    this.inFlight = firstValueFrom(this.api.threads(document.id, 'All', null, { quiet: true }))
      .then((page) => {
        if (generation !== this.generation) return;
        // Threads read from later pages ("Show more") stay as they were read.
        const first = new Set(page.items.map((t) => t.id));
        const later = this.threads().filter((t) => this.laterPage.has(t.id) && !first.has(t.id));
        this.threads.set([...page.items, ...later]);
        if (later.length === 0) this.nextCursor.set(page.nextCursor);
        const listed = new Set(this.threads().map((t) => t.id));
        this.unlisted = new Set(this.docThreads().filter((id) => !listed.has(id)));
        this.state.set('ready');
        this.refreshHighlights();
      })
      .catch(() => {
        if (generation === this.generation && this.state() !== 'ready') this.state.set('error');
      })
      .finally(() => {
        if (generation !== this.generation) return;
        this.inFlight = null;
        if (this.again) {
          this.again = false;
          void this.load();
        } else {
          this.schedulePoll();
        }
      });
    return this.inFlight;
  }

  /** The next page of threads (older activity). */
  async loadMore(): Promise<void> {
    const document = this.document();
    const cursor = this.nextCursor();
    if (!document || !cursor) return;
    const generation = this.generation;
    try {
      const page = await firstValueFrom(
        this.api.threads(document.id, 'All', cursor, { quiet: true })
      );
      if (generation !== this.generation) return;
      const known = new Set(this.threads().map((t) => t.id));
      const fresh = page.items.filter((t) => !known.has(t.id));
      for (const t of fresh) this.laterPage.add(t.id);
      this.threads.update((list) => [...list, ...fresh]);
      this.nextCursor.set(page.nextCursor);
      this.refreshHighlights();
    } catch {
      // The button stays; the next try reads it again.
    }
  }

  private schedulePoll(): void {
    if (this.pollTimer) clearTimeout(this.pollTimer);
    this.pollTimer = null;
    if (!this.watching || !this.canComment()) return;
    const generation = this.generation;
    this.pollTimer = setTimeout(() => {
      this.pollTimer = null;
      if (generation !== this.generation) return;
      if (globalThis.document?.visibilityState === 'hidden') return this.schedulePoll();
      void this.load();
    }, this.pollMs);
  }

  // ─── The document ─────────────────────────────────────────────────────────────────────────────────────────

  /** The document range a thread's marks cover now (first to last), or null. */
  rangeOf(threadId: string): { from: number; to: number } | null {
    const editor = this.editor();
    return editor && !editor.isDestroyed ? threadRange(editor.state.doc, threadId) : null;
  }

  /**
   * Makes a thread the current one: marked in the document and in the panel. With `reveal`, its text is brought
   * into view and selected (from the panel); otherwise the panel is asked to open (from the document).
   */
  activate(threadId: string | null, options: { reveal?: boolean } = {}): void {
    if (threadId !== null && !isUuid(threadId)) return;
    this.active.set(threadId);
    this.refreshHighlights();
    if (!threadId) return;
    if (options.reveal) {
      const editor = this.editor();
      const range = this.rangeOf(threadId);
      if (!editor || !range) return;
      openSectionsAround(editor.view, range.from);
      editor.view.dispatch(
        editor.state.tr
          .setSelection(TextSelection.create(editor.state.doc, range.from, range.to))
          .setMeta('addToHistory', false)
      );
      const element = editor.view.domAtPos(range.from).node;
      (element instanceof Element ? element : element.parentElement)?.scrollIntoView?.({
        block: 'center',
        behavior: scrollBehavior(),
      });
    } else {
      this.panelRequested.next();
    }
  }

  /** A caret inside a highlighted thread makes it the current one (the keyboard's way to a thread). */
  private followCaret(editor: Editor): void {
    const { selection } = editor.state;
    if (!this.watching || !selection.empty) return;
    const highlighted = this.highlighted();
    const id = threadsAt(editor.state.doc, selection.from).find((t) => highlighted.has(t)) ?? null;
    if (id && id !== this.active()) {
      this.active.set(id);
      this.refreshHighlights();
    }
  }

  /** The highlights follow the list (resolved threads aren't marked) and the current thread. */
  refreshHighlights(): void {
    const editor = this.editor();
    if (!editor || editor.isDestroyed) return;
    editor.view.dispatch(
      editor.state.tr.setMeta(commentHighlightsKey, true).setMeta('addToHistory', false)
    );
  }

  // ─── Writing ──────────────────────────────────────────────────────────────────────────────────────────────

  /**
   * Starts a comment on the editor's selection, or on the whole document when the selection holds nothing a comment
   * can cover (doc-core's `pointsFromSelection` is null: empty, only code or a mention). The panel opens on it.
   */
  startDraft(): void {
    const editor = this.editor();
    if (!editor || !this.canComment()) return;
    // A second selection must not silently move an unfinished comment to a new passage.
    if (this.composition('new')) {
      this.panelRequested.next();
      return;
    }
    this.draft()?.range?.stop();
    const { from, to } = editor.state.selection;
    const points = from < to ? pointsFromSelection(editor.state.doc, from, to) : null;
    this.draft.set(
      points
        ? { range: trackRange(editor, from, to), quote: points.quote }
        : { range: null, quote: null }
    );
    this.filter.set('Open');
    this.panelRequested.next();
  }

  /** A comment on the whole document. */
  startDocumentDraft(): void {
    if (!this.canComment() || this.composition('new')) return;
    this.draft()?.range?.stop();
    this.draft.set({ range: null, quote: null });
    this.filter.set('Open');
  }

  cancelDraft(): void {
    this.draft()?.range?.stop();
    this.draft.set(null);
  }

  /**
   * Posts the draft. An anchored one is sent with its points computed now, on the text it followed; when the text
   * changed under it on the way (409 `anchor-moved`), the points are computed again and it's sent once more (C19.5).
   * Resolves to null, or to what went wrong (the draft stays).
   */
  async submitDraft(body: string): Promise<string | null> {
    const document = this.document();
    const draft = this.draft();
    if (!document || !draft) return null;
    const generation = this.generation;
    const anchor = () => {
      const editor = this.editor();
      const range = draft.range?.current();
      if (!editor || !range) return null;
      return pointsFromSelection(editor.state.doc, range.from, range.to);
    };
    const send = (points: ReturnType<typeof anchor>) =>
      firstValueFrom(
        this.api.startThread(document.id, {
          anchor: points ? { start: points.start, end: points.end, quote: points.quote } : null,
          body,
        })
      );
    let points = draft.range ? anchor() : null;
    if (draft.range && !points)
      return $localize`The text you commented on is gone. Cancel, and select it again.`;
    try {
      let thread: CommentThread;
      try {
        thread = await send(points);
      } catch (error) {
        if (!draft.range || problemCode(error) !== COMMENT_PROBLEMS.anchorMoved) throw error;
        points = anchor();
        if (!points)
          return $localize`The text you commented on is gone. Cancel, and select it again.`;
        thread = await send(points);
      }
      if (generation !== this.generation) return null;
      draft.range?.stop();
      this.draft.set(null);
      this.threads.update((list) => [thread, ...list.filter((t) => t.id !== thread.id)]);
      this.filter.set('Open');
      this.activate(thread.id);
      return null;
    } catch (error) {
      if (problemCode(error) === COMMENT_PROBLEMS.anchorMoved) {
        return $localize`The text changed while you were writing. Cancel, select it again and comment.`;
      }
      return commentErrorMessage(error);
    }
  }

  /** A reply; one to a resolved thread reopens it. Resolves to null, or to what went wrong. */
  async reply(thread: CommentThread, body: string): Promise<string | null> {
    return this.change(thread.id, async () => {
      const comment = await firstValueFrom(this.api.reply(thread.id, body));
      this.updateThread(thread.id, (t) => ({
        ...t,
        status: 'Open',
        comments: [...t.comments, comment],
      }));
    });
  }

  async edit(comment: Comment, body: string): Promise<string | null> {
    return this.change(comment.id, async () => {
      const updated = await firstValueFrom(this.api.edit(comment.id, body));
      this.updateThread(comment.threadId, (t) => ({
        ...t,
        comments: t.comments.map((c) => (c.id === updated.id ? updated : c)),
      }));
    });
  }

  async deleteComment(comment: Comment): Promise<void> {
    await this.change(comment.id, async () => {
      await firstValueFrom(this.api.deleteComment(comment.id));
      this.updateThread(comment.threadId, (t) => ({
        ...t,
        comments: t.comments.map((c) =>
          c.id === comment.id ? { ...c, body: '', deleted: true, mentions: [], reactions: [] } : c
        ),
      }));
    });
  }

  /** Adds the caller's reaction to a comment, or takes it back when they already reacted with it (C19.8). */
  async toggleReaction(comment: Comment, reaction: CommentReactionKey): Promise<void> {
    const reacted = comment.reactions.some((r) => r.reaction === reaction && r.reacted);
    await this.change(`${comment.id}:${reaction}`, async () => {
      const updated = await firstValueFrom(
        reacted ? this.api.unreact(comment.id, reaction) : this.api.react(comment.id, reaction)
      );
      this.updateThread(comment.threadId, (t) => ({
        ...t,
        comments: t.comments.map((c) => (c.id === updated.id ? updated : c)),
      }));
    });
  }

  /** Assigns a thread to someone who can comment (a resolved one reopens), or to nobody. Resolves to what went wrong. */
  async assign(thread: CommentThread, userId: string | null): Promise<string | null> {
    const error = await this.change(
      thread.id,
      async () => this.replaceThread(await firstValueFrom(this.api.assign(thread.id, userId))),
      userId
        ? $localize`The thread couldn't be assigned`
        : $localize`The assignment couldn't be taken off`
    );
    this.refreshHighlights();
    return error;
  }

  async resolve(thread: CommentThread): Promise<void> {
    await this.change(thread.id, async () =>
      this.replaceThread(await firstValueFrom(this.api.resolve(thread.id)))
    );
    if (this.active() === thread.id) this.active.set(null);
    this.refreshHighlights();
  }

  async reopen(thread: CommentThread): Promise<void> {
    await this.change(thread.id, async () =>
      this.replaceThread(await firstValueFrom(this.api.reopen(thread.id)))
    );
    this.refreshHighlights();
  }

  async deleteThread(thread: CommentThread): Promise<void> {
    await this.change(thread.id, async () => {
      await firstValueFrom(this.api.deleteThread(thread.id));
      this.threads.update((list) => list.filter((t) => t.id !== thread.id));
      if (this.active() === thread.id) this.active.set(null);
    });
    this.refreshHighlights();
  }

  /** Runs a change while its thread or comment is busy. Errors the interceptor didn't show come back as text. */
  private async change(
    id: string,
    run: () => Promise<void>,
    failed?: string
  ): Promise<string | null> {
    if (this.isBusy(id)) return $localize`Another change is still saving. Try again in a moment.`;
    const generation = this.generation;
    this.markBusy(id, true);
    try {
      await run();
      return null;
    } catch (error) {
      if (generation !== this.generation) return null;
      // A thread or comment someone else removed meanwhile: the list is read again.
      if (error instanceof HttpErrorResponse && error.status === 404) void this.load();
      return commentErrorMessage(error, failed);
    } finally {
      if (generation === this.generation) this.markBusy(id, false);
    }
  }

  private updateThread(id: string, update: (thread: CommentThread) => CommentThread): void {
    this.threads.update((list) => list.map((t) => (t.id === id ? update(t) : t)));
  }

  private replaceThread(thread: CommentThread): void {
    this.updateThread(thread.id, () => thread);
  }

  private markBusy(id: string, on: boolean): void {
    const next = new Set(this.busy());
    if (on) next.add(id);
    else next.delete(id);
    this.busy.set(next);
  }
}

/** The threads whose marks cover `pos` (the text just after it), innermost range first. */
export function threadsAt(doc: PMNode, pos: number): string[] {
  const $pos = doc.resolve(Math.min(pos, doc.content.size));
  const marks = [...($pos.nodeAfter?.marks ?? []), ...($pos.nodeBefore?.marks ?? [])];
  const ids = new Set<string>();
  for (const mark of marks) {
    const id = mark.attrs['threadId'];
    if (mark.type.name === 'comment' && isUuid(id)) ids.add(id);
  }
  return [...ids].sort((a, b) => length(doc, a) - length(doc, b));
}

function length(doc: PMNode, threadId: string): number {
  const range = threadRange(doc, threadId);
  return range ? range.to - range.from : Infinity;
}

/** The document range from a thread's first marked character to its last. */
export function threadRange(doc: PMNode, threadId: string): { from: number; to: number } | null {
  let from = -1;
  let to = -1;
  doc.descendants((node, pos) => {
    if (!node.isText) return true;
    if (node.marks.some((m) => m.type.name === 'comment' && m.attrs['threadId'] === threadId)) {
      if (from < 0) from = pos;
      to = pos + node.nodeSize;
    }
    return false;
  });
  return from >= 0 ? { from, to } : null;
}

/** What to say beside a comment that couldn't be posted: the API's reason when it gives one. */
export function commentErrorMessage(
  error: unknown,
  failed = $localize`The comment couldn't be posted`
): string {
  return errorMessage(error, {
    network: $localize`${failed}:failed:: there's no connection. Try again.`,
    other: $localize`${failed}:failed:. Try again.`,
  });
}
