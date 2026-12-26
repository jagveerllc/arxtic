import { setRegion } from '@jagveerllc/platform/i18n';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { JSONContent } from '@tiptap/core';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testDocumentDetail } from '@/features/projects/testing';
import type { DocumentAccess } from '@/api/documents';
import { testEditor } from '../testing';
import { CommentsApiService } from './comments-api';
import { CommentsPanelComponent } from './comments-panel';
import { COMMENTS_POLL_MS, CommentsStore } from './comments.store';
import type { CommentThread } from './comment-types';
import { testComment, testThread } from './testing';

const DOC = '/api/workspaces/acme/documents/d1';
const BLOCK = '00000000-0000-4000-8000-000000000001';
const T1 = '11111111-1111-4111-8111-111111111111';
const T2 = '22222222-2222-4222-8222-222222222222';
const ME = '33333333-3333-4333-8333-333333333333';
const ADA = '55555555-5555-4555-8555-555555555555';

const content: JSONContent = {
  type: 'doc',
  content: [
    {
      type: 'paragraph',
      attrs: { id: BLOCK },
      content: [
        { type: 'text', text: 'priced', marks: [{ type: 'comment', attrs: { threadId: T1 } }] },
        { type: 'text', text: ' monthly' },
      ],
    },
  ],
};

async function render(threads: CommentThread[], access: DocumentAccess = 'Comment') {
  TestBed.configureTestingModule({
    imports: [CommentsPanelComponent],
    providers: [
      CommentsApiService,
      CommentsStore,
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
      { provide: COMMENTS_POLL_MS, useValue: 60_000 },
    ],
  });
  const store = TestBed.inject(CommentsStore);
  const editor = testEditor(content, { editable: false });
  store.attach(editor, testDocumentDetail({ id: 'd1', access }), ME);
  const fixture = TestBed.createComponent(CommentsPanelComponent);
  fixture.componentRef.setInput('documentId', 'd1');
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  fixture.detectChanges();
  if (access !== 'View')
    http.expectOne((r) => r.url === `${DOC}/comments`).flush({ items: threads, nextCursor: null });
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(testId: string, root: ParentNode = element) =>
    root.querySelector<T>(`[data-testid="${testId}"]`);
  const all = (testId: string, root: ParentNode = element) =>
    Array.from(root.querySelectorAll<HTMLElement>(`[data-testid="${testId}"]`));
  const type = async (area: HTMLTextAreaElement, value: string) => {
    area.value = value;
    area.setSelectionRange(value.length, value.length);
    area.dispatchEvent(new Event('input'));
    await settle();
  };
  return { fixture, store, editor, http, settle, element, q, all, type };
}

