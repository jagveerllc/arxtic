import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import type { JSONContent } from '@tiptap/core';
import { TextSelection } from '@tiptap/pm/state';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testDocumentDetail } from '@/features/projects/testing';
import type { DocumentDetail } from '@/api/documents';
import { positionOf, testEditor } from '../testing';
import { CommentsApiService } from './comments-api';
import { CommentHighlights } from './comment-highlights';
import {
  COMMENTS_POLL_MS,
  CommentsStore,
  commentErrorMessage,
  threadRange,
  threadsAt,
} from './comments.store';
import type { CommentThread } from './comment-types';
import { testComment, testThread } from './testing';

const DOC = '/api/workspaces/acme/documents/d1';
const BLOCK = '00000000-0000-4000-8000-000000000001';
const T1 = '11111111-1111-4111-8111-111111111111';
const T2 = '22222222-2222-4222-8222-222222222222';
const ME = '33333333-3333-4333-8333-333333333333';
const OTHER = '44444444-4444-4444-8444-444444444444';

const text = (value: string, threads: string[] = []): JSONContent => ({
  type: 'text',
  text: value,
  ...(threads.length
    ? { marks: threads.map((threadId) => ({ type: 'comment', attrs: { threadId } })) }
    : {}),
});
const doc = (...content: JSONContent[]): JSONContent => ({
  type: 'doc',
  content: [{ type: 'paragraph', attrs: { id: BLOCK }, content }],
});

/** The document has no comment marks unless the test gives some: then the threads are read at once. */
function setup(
  content: JSONContent = doc(text('Starter is priced monthly.')),
  document: Partial<DocumentDetail> = {}
) {
  TestBed.configureTestingModule({
    providers: [
      CommentsApiService,
      CommentsStore,
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
      { provide: COMMENTS_POLL_MS, useValue: 60_000 },
    ],
  });
  const store = TestBed.inject(CommentsStore);
  const editor = testEditor(content, {
    editable: false,
    extensions: [
      CommentHighlights.configure({
        shown: () => store.highlighted(),
        active: () => store.active(),
      }),
    ],
  });
  store.attach(editor, testDocumentDetail({ id: 'd1', access: 'Comment', ...document }), ME);
  const http = TestBed.inject(HttpTestingController);
  const listed = (threads: CommentThread[], next: string | null = null) =>
    http
      .expectOne((r) => r.method === 'GET' && r.url === `${DOC}/comments`)
      .flush({ items: threads, nextCursor: next });
  const tick = () => new Promise((r) => setTimeout(r, 0));
  return { store, editor, http, listed, tick };
}

const highlighted = (root: ParentNode) =>
  Array.from(root.querySelectorAll('[data-comment-highlight]')).map((e) =>
    e.getAttribute('data-comment-highlight')
  );