describe('CommentsPanelComponent', () => {
  beforeEach(() => setRegion({ locale: 'en-GB' }));
  afterEach(() => setRegion({}));

  afterEach(() => {
    try {
      TestBed.inject(HttpTestingController).verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  it('lists open threads with their quote, comments and people; resolved ones behind the filter', async () => {
    const view = await render([
      testThread({
        comments: [
          testComment({ body: `See https://example.com, @[Ada](arxtic-user:${ADA}).` }),
          testComment({
            id: 'c2',
            author: { id: 'g1', name: 'Gil', isGuest: true },
            body: '<b>not bold</b>',
            editedAt: 'x',
          }),
          testComment({ id: 'c3', deleted: true, body: '' }),
          testComment({
            id: 'c4',
            author: { id: 'u4', name: 'Max', isGuest: false },
            body: 'Checked the source.',
            viaAgent: 'Claude Code',
          }),
        ],
      }),
      testThread({ id: T2, status: 'Resolved', anchor: null, resolvedBy: { id: ME, name: 'Ada' } }),
    ]);
    const threads = view.all('comment-thread');
    expect(threads).toHaveLength(1);
    expect(view.q('comment-quote')!.textContent).toContain('priced');
    const [first, second, third, fourth] = view.all('comment', threads[0]!);
    const link = first!.querySelector('a')!;
    expect(link.getAttribute('href')).toBe('https://example.com');
    expect(link.getAttribute('rel')).toBe('nofollow ugc noopener noreferrer');
    expect(view.q('comment-mention', first)!.textContent).toBe('@Ada');
    expect(second!.textContent).toContain('Guest');
    expect(second!.textContent).toContain('(edited)');
    expect(second!.querySelector('b')).toBeNull();
    expect(second!.textContent).toContain('<b>not bold</b>');
    expect(third!.textContent).toContain('Comment deleted');
    // A comment an agent wrote is its person's, shown via the agent; the others name no agent.
    expect(fourth!.querySelector('.comment-author')!.textContent).toBe('Max');
    expect(view.q('comment-via', fourth)!.textContent!.trim()).toBe('via Claude Code');
    expect(view.all('comment-via', threads[0]!)).toHaveLength(1);
    // Only one's own comments can be edited.
    expect(view.all('comment-edit', threads[0]!)).toHaveLength(1);

    view.q<HTMLButtonElement>('comments-filter-Resolved')!.click();
    await view.settle();
    expect(view.all('comment-thread')).toHaveLength(1);
    expect(view.element.textContent).toContain('On the whole document');
    expect(view.element.textContent).toContain('Resolved by Ada');
    expect(view.q('comment-reopen')).not.toBeNull();
    view.fixture.destroy();
  });

  it('moves between Open and Resolved with the arrow keys, as a radio group', async () => {
    const view = await render([]);
    const open = view.q<HTMLButtonElement>('comments-filter-Open')!;
    expect(open.getAttribute('role')).toBe('radio');
    expect(open.getAttribute('aria-checked')).toBe('true');
    open.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    await view.settle();
    expect(view.store.filter()).toBe('Resolved');
    expect(view.q('comments-filter-Resolved')!.getAttribute('aria-checked')).toBe('true');
    expect(view.q('comments-empty')!.textContent).toContain('No resolved comments');
    view.fixture.destroy();
  });

  it('replies with a mention picked from the menu (sent as C2 syntax), with the keyboard', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const view = await render([testThread()]);
      view.q<HTMLButtonElement>('comment-reply')!.click();
      await view.settle();
      const area = view.q<HTMLTextAreaElement>('comment-input')!;
      expect(area.getAttribute('role')).toBe('combobox');
      await view.type(area, 'Thanks @ad');
      expect(area.getAttribute('aria-expanded')).toBe('true');
      await vi.advanceTimersByTimeAsync(200);
      const lookup = view.http.expectOne((r) => r.url === `${DOC}/mention-candidates`);
      expect(lookup.request.params.get('q')).toBe('ad');
      lookup.flush([
        { userId: ADA, name: 'Ada Lovelace', isGuest: false },
        { userId: ME, name: 'Adam', isGuest: true },
      ]);
      await view.settle();
      expect(view.all('comment-mentions')[0]!.textContent).toContain('Guest');
      area.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await view.settle();
      expect(area.value).toBe('Thanks @Ada Lovelace ');
      area.dispatchEvent(
        new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true })
      );
      await view.settle();
      const reply = view.http.expectOne({
        method: 'POST',
        url: `/api/workspaces/acme/comment-threads/${T1}/replies`,
      });
      expect(reply.request.body).toEqual({ body: `Thanks @[Ada Lovelace](arxtic-user:${ADA})` });
      reply.flush(testComment({ id: 'c2', body: reply.request.body.body }));
      await view.settle();
      expect(view.all('comment')).toHaveLength(2);
      expect(view.q('comment-input')).toBeNull();
      view.fixture.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('restores unsent replies when switching threads and remounting the panel, and confirms discard', async () => {
    const threads = [testThread(), testThread({ id: T2, anchor: null })];
    const view = await render(threads);
    view.all('comment-reply')[0]!.click();
    await view.settle();
    await view.type(view.q<HTMLTextAreaElement>('comment-input')!, 'Check the shoreline.');
    view.q('comment-reply')!.click();
    await view.settle();
    expect(view.q<HTMLTextAreaElement>('comment-input')!.value).toBe('');
    await view.type(view.q<HTMLTextAreaElement>('comment-input')!, 'Review tides.');
    view.fixture.destroy();

    const fixture = TestBed.createComponent(CommentsPanelComponent);
    fixture.componentRef.setInput('documentId', 'd1');
    fixture.detectChanges();
    view.http
      .expectOne((r) => r.url === `${DOC}/comments`)
      .flush({ items: threads, nextCursor: null });
    await fixture.whenStable();
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const replies = element.querySelectorAll<HTMLElement>('[data-testid="comment-reply"]');
    expect(replies[0]!.textContent).toContain('Resume reply');
    replies[0]!.click();
    fixture.detectChanges();
    expect(element.querySelector('textarea')!.value).toBe('Check the shoreline.');
    element.querySelector<HTMLElement>('[data-testid="comment-cancel"]')!.click();
    fixture.detectChanges();
    expect(element.querySelector('[role="alertdialog"]')!.textContent).toContain('Discard');
    element.querySelector<HTMLElement>('[role="alertdialog"] .btn-danger')!.click();
    fixture.detectChanges();
    expect(view.store.composition(`reply:${T1}`)).toBeUndefined();
    expect(view.store.composition(`reply:${T2}`)?.text()).toBe('Review tides.');
    view.store.attach(view.editor, testDocumentDetail({ id: 'd1', access: 'Comment' }), ADA);
    expect(view.store.hasDrafts()).toBe(false);
    view.http
      .match((r) => r.url === `${DOC}/comments`)
      .forEach((r) => r.flush({ items: [], nextCursor: null }));
    view.editor.destroy();
    fixture.destroy();
  });

  it('keeps a draft on its original selection and clears it when access is lost', async () => {
    const view = await render([]);
    view.store.startDocumentDraft();
    await view.settle();
    await view.type(view.q<HTMLTextAreaElement>('comment-input')!, 'Document note');
    view.editor.commands.setTextSelection({ from: 1, to: 5 });
    view.store.startDraft();
    expect(view.store.draft()?.quote).toBeNull();
    expect(view.store.hasDrafts()).toBe(true);
    view.store.setDocument(testDocumentDetail({ id: 'd1', access: 'View' }));
    expect(view.store.hasDrafts()).toBe(false);
    view.editor.destroy();
    view.fixture.destroy();
  });

  it("shows why a reply couldn't be posted, beside it, and keeps the text", async () => {
    const view = await render([testThread()]);
    view.q<HTMLButtonElement>('comment-reply')!.click();
    await view.settle();
    const area = view.q<HTMLTextAreaElement>('comment-input')!;
    await view.type(area, 'Too fast');
    view.q<HTMLButtonElement>('comment-send')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `/api/workspaces/acme/comment-threads/${T1}/replies` })
      .flush(
        { type: 'rate-limited', detail: 'Too many comments. Try again in a minute.' },
        { status: 429, statusText: 'Too Many' }
      );
    await view.settle();
    expect(view.q('comment-error')!.getAttribute('role')).toBe('alert');
    expect(view.q('comment-error')!.textContent).toContain('Too many comments');
    expect(view.q<HTMLTextAreaElement>('comment-input')!.value).toBe('Too fast');
    expect(area.getAttribute('aria-invalid')).toBe('true');
    view.fixture.destroy();
  });

  it('starts a thread on the whole document, and resolves one', async () => {
    const view = await render([testThread()]);
    view.q<HTMLButtonElement>('comment-new')!.click();
    await view.settle();
    expect(view.q('comment-draft')!.textContent).toContain('On the whole document');
    const area = view.q<HTMLTextAreaElement>('comment-input', view.q('comment-draft')!)!;
    await view.type(area, 'Overall fine');
    view.q<HTMLButtonElement>('comment-send', view.q('comment-draft')!)!.click();
    await view.settle();
    const post = view.http.expectOne({ method: 'POST', url: `${DOC}/comments` });
    expect(post.request.body).toEqual({ anchor: null, body: 'Overall fine' });
    post.flush(
      testThread({
        id: T2,
        anchor: null,
        comments: [testComment({ id: 'c9', threadId: T2, body: 'Overall fine' })],
      })
    );
    await view.settle();
    expect(view.q('comment-draft')).toBeNull();
    expect(view.all('comment-thread')).toHaveLength(2);

    view.all('comment-resolve')[1]!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `/api/workspaces/acme/comment-threads/${T1}/resolve` })
      .flush(testThread({ status: 'Resolved' }));
    await view.settle();
    expect(view.all('comment-thread')).toHaveLength(1);
    view.fixture.destroy();
  });

  it('asks before deleting, and shows the text of a quote in the document', async () => {
    const view = await render([testThread()]);
    view.q<HTMLButtonElement>('comment-quote')!.click();
    await view.settle();
    expect(view.store.active()).toBe(T1);
    expect(view.editor.state.selection.from).toBe(1);
    expect(view.editor.state.selection.to).toBe(7);

    view.q<HTMLButtonElement>('comment-thread-delete')!.click();
    await view.settle();
    const dialog = document.querySelector('[role="dialog"], [role="alertdialog"]');
    expect(dialog?.textContent).toContain('Delete this thread?');
    view.fixture.destroy();
  });

  it('shows reactions with their counts and people, and adds or takes back the caller’s', async () => {
    const view = await render([
      testThread({
        comments: [
          testComment({
            reactions: [
              {
                reaction: 'thumbs-up',
                count: 3,
                reacted: true,
                people: [
                  { id: ME, name: 'Ada' },
                  { id: 'u2', name: 'Max' },
                ],
              },
              { reaction: 'heart', count: 1, reacted: false, people: [{ id: 'u2', name: 'Max' }] },
            ],
          }),
        ],
      }),
    ]);
    const [thumbs, heart] = view.all('comment-reaction');
    expect(thumbs!.getAttribute('aria-pressed')).toBe('true');
    expect(thumbs!.textContent).toContain('3 Thumbs up');
    expect(thumbs!.title).toBe('Thumbs up: Ada, Max and 1 other');
    expect(heart!.getAttribute('aria-pressed')).toBe('false');
    expect(heart!.title).toBe('Heart: Max');

    // Pressing one the caller added takes it back.
    thumbs!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'DELETE', url: `/api/workspaces/acme/comments/c1/reactions/thumbs-up` })
      .flush(
        testComment({
          reactions: [
            { reaction: 'heart', count: 1, reacted: false, people: [{ id: 'u2', name: 'Max' }] },
          ],
        })
      );
    await view.settle();
    expect(view.all('comment-reaction')).toHaveLength(1);

    // The picker opens on its first reaction, moves with the arrow keys and closes on Escape.
    const add = view.q<HTMLButtonElement>('comment-react')!;
    expect(add.getAttribute('aria-expanded')).toBe('false');
    add.click();
    await view.settle();
    await new Promise((r) => setTimeout(r, 0));
    const menu = view.q('comment-reaction-menu')!;
    expect(menu.getAttribute('role')).toBe('group');
    expect(document.activeElement).toBe(view.q('comment-react-thumbs-up'));
    menu.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    expect(document.activeElement).toBe(view.q('comment-react-heart'));
    menu.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await view.settle();
    expect(view.q('comment-reaction-menu')).toBeNull();
    expect(document.activeElement).toBe(add);

    add.click();
    await view.settle();
    view.q<HTMLButtonElement>('comment-react-tada')!.click();
    await view.settle();
    const put = view.http.expectOne({
      method: 'PUT',
      url: `/api/workspaces/acme/comments/c1/reactions/tada`,
    });
    put.flush(
      testComment({
        reactions: [
          { reaction: 'heart', count: 1, reacted: false, people: [{ id: 'u2', name: 'Max' }] },
          { reaction: 'tada', count: 1, reacted: true, people: [{ id: ME, name: 'Ada' }] },
        ],
      })
    );
    await view.settle();
    expect(view.all('comment-reaction').map((b) => b.dataset['reaction'])).toEqual([
      'heart',
      'tada',
    ]);
    expect(view.q('comment-reaction-menu')).toBeNull();
    view.fixture.destroy();
  });

  it('assigns a thread to someone who can comment, shows who it is assigned to, and unassigns it', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const view = await render([testThread()]);
      view.q<HTMLButtonElement>('comment-assign')!.click();
      await view.settle();
      const box = view.q<HTMLInputElement>('comment-assign-input')!;
      expect(box.getAttribute('role')).toBe('combobox');
      await vi.advanceTimersByTimeAsync(200);
      view.http
        .expectOne((r) => r.url === `${DOC}/mention-candidates` && r.params.get('q') === '')
        .flush([]);
      box.value = 'ma';
      box.dispatchEvent(new Event('input'));
      await vi.advanceTimersByTimeAsync(200);
      view.http
        .expectOne((r) => r.url === `${DOC}/mention-candidates` && r.params.get('q') === 'ma')
        .flush([{ userId: 'u2', name: 'Max', isGuest: false }]);
      await view.settle();
      box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await view.settle();
      const assign = view.http.expectOne({
        method: 'PUT',
        url: `/api/workspaces/acme/comment-threads/${T1}/assignee`,
      });
      expect(assign.request.body).toEqual({ userId: 'u2' });
      assign.flush(
        testThread({
          assignee: { id: 'u2', name: 'Max', isGuest: false },
          assignedBy: { id: ME, name: 'Ada' },
          assignedAt: '2026-11-06T11:00:00Z',
        })
      );
      await view.settle();
      expect(view.q('comment-assign-input')).toBeNull();
      expect(view.q('comment-assignee')!.textContent!.replace(/\s+/g, ' ').trim()).toBe(
        'Assigned to Max by you'
      );

      view.q<HTMLButtonElement>('comment-unassign')!.click();
      await view.settle();
      const unassign = view.http.expectOne({
        method: 'PUT',
        url: `/api/workspaces/acme/comment-threads/${T1}/assignee`,
      });
      expect(unassign.request.body).toEqual({ userId: null });
      unassign.flush(testThread());
      await view.settle();
      expect(view.q('comment-assignee')).toBeNull();
      expect(view.q('comment-assign')).not.toBeNull();
      view.fixture.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('assigns a thread to the caller, and keeps the picker open with the reason when it fails', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const view = await render([testThread()]);
      view.q<HTMLButtonElement>('comment-assign')!.click();
      await view.settle();
      await vi.advanceTimersByTimeAsync(200);
      view.http.expectOne((r) => r.url === `${DOC}/mention-candidates`).flush([]);
      await view.settle();
      expect(view.q('comment-assign-people')!.textContent).toContain('Nobody found');
      view.q<HTMLButtonElement>('comment-assign-me')!.click();
      await view.settle();
      const assign = view.http.expectOne({
        method: 'PUT',
        url: `/api/workspaces/acme/comment-threads/${T1}/assignee`,
      });
      expect(assign.request.body).toEqual({ userId: ME });
      assign.flush(
        {
          type: 'invalid-comment',
          detail: 'A thread can only be assigned to someone who can comment on the document.',
        },
        { status: 422, statusText: 'Unprocessable' }
      );
      await view.settle();
      expect(view.q('comment-assign-error')!.getAttribute('role')).toBe('alert');
      expect(view.q('comment-assign-input')).not.toBeNull();

      view
        .q<HTMLInputElement>('comment-assign-input')!
        .dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await view.settle();
      expect(view.q('comment-assign-input')).toBeNull();
      view.fixture.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('tells Viewers that comments need comment access, and reads nothing', async () => {
    const view = await render([], 'View');
    expect(view.q('comments-unavailable')!.textContent).toContain('comment access');
    view.http.expectNone((r) => r.url.endsWith('/comments'));
    view.fixture.destroy();
  });
});