describe('CommentsStore', () => {
  afterEach(() => {
    try {
      TestBed.inject(HttpTestingController).verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  it('reads the threads when the panel opens, quietly, and the next page on demand', async () => {
    const { store, http, listed, tick } = setup();
    store.watch(true);
    const request = http.expectOne((r) => r.url === `${DOC}/comments`);
    expect(request.request.params.get('status')).toBe('All');
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush({ items: [testThread()], nextCursor: 'page-2' });
    await tick();
    expect(store.state()).toBe('ready');
    expect(store.shown().map((t) => t.id)).toEqual([T1]);
    expect(store.nextCursor()).toBe('page-2');

    const more = store.loadMore();
    const page2 = http.expectOne(
      (r) => r.url === `${DOC}/comments` && r.params.get('cursor') === 'page-2'
    );
    page2.flush({ items: [testThread({ id: T2, status: 'Resolved' })], nextCursor: null });
    await more;
    expect(store.threads().map((t) => t.id)).toEqual([T1, T2]);
    expect(store.nextCursor()).toBeNull();
    store.filter.set('Resolved');
    expect(store.shown().map((t) => t.id)).toEqual([T2]);
    // Read again: the later page's thread stays.
    void store.load();
    listed([testThread()], 'page-2');
    await tick();
    expect(store.threads().map((t) => t.id)).toEqual([T1, T2]);
    store.watch(false);
    void listed;
  });

  it('drops cached and in-flight threads on a demotion, and repopulates the open panel on a promotion', async () => {
    const { store, editor, listed, tick } = setup();
    store.watch(true);
    listed([testThread()], 'page-2');
    await tick();
    store.startDocumentDraft();
    const pending = store.load();
    store.attach(editor, testDocumentDetail({ id: 'd1', access: 'View' }), ME);
    listed([testThread({ id: T2 })]);
    await pending;
    expect(store.openCount()).toBe(0);
    expect(store.nextCursor()).toBeNull();
    expect(store.draft()).toBeNull();
    store.attach(editor, testDocumentDetail({ id: 'd1', access: 'Comment' }), ME);
    listed([testThread()]);
    await tick();
    expect(store.openCount()).toBe(1);
    store.watch(false);
  });

  it('reads nothing for View access or a document in the trash', () => {
    const viewer = setup(undefined, { access: 'View' });
    viewer.store.watch(true);
    expect(viewer.store.canComment()).toBe(false);
    viewer.http.expectNone((r) => r.url.endsWith('/comments'));
    TestBed.resetTestingModule();
    const trashed = setup(undefined, { access: 'Edit', deletedAt: '2026-11-01T00:00:00Z' });
    trashed.store.watch(true);
    expect(trashed.store.canComment()).toBe(false);
    trashed.http.expectNone((r) => r.url.endsWith('/comments'));
  });

  it('reads the threads when the document has comment marks, and again when it gains a thread it has none for', async () => {
    vi.useFakeTimers();
    try {
      const { store, editor, http, listed } = setup(
        doc(text('Starter is '), text('priced', [T1]), text(' monthly.'))
      );
      // The marks are there: the list is read for the highlights, without the panel.
      listed([testThread()]);
      await vi.advanceTimersByTimeAsync(0);
      // The collab service writes a new thread's mark: a remote change.
      const from = positionOf(editor, 'monthly');
      editor.view.dispatch(
        editor.state.tr
          .addMark(from, from + 7, editor.schema.marks['comment']!.create({ threadId: T2 }))
          .setMeta('y-sync$', { isChangeOrigin: true })
      );
      await vi.advanceTimersByTimeAsync(300);
      expect(store.docThreads()).toEqual([T1, T2]);
      listed([testThread({ id: T2 }), testThread()]);
      await vi.advanceTimersByTimeAsync(0);
      expect(store.threads().map((t) => t.id)).toEqual([T2, T1]);
      http.expectNone((r) => r.url.endsWith('/comments'));
    } finally {
      vi.useRealTimers();
    }
  });

  it('asks once for a marked thread the list does not have, not after every edit', async () => {
    vi.useFakeTimers();
    try {
      const { editor, http, listed } = setup(
        doc(text('Starter is '), text('priced', [T1]), text(' monthly', [T2]))
      );
      listed([testThread()]);
      await vi.advanceTimersByTimeAsync(0);
      for (const typed of ['a', 'b']) {
        editor.view.dispatch(editor.state.tr.insertText(typed, 1));
        await vi.advanceTimersByTimeAsync(400);
        http.expectNone((r) => r.url.endsWith('/comments'));
      }
    } finally {
      vi.useRealTimers();
    }
  });

  it('highlights the open threads the list holds, the current one more strongly; marks of unknown threads get none', async () => {
    const T3 = '99999999-9999-4999-8999-999999999999';
    const { store, editor, listed, tick } = setup(
      doc(text('one', [T1]), text(' two', [T2]), text(' three', [T3]))
    );
    expect(highlighted(editor.view.dom)).toEqual([]);
    listed([testThread(), testThread({ id: T2, status: 'Resolved' })]);
    await tick();
    expect(highlighted(editor.view.dom)).toEqual([T1]);
    store.activate(T1, { reveal: true });
    expect(editor.view.dom.querySelector('.editor-comment.is-active')?.textContent).toBe('one');
    expect(editor.state.selection.from).toBe(1);
    expect(editor.state.selection.to).toBe(4);
  });

  it("starts a draft on the selection, and posts it with the selection's points and quote (C19.2)", async () => {
    const { store, editor, http, tick } = setup();
    const opened = vi.fn();
    store.panelRequested.subscribe(opened);
    const from = positionOf(editor, 'monthly');
    editor.view.dispatch(
      editor.state.tr.setSelection(TextSelection.create(editor.state.doc, from, from + 7))
    );
    store.startDraft();
    expect(opened).toHaveBeenCalled();
    expect(store.draft()!.quote).toBe('monthly');

    // Text typed before the range meanwhile: the range follows its words.
    editor.view.dispatch(
      editor.state.tr.insertText('Really, ', 1).setMeta('y-sync$', { isChangeOrigin: true })
    );
    const posted = store.submitDraft('Per month?');
    const request = http.expectOne({ method: 'POST', url: `${DOC}/comments` });
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    expect(request.request.body).toEqual({
      anchor: {
        start: { block: BLOCK, offset: 26 },
        end: { block: BLOCK, offset: 33 },
        quote: 'monthly',
      },
      body: 'Per month?',
    });
    request.flush(
      testThread({ id: T2, anchor: { quote: 'monthly', blocks: [BLOCK], state: 'Anchored' } })
    );
    expect(await posted).toBeNull();
    await tick();
    expect(store.draft()).toBeNull();
    expect(store.threads()[0]!.id).toBe(T2);
    expect(store.active()).toBe(T2);
  });

  it('computes the points again once when the anchor moved on the way (409 anchor-moved), then says so', async () => {
    const { store, editor, http } = setup();
    const from = positionOf(editor, 'monthly');
    editor.view.dispatch(
      editor.state.tr.setSelection(TextSelection.create(editor.state.doc, from, from + 7))
    );
    store.startDraft();
    const posted = store.submitDraft('Hm');
    http
      .expectOne({ method: 'POST', url: `${DOC}/comments` })
      .flush({ type: 'anchor-moved' }, { status: 409, statusText: 'Conflict' });
    await new Promise((r) => setTimeout(r, 0));
    const retry = http.expectOne({ method: 'POST', url: `${DOC}/comments` });
    expect((retry.request.body as { anchor: { quote: string } }).anchor.quote).toBe('monthly');
    retry.flush({ type: 'anchor-moved' }, { status: 409, statusText: 'Conflict' });
    expect(await posted).toContain('The text changed');
    expect(store.draft()).not.toBeNull();
    void editor;
  });

  it('offers a comment on the whole document when the selection holds nothing to comment on', async () => {
    const { store, http } = setup();
    store.startDraft();
    expect(store.draft()).toEqual({ range: null, quote: null });
    const posted = store.submitDraft('General note');
    const request = http.expectOne({ method: 'POST', url: `${DOC}/comments` });
    expect(request.request.body).toEqual({ anchor: null, body: 'General note' });
    request.flush(testThread({ id: T2, anchor: null }));
    expect(await posted).toBeNull();
  });

  it('says why a comment could not be posted, keeping the draft', async () => {
    const { store, http } = setup();
    store.startDocumentDraft();
    const posted = store.submitDraft('x');
    http
      .expectOne({ method: 'POST', url: `${DOC}/comments` })
      .flush(
        { type: 'invalid-comment', detail: 'A comment can mention at most 20 people.' },
        { status: 422, statusText: 'Unprocessable' }
      );
    expect(await posted).toBe('A comment can mention at most 20 people.');
    expect(store.draft()).not.toBeNull();
  });

  it('replies (reopening a resolved thread), edits and deletes comments, resolves, reopens and deletes threads', async () => {
    const { store, http, listed, tick } = setup();
    store.watch(true);
    listed([testThread({ status: 'Resolved' })]);
    await tick();
    const thread = store.threads()[0]!;

    const reply = store.reply(thread, 'Again');
    const replied = http.expectOne({
      method: 'POST',
      url: `/api/workspaces/acme/comment-threads/${T1}/replies`,
    });
    expect(replied.request.body).toEqual({ body: 'Again' });
    replied.flush(testComment({ id: 'c2', body: 'Again' }));
    expect(await reply).toBeNull();
    expect(store.thread(T1)!.status).toBe('Open');
    expect(store.thread(T1)!.comments.map((c) => c.id)).toEqual(['c1', 'c2']);

    const edit = store.edit(store.thread(T1)!.comments[1]!, 'Again, edited');
    http
      .expectOne({ method: 'PUT', url: '/api/workspaces/acme/comments/c2' })
      .flush(testComment({ id: 'c2', body: 'Again, edited', editedAt: 'now' }));
    expect(await edit).toBeNull();
    expect(store.thread(T1)!.comments[1]!.body).toBe('Again, edited');

    const removed = store.deleteComment(store.thread(T1)!.comments[1]!);
    http.expectOne({ method: 'DELETE', url: '/api/workspaces/acme/comments/c2' }).flush(null);
    await removed;
    expect(store.thread(T1)!.comments[1]).toMatchObject({ deleted: true, body: '' });

    const resolved = store.resolve(store.thread(T1)!);
    http
      .expectOne({ method: 'POST', url: `/api/workspaces/acme/comment-threads/${T1}/resolve` })
      .flush(testThread({ status: 'Resolved' }));
    await resolved;
    expect(store.thread(T1)!.status).toBe('Resolved');

    const reopened = store.reopen(store.thread(T1)!);
    http
      .expectOne({ method: 'POST', url: `/api/workspaces/acme/comment-threads/${T1}/reopen` })
      .flush(testThread());
    await reopened;
    expect(store.thread(T1)!.status).toBe('Open');

    const gone = store.deleteThread(store.thread(T1)!);
    http
      .expectOne({ method: 'DELETE', url: `/api/workspaces/acme/comment-threads/${T1}` })
      .flush(null);
    await gone;
    expect(store.threads()).toEqual([]);
    store.watch(false);
  });

  it("knows who may change what: one's own comments, threads nobody else answered, everything with Edit", () => {
    const { store } = setup();
    const mine = testThread();
    const answered = testThread({
      comments: [
        testComment(),
        testComment({ id: 'c2', author: { id: OTHER, name: 'Bo', isGuest: true } }),
      ],
    });
    expect(store.isOwn(mine.comments[0]!)).toBe(true);
    expect(store.isOwn(answered.comments[1]!)).toBe(false);
    expect(store.canDeleteThread(mine)).toBe(true);
    expect(store.canDeleteThread(answered)).toBe(false);
    store.setDocument(testDocumentDetail({ id: 'd1', access: 'Edit' }));
    expect(store.canDeleteThread(answered)).toBe(true);
    expect(store.canModerate()).toBe(true);
  });
});

describe('threadsAt, threadRange and commentErrorMessage', () => {
  it('finds the threads at a position, innermost first, and a thread’s whole range', () => {
    const editor = testEditor(doc(text('a', [T1]), text('bc', [T1, T2]), text('d', [T1])));
    expect(threadsAt(editor.state.doc, 2)).toEqual([T2, T1]);
    expect(threadRange(editor.state.doc, T1)).toEqual({ from: 1, to: 5 });
    expect(threadRange(editor.state.doc, '99999999-9999-4999-8999-999999999999')).toBeNull();
    editor.destroy();
  });

  it('turns API errors into words', () => {
    expect(commentErrorMessage(new Error('x'))).toContain("couldn't be posted");
  });
});
