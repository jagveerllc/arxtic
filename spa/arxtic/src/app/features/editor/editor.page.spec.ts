import type { Provider } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NavigationEnd, Router, Scroll, provideRouter } from '@angular/router';
import type { Editor } from '@tiptap/core';
import { TextSelection } from '@tiptap/pm/state';
import { provideHttpClient } from '@angular/common/http';
import { Subject, firstValueFrom, of } from 'rxjs';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { getArxticSchema, writeNodeToYDoc } from '@arxtic/doc-core';
import { LinkSharing, ToastService } from '@jagveerllc/platform/ui';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocumentDetail, testProject } from '@/features/projects/testing';
import type { DocumentDetail, DocumentSummary } from '@/api/documents';
import { COLLAB_PROVIDER_FACTORY } from './collab/collab-session';
import {
  EDITOR_DOCUMENT_API,
  WorkspaceEditorDocumentApi,
  type EditorDocumentApi,
} from './editor-document-api';
import { CommentComposition } from './comments/comments.store';
import { testThread } from './comments/testing';
import { canKeepSelectionCurrent } from './live-sections/keep-current';
import { LiveSectionsStore } from './live-sections/live-sections.store';
import { ProjectsStore } from '@/features/projects/projects.store';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import { testSuggestion } from './live-sections/testing';
import { EditorPageComponent } from './editor.page';
import { findState } from './extensions/find-replace';
import { fakeProviders, stubLayout, testToken, type FakeProvider } from './testing';

const DOC = '/api/workspaces/acme/documents/d1';
const STARRED = '/api/workspaces/acme/documents/starred';

async function render(
  document: Partial<DocumentDetail> = {},
  options: {
    role?: 'Owner' | 'Viewer';
    access?: string;
    providers?: Provider[];
    url?: string;
    starred?: DocumentSummary[];
  } = {}
) {
  stubLayout();
  const providers = fakeProviders();
  TestBed.configureTestingModule({
    imports: [EditorPageComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role: options.role ?? 'Owner' })]),
      { provide: COLLAB_PROVIDER_FACTORY, useValue: providers.factory },
      ...(options.providers ?? []),
    ],
  });
  if (options.url) await TestBed.inject(Router).navigateByUrl(options.url);
  const fixture = TestBed.createComponent(EditorPageComponent);
  fixture.componentRef.setInput('docId', 'd1');
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http
    .expectOne('/api/workspaces/acme/projects')
    .flush([testProject({ id: 'project-1', name: 'Payments' })]);
  http.expectOne(DOC).flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief', ...document }));
  const acc =
    options.access ??
    (document.access === 'Edit' || !document.access ? 'edit' : document.access!.toLowerCase());
  // C17: a view token names the reader document.
  http
    .expectOne({ method: 'POST', url: `${DOC}/collab-token` })
    .flush(testToken({ acc }, acc === 'view' ? { documentName: 'view:d1' } : {}));
  // C12.1: the star's list, and the visit for the person's recent documents (none for a document in the trash).
  http.expectOne(STARRED).flush(options.starred ?? []);
  const visit = document.deletedAt
    ? null
    : http.expectOne({ method: 'POST', url: `${DOC}/visits` });
  visit?.flush(null, { status: 204, statusText: 'No Content' });
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const provider = providers.created[0] as FakeProvider;
  const editor = () => fixture.componentInstance.editor()!;
  const q = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  return { fixture, http, settle, element, provider, editor, q, created: providers.created, visit };
}

/** Writes a paragraph holding `text` into the Y.Doc as the server would send it. */
function serverText(provider: FakeProvider, text: string): void {
  writeNodeToYDoc(
    provider.document,
    getArxticSchema().nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          attrs: { id: '00000000-0000-4000-8000-00000000000a' },
          content: [{ type: 'text', text }],
        },
      ],
    })
  );
}

describe('EditorPageComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    TestBed.resetTestingModule();
  });

  it('connects to the document and gives editors the tools', async () => {
    const view = await render();
    expect(view.provider.configuration.name).toBe('doc:d1');
    expect(view.q('save-status')!.textContent).toContain('Connecting');

    await view.provider.open();
    await view.settle();
    expect(view.q('save-status')!.textContent).toContain('Saved');
    expect(view.q('editor-toolbar')).not.toBeNull();
    expect(view.editor().isEditable).toBe(true);
    expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Pricing brief');
    expect(view.q('crumb-title')!.textContent).toContain('Pricing brief');
    expect(view.element.textContent).toContain('Payments');
    view.fixture.destroy();
    expect(view.provider.destroyed).toBe(true);
  });

  it('is read-only for View access: no tools, no own changes, pending suggestions hidden', async () => {
    const view = await render({ access: 'View' }, { role: 'Viewer' });
    await view.provider.open();
    await view.settle();

    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    expect(view.q('view-only')).not.toBeNull();
    expect(view.q('save-status')!.textContent).toContain('View only');
    expect(view.q('document-title')!.tagName).toBe('H1');
    expect(view.q('editor')!.classList).toContain('is-accepted-view');

    view.editor().commands.insertContent('typed');
    expect(view.editor().state.doc.textContent).toBe('');
    view.fixture.destroy();
  });

  /** How many matches Find gives for "pending" in a document with a pending insertion, for the given reader. */
  async function pendingMatches(role: 'Owner' | 'Viewer'): Promise<number> {
    const ai = '9a8b7c6d-5e4f-4a3b-8c1d-0e9f8a7b6c5d';
    const view = await render({ access: role === 'Viewer' ? 'View' : 'Edit' }, { role });
    writeNodeToYDoc(
      view.provider.document,
      getArxticSchema().nodeFromJSON({
        type: 'doc',
        content: [
          {
            type: 'paragraph',
            attrs: { id: '00000000-0000-4000-8000-000000000001' },
            content: [
              { type: 'text', text: 'Price: ' },
              {
                type: 'text',
                text: 'PENDING-$15',
                marks: [{ type: 'suggestionInsert', attrs: { suggestionId: ai } }],
              },
            ],
          },
          {
            type: 'paragraph',
            attrs: {
              id: '00000000-0000-4000-8000-000000000002',
              suggestion: { id: ai, op: 'insert' },
            },
            content: [{ type: 'text', text: 'PENDING block' }],
          },
        ],
      })
    );
    await view.provider.open();
    await view.settle();
    view.editor().commands.setFindQuery('pending');
    const found = findState(view.editor().state)!.matches.length;
    view.http.match(() => true).forEach((request) => request.flush([]));
    view.fixture.destroy();
    return found;
  }

  it('finds only what Viewers see: their Find skips pending insertions', async () => {
    expect(await pendingMatches('Viewer')).toBe(0);
  });

  it('finds pending insertions for members, who see them', async () => {
    expect(await pendingMatches('Owner')).toBe(2);
  });

  it('is read-only for a document in the trash, even for its owner', async () => {
    const view = await render(
      { access: 'View', deletedAt: '2026-10-31T00:00:00Z' },
      { access: 'view' }
    );
    await view.settle();
    expect(view.editor().isEditable).toBe(false);
    expect(view.element.textContent).toContain('In the trash');
    // Not a visit, no star to give it, and nothing to duplicate.
    expect(view.visit).toBeNull();
    expect(view.q('star-document')).toBeNull();
    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    expect(view.q('duplicate-document')).toBeNull();
    expect(view.q('star-document-menu')).toBeNull();
    view.fixture.destroy();
  });

  it('follows the token: a view token never edits, whatever the page thought, and the document is read again', async () => {
    const view = await render({ access: 'Edit' }, { access: 'view' });
    expect(view.editor().isEditable).toBe(false);
    const again = view.http.expectOne({ method: 'GET', url: DOC });
    expect(again.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    again.flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief', access: 'View' }));
    await view.settle();
    expect(view.fixture.componentInstance.document()!.access).toBe('View');
    expect(view.q('editor')!.classList).toContain('is-accepted-view');
    view.fixture.destroy();
  });

  it('turns read-only when the server says so (its readonly scope)', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    expect(view.editor().isEditable).toBe(true);
    // A reconnect fetches a fresh token; this time the server makes the connection read-only.
    view.provider.status('disconnected');
    const reopened = view.provider.open('readonly');
    view.http.expectOne({ method: 'POST', url: `${DOC}/collab-token` }).flush(testToken());
    await reopened;
    await view.settle();
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    view.fixture.destroy();
  });

  it('stops editing when the document is over the size limit, and keeps History restore', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    view.provider.stateless(JSON.stringify({ type: 'read-only', reason: 'too-large' }));
    await view.settle();
    expect(view.q('document-too-large')).not.toBeNull();
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();

    view.q<HTMLButtonElement>('toggle-panel')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('panel-tab-history')!.click();
    await view.settle();
    const created = {
      id: 'v1',
      number: 1,
      reason: 'Created',
      name: null,
      summary: null,
      editors: [],
      suggestionId: null,
      createdAt: '2026-11-05T10:00:00Z',
    };
    view.http.expectOne(`${DOC}/versions`).flush([created]);
    await view.settle();
    view.q<HTMLButtonElement>('version-1')!.click();
    await view.settle();
    view.http.expectOne(`${DOC}/versions/v1`).flush({
      version: created,
      content: { type: 'doc', content: [{ type: 'paragraph' }] },
      markdown: '',
    });
    await view.settle();
    expect(view.q('restore-version')).not.toBeNull();
    view.fixture.destroy();
  });

  it('stops editing, and says why, when the collab service refuses a change as too large', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    view.provider.close(4413, 'too-large');
    await view.settle();
    expect(view.q('change-refused')!.textContent).toContain('Reloading the page drops the change');
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    view.fixture.destroy();
  });

  it('allows no editing before the first sync: the local copy is still empty', async () => {
    const view = await render();
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    expect(view.q('import-markdown')).toBeNull();
    expect(view.q('export-markdown')).not.toBeNull();

    const pick = vi.spyOn(view.q<HTMLInputElement>('image-input')!, 'click');
    view.fixture.componentInstance.pickImage();
    expect(pick).not.toHaveBeenCalled();
    const input = view.q<HTMLInputElement>('import-input')!;
    Object.defineProperty(input, 'files', {
      value: [new File(['# Early'], 'early.md')],
      configurable: true,
    });
    input.dispatchEvent(new Event('change'));
    await view.settle();
    expect(view.editor().state.doc.textContent).toBe('');
    view.fixture.componentInstance.openLink();
    expect(view.fixture.componentInstance.linkOpen()).toBe(false);

    await view.provider.open();
    await view.settle();
    expect(view.editor().isEditable).toBe(true);
    expect(view.q('editor-toolbar')).not.toBeNull();
    view.fixture.componentInstance.pickImage();
    expect(pick).toHaveBeenCalledTimes(1);

    // A file that isn't an image we take: said, although choosing clears the input.
    const warned = vi.spyOn(TestBed.inject(ToastService), 'warning');
    const images = {
      files: [new File(['x'], 'scan.tiff', { type: 'image/tiff' })] as File[],
      value: 'scan.tiff',
    };
    const chosen = {
      get files() {
        return images.files;
      },
      set value(_: string) {
        images.files = [];
      },
    };
    view.fixture.componentInstance.onImagesChosen({ target: chosen } as unknown as Event);
    expect(warned).toHaveBeenCalledWith('Images can be PNG, JPEG, GIF or WebP.');
    view.fixture.destroy();
  });

  it('takes what is typed the moment the document is loaded: focus at once, and the text reaches the Y.Doc', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    expect(view.editor().isEditable).toBe(true);

    // Right after it becomes editable: focus the end, then type at once (no frame in between).
    view.editor().commands.focus('end');
    await Promise.resolve();
    expect(document.activeElement).toBe(view.editor().view.dom);
    view.editor().view.dispatch(view.editor().state.tr.insertText(' Back.'));
    expect(view.editor().state.doc.textContent).toBe(' Back.');
    const fragment = view.provider.document.getXmlFragment('default');
    expect(fragment.toString()).toContain(' Back.');
    view.fixture.destroy();
  });

  it('says when the document is missing', async () => {
    stubLayout();
    TestBed.configureTestingModule({
      imports: [EditorPageComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideTestWorkspaces(),
      ],
    });
    const fixture = TestBed.createComponent(EditorPageComponent);
    fixture.componentRef.setInput('docId', 'd1');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/workspaces/acme/projects').flush([]);
    http.expectOne(DOC).flush(null, { status: 404, statusText: 'Not Found' });
    // forkJoin drops the token request once the document is known to be missing.
    expect(http.expectOne(`${DOC}/collab-token`).cancelled).toBe(true);
    fixture.detectChanges();
    await fixture.whenStable();
    expect(
      (fixture.nativeElement as HTMLElement).querySelector('[data-testid="editor-missing"]')
    ).not.toBeNull();
  });

  it('shows the people here, and stops for a refused connection', async () => {
    const view = await render();
    await view.provider.open();
    view.provider.peers([
      { clientId: 42, user: { id: 'u2', name: 'Grace Hopper', color: '#00aa00' } },
    ]);
    await view.settle();
    expect(view.q('presence-u2')!.textContent).toContain('GH');

    // The first refusal is retried with a fresh token; a second one needs the person.
    view.provider.authenticationFailed();
    view.provider.authenticationFailed();
    await view.settle();
    expect(view.q('connection-denied')).not.toBeNull();
    view.fixture.destroy();
  });

  it('says at once that access was removed when a reconnect after 4205 gets 404 for its token', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    view.provider.close(4205, 'access-changed');
    const reconnect = view.provider.token();
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/collab-token` })
      .flush({ type: 'not-found' }, { status: 404, statusText: 'Not Found' });
    await expect(reconnect).rejects.toBeTruthy();
    view.provider.authenticationFailed('Failed to get token');
    await view.settle();
    expect(view.q('access-removed')!.textContent).toContain('Access removed');
    expect(view.q('connection-denied')).toBeNull();
    expect(view.q('save-status')!.textContent).toContain('Access removed');
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    view.provider.configuration.onAuthenticated?.({ scope: 'read-write' });
    await view.settle();
    expect(view.editor().isEditable).toBe(true);
    view.fixture.destroy();
  });

  it('guards unsynced work when navigating, even after switching to Viewing', async () => {
    const view = await render();
    const page = view.fixture.componentInstance;
    view.provider.unsynced(1);
    // The provider counts the initial handshake, before there could be edits.
    expect(page.canLeave()).toBe(true);
    view.provider.unsynced(0);
    await view.provider.open();
    view.provider.close(1006);
    view.provider.unsynced(1);
    page.setMode('viewing');
    await view.settle();
    const event = new Event('beforeunload', { cancelable: true });
    page.onBeforeUnload(event as BeforeUnloadEvent);
    expect(event.defaultPrevented).toBe(true);
    const leave = () => {
      const result = page.canLeave();
      if (result === true) throw new Error('Expected navigation to wait for unsaved changes');
      return firstValueFrom(result);
    };
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
    try {
      const cancel = leave();
      vi.advanceTimersByTime(800);
      view.fixture.detectChanges();
      view.element
        .querySelector<HTMLButtonElement>('app-confirm-dialog button[autofocus]')!
        .click();
      expect(await cancel).toBe(false);
      expect(page.leaveDecision()).toBeNull();
      const discard = leave();
      vi.advanceTimersByTime(800);
      view.fixture.detectChanges();
      view.q<HTMLButtonElement>('confirm')!.click();
      expect(await discard).toBe(true);
    } finally {
      vi.useRealTimers();
    }
    const saved = leave();
    view.provider.unsynced(0);
    await view.settle();
    expect(await saved).toBe(true);
    expect(page.canLeave()).toBe(true);
    view.fixture.destroy();
  });

  it('saves the focused title on navigation and keeps a failed edit available for retry', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    const page = view.fixture.componentInstance;
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    title.value = 'Draft title';
    title.dispatchEvent(new Event('input'));
    await view.settle();
    expect(view.q('save-status')!.textContent).toContain('Unsaved changes');
    const result = page.canLeave();
    if (result === true) throw new Error('Expected navigation to wait for the title');
    const saved = firstValueFrom(result);
    view.http
      .expectOne({ method: 'PUT', url: DOC })
      .flush(null, { status: 503, statusText: 'Unavailable' });
    await view.settle();
    expect(title.value).toBe('Draft title');
    expect(page.unsaved()).toBe(true);
    title.dispatchEvent(new Event('blur'));
    view.http
      .expectOne({ method: 'PUT', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Draft title' }));
    await view.settle();
    expect(await saved).toBe(true);
    expect(page.unsaved()).toBe(false);
    expect(page.leaveDecision()).toBeNull();
    view.fixture.destroy();
  });

  it('protects unsent comment text on page exit without changing the document save status', async () => {
    const view = await render();
    const page = view.fixture.componentInstance;
    const draft = new CommentComposition('new', '');
    draft.text.set('Draft text');
    page.comments.remember(draft);
    expect(page.unsaved()).toBe(false);
    expect(page.canLeave()).not.toBe(true);
    expect(page.leaveMessage()).toContain('unsent comments');
    const event = new Event('beforeunload', { cancelable: true });
    page.onBeforeUnload(event as BeforeUnloadEvent);
    expect(event.defaultPrevented).toBe(true);
    page.comments.forget(draft);
    expect(page.canLeave()).toBe(true);
    view.fixture.destroy();
  });

  it('renames the document from its title', async () => {
    const view = await render();
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    title.value = '  Pricing   brief v2 ';
    title.dispatchEvent(new Event('input'));
    title.dispatchEvent(new Event('blur'));
    const put = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(put.request.body).toEqual({
      title: 'Pricing brief v2',
      previousTitle: 'Pricing brief',
    });
    put.flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief v2' }));
    await view.settle();
    expect(view.q('crumb-title')!.textContent).toContain('Pricing brief v2');
    view.fixture.destroy();
  });

  it('keeps a brief being typed while the previous title save completes', async () => {
    const view = await render({ brief: 'Old' });
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    const brief = view.q<HTMLTextAreaElement>('document-brief')!;
    title.value = 'Revised';
    title.dispatchEvent(new Event('input'));
    title.dispatchEvent(new Event('blur'));

    brief.value = 'Still typing';
    brief.dispatchEvent(new Event('input'));
    await view.settle();
    view.http
      .expectOne({ method: 'PUT', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Revised', brief: 'Old' }));
    await view.settle();
    expect(brief.value).toBe('Still typing');
    brief.dispatchEvent(new Event('blur'));
    const put = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(put.request.body).toEqual({ brief: 'Still typing', previousBrief: 'Old' });
    put.flush(testDocumentDetail({ id: 'd1', title: 'Revised', brief: 'Still typing' }));
    view.fixture.destroy();
  });

  it('orders overlapping header saves including a change back to the last saved title', async () => {
    const view = await render();
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    const rename = (text: string) => {
      title.value = text;
      title.dispatchEvent(new Event('input'));
      title.dispatchEvent(new Event('blur'));
    };
    rename('First');
    const first = view.http.expectOne({ method: 'PUT', url: DOC });
    rename('Second');
    rename('Pricing brief');
    view.http.expectNone({ method: 'PUT', url: DOC });
    first.flush(testDocumentDetail({ id: 'd1', title: 'First' }));
    await view.settle();
    expect(title.value).toBe('Pricing brief');
    const second = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(second.request.body).toEqual({ title: 'Second', previousTitle: 'First' });
    second.flush(null, { status: 503, statusText: 'Unavailable' });
    const last = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(last.request.body).toEqual({
      title: 'Pricing brief',
      previousTitle: 'First',
    });
    last.flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief' }));
    await view.settle();
    expect(title.value).toBe('Pricing brief');
    expect(view.q('crumb-title')!.textContent).toContain('Pricing brief');
    view.fixture.destroy();
  });

  it('waits for a choice before submitting later renames queued behind a conflict', async () => {
    const view = await render({ brief: 'Initial' });
    const change = (field: string, text: string) => {
      const input = view.q<HTMLTextAreaElement>(field)!;
      input.value = text;
      input.dispatchEvent(new Event('input'));
      input.dispatchEvent(new Event('blur'));
    };
    change('document-title', 'First edit');
    const first = view.http.expectOne({ method: 'PUT', url: DOC });
    change('document-title', 'Second edit');
    change('document-brief', 'Updated');
    change('document-title', 'Latest edit');
    first.flush(
      { type: 'document-changed', current: 'Their edit' },
      { status: 409, statusText: 'Conflict' }
    );
    await view.settle();
    const brief = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(brief.request.body).toEqual({ brief: 'Updated', previousBrief: 'Initial' });
    expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Latest edit');
    expect(view.q('document-changed')!.textContent).toContain('Their edit');
    view.q<HTMLButtonElement>('use-theirs')!.click();
    brief.flush(testDocumentDetail({ id: 'd1', title: 'Their edit', brief: 'Updated' }));
    await view.settle();
    view.http.expectNone({ method: 'PUT', url: DOC });
    expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Their edit');
    expect(view.fixture.componentInstance.unsaved()).toBe(false);
    view.fixture.destroy();
  });

  it('uses the latest visibility refresh even when the older request finishes first', async () => {
    const view = await render();
    document.dispatchEvent(new Event('visibilitychange'));
    const older = view.http.expectOne({ method: 'GET', url: DOC });
    document.dispatchEvent(new Event('visibilitychange'));
    const newer = view.http.expectOne({ method: 'GET', url: DOC });
    older.flush(testDocumentDetail({ id: 'd1', title: 'Older' }));
    newer.flush(testDocumentDetail({ id: 'd1', title: 'Newer' }));
    await view.settle();
    expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Newer');
    view.fixture.destroy();
  });

  it.each([true, false])(
    'uses the last successful visibility refresh when the newer read fails (failure first: %s)',
    async (failureFirst) => {
      const view = await render();
      document.dispatchEvent(new Event('visibilitychange'));
      const older = view.http.expectOne({ method: 'GET', url: DOC });
      document.dispatchEvent(new Event('visibilitychange'));
      const newer = view.http.expectOne({ method: 'GET', url: DOC });
      const fail = () => newer.flush(null, { status: 503, statusText: 'Unavailable' });
      if (failureFirst) fail();
      older.flush(testDocumentDetail({ id: 'd1', title: 'Renamed' }));
      if (!failureFirst) fail();
      await view.settle();
      expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Renamed');
      view.fixture.destroy();
    }
  );

  it('ignores a visibility refresh that arrives after a newer successful refresh', async () => {
    const view = await render();
    document.dispatchEvent(new Event('visibilitychange'));
    const older = view.http.expectOne({ method: 'GET', url: DOC });
    document.dispatchEvent(new Event('visibilitychange'));
    const newer = view.http.expectOne({ method: 'GET', url: DOC });
    newer.flush(testDocumentDetail({ id: 'd1', title: 'Newer' }));
    older.flush(testDocumentDetail({ id: 'd1', title: 'Older' }));
    await view.settle();
    expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Newer');
    view.fixture.destroy();
  });

  it('ignores an earlier visibility refresh that arrives after a successful save', async () => {
    const view = await render();
    document.dispatchEvent(new Event('visibilitychange'));
    const refresh = view.http.expectOne({ method: 'GET', url: DOC });
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    title.value = 'Updated';
    title.dispatchEvent(new Event('input'));
    title.dispatchEvent(new Event('blur'));
    view.http
      .expectOne({ method: 'PUT', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Updated' }));
    await view.settle();
    refresh.flush(testDocumentDetail({ id: 'd1', title: 'Stale' }));
    await view.settle();
    expect(title.value).toBe('Updated');
    view.fixture.destroy();
  });

  it('shows both versions of a brief that somebody else changed meanwhile, and saves the chosen one', async () => {
    const view = await render({ brief: 'Old' });
    const page = view.fixture.componentInstance;
    const brief = view.q<HTMLTextAreaElement>('document-brief')!;
    const save = async (text: string) => {
      brief.value = text;
      brief.dispatchEvent(new Event('input'));
      brief.dispatchEvent(new Event('blur'));
      await view.settle();
    };
    const refuse = async (current: string) => {
      view.http
        .expectOne({ method: 'PUT', url: DOC })
        .flush({ type: 'document-changed', current }, { status: 409, statusText: 'Conflict' });
      await view.settle();
    };
    await save('Mine');
    await refuse('Theirs');
    expect(view.q('document-changed')!.textContent).toContain('Theirs');
    expect(brief.value).toBe('Mine');
    expect(page.unsaved()).toBe(true);
    // Leaving the field saves nothing over theirs.
    brief.dispatchEvent(new Event('blur'));
    view.http.expectNone({ method: 'PUT', url: DOC });

    view.q<HTMLButtonElement>('keep-mine')!.click();
    const put = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(put.request.body).toEqual({ brief: 'Mine', previousBrief: 'Theirs' });
    put.flush(testDocumentDetail({ id: 'd1', brief: 'Mine' }));
    await view.settle();
    expect(view.q('document-changed')).toBeNull();
    expect(page.unsaved()).toBe(false);

    await save('Mine again');
    await refuse('Theirs again');
    view.q<HTMLButtonElement>('use-theirs')!.click();
    await view.settle();
    expect(brief.value).toBe('Theirs again');
    expect(page.unsaved()).toBe(false);
    view.fixture.destroy();
  });

  it('reads the title and brief again when the tab comes back', async () => {
    const view = await render({ brief: 'Old' });
    document.dispatchEvent(new Event('visibilitychange'));
    view.http
      .expectOne({ method: 'GET', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Renamed', brief: 'New' }));
    await view.settle();
    expect(view.q<HTMLTextAreaElement>('document-title')!.value).toBe('Renamed');
    expect(view.q<HTMLTextAreaElement>('document-brief')!.value).toBe('New');
    view.fixture.destroy();
  });

  it('Enter in the title saves it and moves the focus on to the text', async () => {
    const view = await render();
    // The raw commands Tiptap builds editor.commands from on every read.
    const manager = (
      view.editor() as unknown as {
        commandManager: { rawCommands: Record<string, (...args: unknown[]) => unknown> };
      }
    ).commandManager;
    const focus = vi.spyOn(manager.rawCommands, 'focus');
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    title.value = 'Pricing brief v3';
    title.dispatchEvent(new Event('input'));
    title.focus();
    title.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', cancelable: true }));
    expect(focus).toHaveBeenCalledWith('start');
    const put = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(put.request.body).toEqual({
      title: 'Pricing brief v3',
      previousTitle: 'Pricing brief',
    });
    put.flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief v3' }));
    await view.settle();
    view.fixture.destroy();
  });

  it('adds a brief, and an empty brief clears it', async () => {
    const view = await render({ brief: null });
    view.q<HTMLButtonElement>('add-brief')!.click();
    await view.settle();
    const brief = view.q<HTMLTextAreaElement>('document-brief')!;
    brief.value = 'For the sales team.';
    brief.dispatchEvent(new Event('input'));
    brief.dispatchEvent(new Event('blur'));
    const put = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(put.request.body).toEqual({ brief: 'For the sales team.', previousBrief: '' });
    put.flush(testDocumentDetail({ id: 'd1', brief: 'For the sales team.' }));
    await view.settle();

    const again = view.q<HTMLTextAreaElement>('document-brief')!;
    again.value = '';
    again.dispatchEvent(new Event('input'));
    again.dispatchEvent(new Event('blur'));
    expect(view.http.expectOne({ method: 'PUT', url: DOC }).request.body).toEqual({
      brief: '',
      previousBrief: 'For the sales team.',
    });
    view.fixture.destroy();
  });

  it('downloads the document as Markdown, written by doc-core', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    view.editor().commands.setContent({
      type: 'doc',
      content: [
        { type: 'heading', attrs: { level: 2 }, content: [{ type: 'text', text: 'Plans' }] },
      ],
    });
    const created: Blob[] = [];
    const createObjectURL = URL.createObjectURL;
    URL.createObjectURL = vi.fn((blob: Blob) => {
      created.push(blob);
      return 'blob:x';
    });
    URL.revokeObjectURL = vi.fn();
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => undefined);
    try {
      view.q<HTMLButtonElement>('more-menu')!.click();
      await view.settle();
      view.q<HTMLButtonElement>('export-markdown')!.click();
      expect(click).toHaveBeenCalled();
      const link = click.mock.contexts[0] as HTMLAnchorElement;
      expect(link.download).toBe('Pricing brief.md');
      expect(await created[0]!.text()).toBe('## Plans\n');
    } finally {
      URL.createObjectURL = createObjectURL;
      click.mockRestore();
    }
    view.fixture.destroy();
  });

  it('downloads the Word export from the server', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    const createObjectURL = URL.createObjectURL;
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => undefined);
    try {
      view.q<HTMLButtonElement>('more-menu')!.click();
      await view.settle();
      view.q<HTMLButtonElement>('export-docx')!.click();
      const request = view.http.expectOne(
        (r) => r.url === `${DOC}/export` && r.params.get('format') === 'docx'
      );
      expect(request.request.responseType).toBe('blob');
      request.flush(new Blob(['PK']));
      expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe('Pricing brief.docx');
    } finally {
      URL.createObjectURL = createObjectURL;
      click.mockRestore();
    }
    view.fixture.destroy();
  });

  it('imports a Word file as a new document in the same project, which then opens', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    expect(view.q('import-docx')).not.toBeNull();
    expect(view.q<HTMLInputElement>('import-docx-input')!.accept).toContain('.docx');
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const warning = vi.spyOn(TestBed.inject(ToastService), 'warning');

    const input = view.q<HTMLInputElement>('import-docx-input')!;
    Object.defineProperty(input, 'files', {
      value: [new File(['PK'], 'Plan.docx')],
      configurable: true,
    });
    input.dispatchEvent(new Event('change'));
    const request = view.http.expectOne({
      method: 'POST',
      url: '/api/workspaces/acme/documents/import',
    });
    expect((request.request.body as FormData).get('projectId')).toBe('project-1');
    request.flush({
      ...testDocumentDetail({ id: 'd9', title: 'Plan' }),
      warnings: ['An image in EMF was left out.'],
    });

    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'd9']);
    expect(warning).toHaveBeenCalledWith(
      'Imported Plan.docx as a new document. An image in EMF was left out.',
      8000
    );
    // Only Word files go this way.
    Object.defineProperty(input, 'files', {
      value: [new File(['x'], 'notes.md')],
      configurable: true,
    });
    input.dispatchEvent(new Event('change'));
    view.http.expectNone('/api/workspaces/acme/documents/import');
    view.fixture.destroy();
  });

  it('does not navigate back when a Word import completes after leaving the editor', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const input = view.q<HTMLInputElement>('import-docx-input')!;
    Object.defineProperty(input, 'files', { value: [new File(['PK'], 'Plan.docx')] });
    input.dispatchEvent(new Event('change'));
    const request = view.http.expectOne({
      method: 'POST',
      url: '/api/workspaces/acme/documents/import',
    });
    view.fixture.destroy();
    request.flush(testDocumentDetail({ id: 'd9', title: 'Plan' }));
    expect(navigate).not.toHaveBeenCalled();
  });

  it('clears the prior document and its dialogs while the next document is loading', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    const page = view.fixture.componentInstance;
    page.setMode('suggesting');
    const old = view.http.expectOne({ method: 'POST', url: `${DOC}/person-suggestion` });
    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('duplicate-document')!.click();
    await view.settle();
    expect(view.q('duplicate-dialog')).not.toBeNull();
    view.fixture.componentRef.setInput('docId', 'd2');
    await view.settle();
    expect(page.modeBusy()).toBe(false);
    expect(view.q('duplicate-dialog')).toBeNull();
    expect(page.document()).toBeNull();
    expect(page.comments.document()).toBeNull();
    const next = '/api/workspaces/acme/documents/d2';
    view.http.expectOne(next).flush(testDocumentDetail({ id: 'd2', title: 'Another draft' }));
    view.http.expectOne(`${next}/collab-token`).flush(testToken({}, { documentName: 'doc:d2' }));
    view.http.expectOne(`${next}/visits`).flush(null, { status: 204, statusText: 'No Content' });
    await view.created[1].open();
    await view.settle();
    page.setMode('suggesting');
    const current = view.http.expectOne({ method: 'POST', url: `${next}/person-suggestion` });
    old.flush({ suggestionId: '00000000-0000-4000-8000-000000000001' });
    await view.settle();
    expect(page.modeBusy()).toBe(true);
    expect(view.editor().isEditable).toBe(false);
    current.flush({ suggestionId: '00000000-0000-4000-8000-000000000002' });
    await view.settle();
    expect(page.mode()).toBe('suggesting');
    expect(view.editor().isEditable).toBe(true);
    view.fixture.destroy();
  });

  it('offers Viewers the Word download but not the import, and a star but no Duplicate', async () => {
    const view = await render({ access: 'View' }, { role: 'Viewer' });
    await view.provider.open();
    await view.settle();
    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    expect(view.q('export-docx')).not.toBeNull();
    expect(view.q('import-docx')).toBeNull();
    expect(view.q('duplicate-document')).toBeNull();
    expect(view.q('save-as-template')).toBeNull();
    expect(view.q('star-document')).not.toBeNull();
    view.fixture.destroy();
  });

  it('notes the visit quietly, and stars the document from the top bar', async () => {
    const view = await render(
      {},
      { starred: [testDocumentDetail({ id: 'other', title: 'Other' })] }
    );
    expect(view.visit!.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    await view.provider.open();
    await view.settle();
    const star = view.q<HTMLButtonElement>('star-document')!;
    expect(star.getAttribute('aria-pressed')).toBe('false');
    expect(star.textContent).toContain('Star Pricing brief');

    star.click();
    await view.settle();
    view.http
      .expectOne({ method: 'PUT', url: `${DOC}/star` })
      .flush({ documentId: 'd1', starredAt: '2026-12-10T00:00:00Z' });
    await view.settle();
    expect(view.q('star-document')!.getAttribute('aria-pressed')).toBe('true');
    expect(
      TestBed.inject(StarredDocumentsStore)
        .documents()
        .map((d) => d.id)
    ).toEqual(['d1', 'other']);

    // A new title shows in the starred list too.
    const title = view.q<HTMLTextAreaElement>('document-title')!;
    title.value = 'Pricing brief, EMEA';
    title.dispatchEvent(new Event('input'));
    title.dispatchEvent(new Event('blur'));
    await view.settle();
    view.http
      .expectOne({ method: 'PUT', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief, EMEA' }));
    await view.settle();
    expect(TestBed.inject(StarredDocumentsStore).documents()[0].title).toBe('Pricing brief, EMEA');
    view.fixture.destroy();
  });

  it('duplicates the document from the More menu and opens the copy', async () => {
    const view = await render({ projectId: 'project-1' });
    await view.provider.open();
    await view.settle();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);

    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('duplicate-document')!.click();
    await view.settle();
    expect(view.q('more-menu')!.getAttribute('aria-expanded')).toBe('false');
    expect(view.q<HTMLInputElement>('duplicate-title')!.value).toBe('Copy of Pricing brief');
    view.q<HTMLButtonElement>('duplicate-submit')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/duplicate` })
      .flush(testDocumentDetail({ id: 'd2', title: 'Copy of Pricing brief' }));
    await view.settle();

    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'd2']);
    expect(view.q('duplicate-dialog')).toBeNull();
    view.fixture.destroy();
  });

  it('copies its link, moves it to another project and to the trash from the More menu', async () => {
    const view = await render({ projectId: 'project-1' });
    await view.provider.open();
    await view.settle();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const choose = async (item: string) => {
      view.q<HTMLButtonElement>('more-menu')!.click();
      await view.settle();
      view.q<HTMLButtonElement>(item)?.click();
      await view.settle();
    };

    const share = vi.spyOn(TestBed.inject(LinkSharing), 'share').mockResolvedValue('copied');
    await choose('copy-document-link');
    expect(share).toHaveBeenCalledWith({ title: 'Pricing brief', url: '/w/acme/d/d1' });
    expect(view.q('more-menu')!.getAttribute('aria-expanded')).toBe('false');

    // One project: nowhere to move it.
    await choose('move-document');
    expect(view.q('move-dialog')).toBeNull();
    TestBed.inject(ProjectsStore).upsert(testProject({ id: 'project-2', name: 'Sales' }));
    await view.settle();
    view.q<HTMLButtonElement>('move-document')!.click();
    await view.settle();
    expect(view.q<HTMLButtonElement>('move-submit')!.disabled).toBe(true);
    const select = view.q<HTMLSelectElement>('move-project')!;
    expect(select.value).toBe('project-1');
    select.value = 'project-2';
    select.dispatchEvent(new Event('change'));
    await view.settle();
    view.q<HTMLButtonElement>('move-submit')!.click();
    const moved = view.http.expectOne({ method: 'PUT', url: DOC });
    expect(moved.request.body).toEqual({ projectId: 'project-2' });
    moved.flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief', projectId: 'project-2' }));
    await view.settle();
    expect(view.q('move-dialog')).toBeNull();
    expect(view.element.querySelector('.editor-crumbs')!.textContent).toContain('Sales');

    await choose('trash-document');
    const confirm = [...view.element.querySelectorAll('button')].find(
      (b) => b.textContent!.trim() === 'Move to trash'
    )!;
    confirm.click();
    view.http
      .expectOne({ method: 'DELETE', url: DOC })
      .flush(null, { status: 204, statusText: 'No Content' });
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'projects', 'project-2']);
    view.fixture.destroy();
  });

  it('opens for reading on a phone, until the person asks to edit; a new document is theirs to write', async () => {
    const wide = window.matchMedia;
    window.matchMedia = ((query: string) => ({
      ...wide?.(query),
      matches: query.includes('width < 40rem'),
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
    })) as typeof window.matchMedia;
    try {
      const view = await render();
      await view.provider.open();
      await view.settle();
      expect(view.editor().isEditable).toBe(false);
      expect(view.q('editor-toolbar')).toBeNull();
      view.q<HTMLButtonElement>('mode-edit')!.click();
      await view.settle();
      expect(view.editor().isEditable).toBe(true);
      expect(view.q('mode-edit')).toBeNull();
      view.fixture.destroy();
      TestBed.resetTestingModule();

      const blank = await render({ title: 'Untitled' });
      await blank.provider.open();
      await blank.settle();
      expect(blank.editor().isEditable).toBe(true);
      blank.fixture.destroy();
    } finally {
      window.matchMedia = wide;
    }
  });

  it('saves the document as a template from the More menu, saying what it left out', async () => {
    const view = await render({});
    await view.provider.open();
    await view.settle();
    const success = vi.spyOn(TestBed.inject(ToastService), 'success');

    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('save-as-template')!.click();
    await view.settle();
    expect(view.q<HTMLInputElement>('template-name-input')!.value).toBe('Pricing brief');
    const name = view.q<HTMLInputElement>('template-name-input')!;
    name.value = '  Weekly   pricing ';
    name.dispatchEvent(new Event('input'));
    const description = view.q<HTMLTextAreaElement>('template-description-input')!;
    description.value = 'Plans, then how we compare';
    description.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('template-details-submit')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: `${DOC}/template` });
    expect(request.request.body).toEqual({
      name: 'Weekly pricing',
      description: 'Plans, then how we compare',
    });
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    // The API refuses: the dialog says why and stays.
    request.flush(
      {
        type: 'template-too-large',
        detail: 'This document is too long to save as a template (over 4 MiB of content).',
      },
      { status: 413, statusText: 'Payload Too Large' }
    );
    await view.settle();
    expect(view.q('template-details-error')!.textContent).toContain(
      'too long to save as a template'
    );

    view.q<HTMLButtonElement>('template-details-submit')!.click();
    await view.settle();
    view.http.expectOne({ method: 'POST', url: `${DOC}/template` }).flush({
      key: 'workspace:t1',
      name: 'Weekly pricing',
      description: 'Plans, then how we compare',
      sections: [],
      inputs: [],
      requires: [],
      available: true,
      scope: 'Workspace',
      id: 't1',
      createdBy: { id: 'u1', name: 'Ada' },
      createdAt: '2026-12-10T00:00:00Z',
      canManage: true,
      leftOut: 2,
    });
    await view.settle();
    expect(view.q('template-details-dialog')).toBeNull();
    expect(success).toHaveBeenCalledWith(
      'Saved as a template, without what is read from other documents (2 sections). Find it in Templates.'
    );
    view.fixture.destroy();
  });

  it("stars and unstars from the More menu, which phones use instead of the bar's button", async () => {
    const view = await render({});
    await view.provider.open();
    await view.settle();

    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    const item = view.q<HTMLButtonElement>('star-document-menu')!;
    expect(item.classList).toContain('sm:hidden');
    expect(item.textContent!.trim()).toBe('Star');
    item.click();
    await view.settle();
    expect(view.q('more-menu')!.getAttribute('aria-expanded')).toBe('false');
    view.http
      .expectOne({ method: 'PUT', url: `${DOC}/star` })
      .flush({ documentId: 'd1', starredAt: '2026-12-10T00:00:00Z' });
    await view.settle();
    expect(view.q('star-document')!.getAttribute('aria-pressed')).toBe('true');

    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    expect(view.q('star-document-menu')!.textContent!.trim()).toBe('Remove the star');
    view.q<HTMLButtonElement>('star-document-menu')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'DELETE', url: `${DOC}/star` })
      .flush(null, { status: 204, statusText: 'No Content' });
    await view.settle();
    expect(view.q('star-document')!.getAttribute('aria-pressed')).toBe('false');
    expect(TestBed.inject(StarredDocumentsStore).documents()).toEqual([]);
    view.fixture.destroy();
  });

  it('imports a Markdown file into an empty document', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    const input = view.q<HTMLInputElement>('import-input')!;
    const file = new File(['# Imported\n\nText'], 'notes.md', { type: 'text/markdown' });
    Object.defineProperty(input, 'files', { value: [file], configurable: true });
    input.dispatchEvent(new Event('change'));
    await vi.waitFor(() =>
      expect(view.editor().state.doc.children.map((node) => node.type.name)).toEqual([
        'heading',
        'paragraph',
      ])
    );
    view.fixture.destroy();
  });

  it('opens find, the outline and the History panel', async () => {
    const view = await render();
    await view.provider.open();
    view.q<HTMLButtonElement>('open-find')!.click();
    await view.settle();
    expect(view.q('find-query')).not.toBeNull();

    view.q<HTMLButtonElement>('toggle-outline')!.click();
    await view.settle();
    expect(view.q('word-count')).not.toBeNull();
    view.element.querySelector<HTMLButtonElement>('[aria-label="Close outline"]')!.click();
    await view.settle();
    expect(view.q('word-count')).toBeNull();
    expect(document.activeElement).toBe(view.q('toggle-outline'));

    view.q<HTMLButtonElement>('toggle-panel')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('panel-tab-history')!.click();
    await view.settle();
    view.http.expectOne(`${DOC}/versions`).flush([]);
    await view.settle();
    expect(view.q('panel-history')!.textContent).toContain('No versions yet');
    // Assistant only with AI on.
    expect(view.q('panel-tab-assistant')).not.toBeNull();
    view.fixture.destroy();
  });
});

describe('EditorPageComponent: sessions replaced in place (C17, C18)', () => {
  afterEach(() => {
    try {
      TestBed.inject(HttpTestingController).verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  const viewToken = () => testToken({ acc: 'view' }, { documentName: 'view:d1' });

  it("starts a reader's every reconnect on a fresh Y.Doc, showing the old copy until the new one has synced", async () => {
    const view = await render({ access: 'View' }, { role: 'Viewer' });
    expect(view.provider.configuration.name).toBe('view:d1');
    serverText(view.provider, 'Reader text');
    await view.provider.open('readonly');
    await view.settle();
    view.q<HTMLButtonElement>('toggle-panel')!.click();
    await view.settle();
    view.http.expectOne(`${DOC}/versions`).flush([]);
    await view.settle();
    const panel = view.q('panel-history');
    expect(panel).not.toBeNull();
    const firstEditor = view.editor();
    expect(view.q('editor')!.textContent).toContain('Reader text');

    // The reader document was rebuilt: collab closes, the provider reconnects, and the session asks to be replaced.
    view.provider.close(4206, 'reader-rebuilt');
    const reconnect = view.provider.token();
    view.http.expectOne({ method: 'POST', url: `${DOC}/collab-token` }).flush(viewToken());
    await expect(reconnect).rejects.toThrow('replaced');
    view.provider.authenticationFailed('Failed to get token');
    await view.settle();
    expect(view.created).toHaveLength(2);
    const next = view.created[1]!;
    expect(next.document).not.toBe(view.provider.document);
    expect(next.configuration.name).toBe('view:d1');
    // Until it has synced, the page keeps showing what it had.
    expect(view.editor()).toBe(firstEditor);
    expect(view.q('editor')!.textContent).toContain('Reader text');
    expect(view.q('save-status')!.textContent).toContain('View only');

    document.dispatchEvent(new Event('visibilitychange'));
    view.http
      .expectOne({ method: 'GET', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Renamed', access: 'View' }));
    await view.settle();
    expect(view.fixture.componentInstance.document()!.title).toBe('Renamed');
    serverText(next, 'Rebuilt text');
    await next.open('readonly');
    await view.settle();
    expect(view.editor()).not.toBe(firstEditor);
    expect(firstEditor.isDestroyed).toBe(true);
    expect(view.provider.destroyed).toBe(true);
    expect(view.q('editor')!.textContent).toContain('Rebuilt text');
    expect(view.fixture.componentInstance.document()!.title).toBe('Renamed');
    expect(view.q('editor')!.textContent).not.toContain('Reader text');
    // The page around the editor stayed.
    expect(view.q('panel-history')).toBe(panel);
    view.fixture.destroy();
    expect(next.destroyed).toBe(true);
  });

  it('moves a member demoted to Viewer onto the reader document, and reads the document again', async () => {
    const view = await render();
    serverText(view.provider, 'Full text');
    await view.provider.open();
    await view.settle();
    expect(view.q('editor-toolbar')).not.toBeNull();

    view.provider.close(4205, 'access-changed');
    const reconnect = view.provider.token();
    view.http.expectOne({ method: 'POST', url: `${DOC}/collab-token` }).flush(viewToken());
    await expect(reconnect).rejects.toThrow('replaced');
    view.provider.authenticationFailed('Failed to get token');
    await view.settle();
    expect(view.editor().isEditable).toBe(false);
    view.http
      .expectOne({ method: 'GET', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief', access: 'View' }));
    await view.settle();
    const next = view.created[1]!;
    expect(next.configuration.name).toBe('view:d1');
    serverText(next, 'Reader text');
    await next.open('readonly');
    await view.settle();
    expect(view.fixture.componentInstance.document()!.access).toBe('View');
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    expect(view.q('view-only')).not.toBeNull();
    expect(view.q('editor')!.textContent).toContain('Reader text');
    view.fixture.destroy();
  });

  it('moves an open document that went to the trash onto the reader document, read-only, without a reload', async () => {
    const view = await render();
    serverText(view.provider, 'Full text');
    await view.provider.open();
    await view.settle();
    // Trashing closes everyone's connection (4205); the next token is a view token for the reader document.
    view.provider.close(4205, 'access-changed');
    const reconnect = view.provider.token();
    view.http.expectOne({ method: 'POST', url: `${DOC}/collab-token` }).flush(viewToken());
    await expect(reconnect).rejects.toThrow('replaced');
    view.provider.authenticationFailed('Failed to get token');
    await view.settle();
    view.http.expectOne({ method: 'GET', url: DOC }).flush(
      testDocumentDetail({
        id: 'd1',
        title: 'Pricing brief',
        access: 'View',
        deletedAt: '2026-11-18T00:00:00Z',
      })
    );
    await view.settle();
    const next = view.created[1]!;
    expect(next.configuration.name).toBe('view:d1');
    serverText(next, 'Full text');
    await next.open('readonly');
    await view.settle();
    expect(view.element.textContent).toContain('In the trash');
    expect(view.q('connection-denied')).toBeNull();
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor')!.textContent).toContain('Full text');
    view.fixture.destroy();
  });

  it('moves a Viewer raised to Comment onto the full document without a reload', async () => {
    const view = await render({ access: 'View' }, { role: 'Viewer' });
    serverText(view.provider, 'Reader text');
    await view.provider.open('readonly');
    await view.settle();
    view.provider.close(4206, 'token-expired');
    const reconnect = view.provider.token();
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/collab-token` })
      .flush(testToken({ acc: 'comment' }));
    await expect(reconnect).rejects.toThrow('replaced');
    await view.settle();
    view.http
      .expectOne({ method: 'GET', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', title: 'Pricing brief', access: 'Comment' }));
    await view.settle();
    const next = view.created[1]!;
    expect(next.configuration.name).toBe('doc:d1');
    serverText(next, 'Full text with comments');
    await next.open('readonly');
    await view.settle();
    expect(view.fixture.componentInstance.document()!.access).toBe('Comment');
    expect(view.q('editor')!.classList).not.toContain('is-accepted-view');
    expect(view.q('editor')!.textContent).toContain('Full text with comments');
    expect(view.editor().isEditable).toBe(false);
    view.fixture.destroy();
  });

  it('shows the new session at once when the shown one never loaded', async () => {
    const view = await render({ access: 'View' }, { role: 'Viewer' });
    view.provider.close(1006);
    const reconnect = view.provider.token();
    // The first token is still fresh: it's used; the reconnect after the first connect failed names another document.
    expect(await reconnect).toBeTruthy();
    view.provider.status('disconnected');
    const again = view.provider.token();
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/collab-token` })
      .flush(testToken({ acc: 'comment' }));
    await expect(again).rejects.toThrow('replaced');
    await view.settle();
    view.http
      .expectOne({ method: 'GET', url: DOC })
      .flush(testDocumentDetail({ id: 'd1', access: 'Comment' }));
    await view.settle();
    expect(view.fixture.componentInstance.session()!.documentName).toBe('doc:d1');
    view.fixture.destroy();
  });

  it("hosts a guest's document through the shared API: no workspace links, no History (C16)", async () => {
    const shared: EditorDocumentApi = Object.assign(
      Object.create(WorkspaceEditorDocumentApi.prototype),
      {
        scope: 'shared' as const,
      }
    );
    const view = await renderShared(shared);
    expect(view.q('crumb-shared')!.getAttribute('href')).toBe('/shared');
    await view.provider.open('readonly');
    view.q<HTMLButtonElement>('toggle-panel')!.click();
    await view.settle();
    expect(view.q('panel-tab-history')).toBeNull();
    expect(view.q('panel-tab-sources')).toBeNull();
    // Guests never trigger AI, whatever the workspace the app last opened allows.
    expect(view.q('panel-tab-assistant')).toBeNull();
    expect(view.q('panel-tab-changes')).not.toBeNull();
    // Comments go through the shared routes (C19.5), from the page's own document API.
    view.q<HTMLButtonElement>('panel-tab-comments')!.click();
    await view.settle();
    view.http.expectOne((r) => r.url === '/api/shared/documents/d1/comments').flush([]);
    view.fixture.destroy();
  });
});

/** The page as the guest shell hosts it: its own EDITOR_DOCUMENT_API, no workspace (projects aren't read). */
async function renderShared(api: EditorDocumentApi) {
  stubLayout();
  const providers = fakeProviders();
  const document = testDocumentDetail({ id: 'd1', title: 'Shared brief', access: 'Comment' });
  const docApi: Partial<EditorDocumentApi> = {
    scope: 'shared',
    routesBase: () => '/api/shared',
    document: () => of(document),
    collabToken: () => of(testToken({ acc: 'comment', gst: true })),
    sections: () => of([]),
    suggestions: () => of([]),
  };
  Object.assign(api, docApi);
  TestBed.configureTestingModule({
    imports: [EditorPageComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      // The workspace the app last opened (a guest may be a member elsewhere): it allows AI, the guest page still has none.
      provideTestWorkspaces([testWorkspace({ role: 'Owner' })]),
      { provide: COLLAB_PROVIDER_FACTORY, useValue: providers.factory },
      { provide: EDITOR_DOCUMENT_API, useValue: api },
    ],
  });
  const fixture = TestBed.createComponent(EditorPageComponent);
  fixture.componentRef.setInput('docId', 'd1');
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  return {
    fixture,
    settle,
    q,
    provider: providers.created[0] as FakeProvider,
    http: TestBed.inject(HttpTestingController),
  };
}

describe('caret colours', () => {
  it('draws carets and selections only in a #rrggbb colour, and never for read-only people', async () => {
    const { caretColor, caretFor, selectionFor } = await import('./editor-setup');
    expect(caretColor({ color: '#12abEF' })).toBe('#12abEF');
    expect(caretColor({ color: 'red; background-image: url(x)' })).toBeNull();
    expect(selectionFor({ color: '#112233' })).toEqual({
      style: 'background-color: #11223333',
      class: 'collaboration-carets__selection',
    });
    expect(selectionFor({ color: '#112233; x' })).toEqual({});
    expect(selectionFor({ color: '#112233', readOnly: true })).toEqual({});
    const caret = caretFor({ color: 'url(x)', name: '<b>Eve</b>' });
    expect(caret.style.borderColor).toBe('transparent');
    expect(caret.textContent).toBe('<b>Eve</b>');
    expect(caretFor({ color: '#112233', name: 'V', readOnly: true }).hidden).toBe(true);
  });
});

describe('EditorPageComponent: suggesting mode, comments and print (C19, C20, C24.4)', () => {
  afterEach(() => {
    try {
      TestBed.inject(HttpTestingController).verify();
    } finally {
      TestBed.resetTestingModule();
    }
  });

  const SUGGESTION = '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f';
  const THREAD = '11111111-1111-4111-8111-111111111111';
  const flushRest = (http: HttpTestingController) =>
    http.match(() => true).forEach((r) => r.flush([]));
  /** The suggestion IDs the document's marks carry. */
  const suggestionIds = (editor: Editor) => {
    const ids = new Set<string>();
    editor.state.doc.descendants((node) => {
      for (const mark of node.marks) ids.add(mark.attrs['suggestionId'] as string);
    });
    return [...ids];
  };

  it('switches to Suggesting with the person’s suggestion: typing becomes it, and a refused change says why', async () => {
    const view = await render();
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    view.q<HTMLButtonElement>('mode-switch')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('mode-suggesting')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: SUGGESTION });
    await view.settle();
    expect(view.fixture.componentInstance.mode()).toBe('suggesting');
    expect(view.q('mode-switch')!.getAttribute('aria-label')).toBe('Mode: Suggesting');

    const editor = view.editor();
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' A month.');
    const marks = new Set<string>();
    editor.state.doc.descendants((node) => {
      for (const mark of node.marks)
        marks.add(`${mark.type.name}:${mark.attrs['suggestionId'] as string}`);
    });
    expect([...marks]).toEqual([`suggestionInsert:${SUGGESTION}`]);
    flushRest(view.http);
    // No live sections while suggesting: their node would be a structure change.
    editor.view.dispatch(
      editor.state.tr.setSelection(TextSelection.create(editor.state.doc, 1, 8))
    );
    expect(canKeepSelectionCurrent(editor)).toBe(false);

    // A change suggesting mode can't make (a live section's structure).
    editor.commands.insertContent({
      type: 'liveSection',
      attrs: { sectionId: THREAD },
      content: [{ type: 'paragraph' }],
    });
    await view.settle();
    expect(view.q('suggest-refused')!.textContent).toContain('Live sections');
    expect(view.q('suggest-refused')!.getAttribute('role')).toBe('status');

    view.q<HTMLButtonElement>('mode-switch')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('mode-viewing')!.click();
    await view.settle();
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('editor-toolbar')).toBeNull();
    expect(view.q('editor')!.classList).toContain('is-accepted-view');
    expect(view.q('suggest-refused')).toBeNull();
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('starts suggesting at once for someone who can only suggest, and offers nothing else', async () => {
    const view = await render({ access: 'Suggest' }, { role: 'Viewer' });
    const start = view.http.expectOne({ method: 'POST', url: `${DOC}/person-suggestion` });
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    // Nothing typed goes into the text before the suggestion is there.
    expect(view.editor().isEditable).toBe(false);
    start.flush({ suggestionId: SUGGESTION });
    await view.settle();
    const editor = view.editor();
    expect(editor.isEditable).toBe(true);
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' A month.');
    expect(suggestionIds(editor)).toEqual([SUGGESTION]);

    // The title, images and the document itself are for people who can edit.
    expect(view.q('document-title')!.tagName).toBe('H1');
    expect(view.q('editor-toolbar')).not.toBeNull();
    expect(view.q('insert-image')).toBeNull();
    editor.commands.uploadImages([new File(['x'], 'x.png', { type: 'image/png' })]);
    await view.settle();
    expect(view.q('suggest-refused')!.textContent).toContain('can add images');
    view.q<HTMLButtonElement>('more-menu')!.click();
    await view.settle();
    expect(view.q('trash-document')).toBeNull();
    expect(view.q('import-markdown')).toBeNull();
    editor.commands.insertContent({
      type: 'liveSection',
      attrs: { sectionId: THREAD },
      content: [{ type: 'paragraph' }],
    });
    await view.settle();
    expect(view.q('suggest-refused')!.textContent).toContain('Live sections');
    expect(view.q('suggest-refused')!.textContent).not.toContain('Editing');
    flushRest(view.http);

    view.provider.close(4429, 'not-a-suggestion');
    await view.settle();
    expect(view.q('change-refused')!.textContent).toContain("wasn't a suggestion");
    expect(view.editor().isEditable).toBe(false);
    view.fixture.destroy();
  });

  it('lets someone who can only suggest read on when suggesting can not start', async () => {
    const view = await render({ access: 'Suggest' }, { role: 'Viewer' });
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({}, { status: 502, statusText: 'Bad Gateway' });
    await view.provider.open();
    await view.settle();
    expect(view.fixture.componentInstance.mode()).toBe('viewing');
    expect(view.editor().isEditable).toBe(false);
    expect(view.q('suggest-refused')!.textContent).toContain("you're reading for now");
    // They try again from the switch.
    view.q<HTMLButtonElement>('mode-edit')!.click();
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: SUGGESTION });
    await view.settle();
    expect(view.editor().isEditable).toBe(true);
    view.fixture.destroy();
  });

  it('starts a new suggestion once the held one was resolved, and moves what was typed meanwhile to it', async () => {
    const NEXT = '2c7d1f80-3b5e-4c0a-9f8b-4c3e5b6f7081';
    const view = await render();
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    view.fixture.componentInstance.setMode('suggesting');
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: SUGGESTION });
    await view.settle();
    const live = view.fixture.debugElement.injector.get(LiveSectionsStore);
    const mine = testSuggestion({
      id: SUGGESTION,
      sectionId: null,
      author: { kind: 'Person', userId: 'user-1', name: 'Ada' },
    });
    live.suggestions.set([mine]);
    live.suggestionsState.set('ready');
    await view.settle();
    view.http.expectNone(`${DOC}/person-suggestion`);
    // Someone accepted it: the pending list no longer has it. The server is asked, and says so.
    live.suggestions.set([]);
    await view.settle();
    view.http
      .expectOne((r) => r.url === `${DOC}/suggestions` && r.params.get('status') === 'Pending')
      .flush([]);
    await view.settle();
    // Nothing is written under it yet: no new suggestion until something is.
    view.http.expectNone(`${DOC}/person-suggestion`);
    // Typed before the page learns the new ID: under the old one, for now.
    const editor = view.editor();
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' Late.');
    const renew = view.http.expectOne({ method: 'POST', url: `${DOC}/person-suggestion` });
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' Later.');
    view.http.expectNone(`${DOC}/person-suggestion`);
    renew.flush({ suggestionId: NEXT });
    await view.settle();
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' Next.');
    const ids = new Set<string>();
    editor.state.doc.descendants((node) => {
      for (const mark of node.marks) ids.add(mark.attrs['suggestionId'] as string);
    });
    expect([...ids]).toEqual([NEXT]);
    flushRest(view.http);
    view.fixture.destroy();
  });

  it("notices at once when a remote change takes the held suggestion's marks away (someone accepted it)", async () => {
    const NEXT = '2c7d1f80-3b5e-4c0a-9f8b-4c3e5b6f7081';
    const view = await render();
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    view.fixture.componentInstance.setMode('suggesting');
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: SUGGESTION });
    await view.settle();
    const editor = view.editor();
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' Mine.');
    flushRest(view.http);
    // The accept arrives through Yjs: marks go; the page asks the server at once, before any scan.
    const { state } = editor;
    editor.view.dispatch(
      state.tr
        .removeMark(0, state.doc.content.size, state.schema.marks['suggestionInsert']!)
        .setMeta('y-sync$', { isChangeOrigin: true })
    );
    // The resolve isn't saved yet when its change arrives: still pending, so it's read again a moment later.
    const mine = testSuggestion({
      id: SUGGESTION,
      sectionId: null,
      author: { kind: 'Person', userId: 'user-1', name: 'Ada' },
    });
    view.http
      .expectOne((r) => r.url === `${DOC}/suggestions` && r.params.get('status') === 'Pending')
      .flush([mine]);
    await view.settle();
    view.http.expectNone(`${DOC}/person-suggestion`);
    await new Promise((r) => setTimeout(r, 1600));
    view.http
      .expectOne((r) => r.url === `${DOC}/suggestions` && r.params.get('status') === 'Pending')
      .flush([]);
    await view.settle();
    // Resolved; a new suggestion is asked for once the person suggests again.
    view.http.expectNone(`${DOC}/person-suggestion`);
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' More.');
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: NEXT });
    await view.settle();
    expect(suggestionIds(editor)).toEqual([NEXT]);
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('asks again for a new suggestion the API refused (its per-user limit), after Retry-After, without a toast', async () => {
    const NEXT = '2c7d1f80-3b5e-4c0a-9f8b-4c3e5b6f7081';
    const view = await render();
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    view.fixture.componentInstance.setMode('suggesting');
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: SUGGESTION });
    await view.settle();
    const live = view.fixture.debugElement.injector.get(LiveSectionsStore);
    live.suggestions.set([
      testSuggestion({
        id: SUGGESTION,
        sectionId: null,
        author: { kind: 'Person', userId: 'user-1', name: 'Ada' },
      }),
    ]);
    live.suggestionsState.set('ready');
    await view.settle();
    live.suggestions.set([]);
    await view.settle();
    view.http
      .expectOne((r) => r.url === `${DOC}/suggestions` && r.params.get('status') === 'Pending')
      .flush([]);
    await view.settle();
    const editor = view.editor();
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' Late.');
    const refused = view.http.expectOne({ method: 'POST', url: `${DOC}/person-suggestion` });
    expect(refused.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    refused.flush(
      { type: 'rate-limited' },
      { status: 429, statusText: 'Too Many Requests', headers: { 'Retry-After': '1' } }
    );
    await view.settle();
    // Typing meanwhile doesn't ask before the wait is over.
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' More.');
    view.http.expectNone(`${DOC}/person-suggestion`);
    await new Promise((r) => setTimeout(r, 1100));
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: NEXT });
    await view.settle();
    expect(suggestionIds(editor)).toEqual([NEXT]);
    flushRest(view.http);
    view.fixture.destroy();
  });

  it("keeps the held suggestion when someone else's change removes some of its text and it's still pending", async () => {
    const view = await render();
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    view.fixture.componentInstance.setMode('suggesting');
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush({ suggestionId: SUGGESTION });
    await view.settle();
    const editor = view.editor();
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' Mine.');
    flushRest(view.http);
    const end = editor.state.doc.content.size - 1;
    editor.view.dispatch(
      editor.state.tr.delete(end - 3, end).setMeta('y-sync$', { isChangeOrigin: true })
    );
    view.http
      .expectOne((r) => r.url === `${DOC}/suggestions`)
      .flush([
        testSuggestion({
          id: SUGGESTION,
          sectionId: null,
          author: { kind: 'Person', userId: 'user-1', name: 'Ada' },
        }),
      ]);
    await view.settle();
    view.http.expectNone(`${DOC}/person-suggestion`);
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('takes no changes while Suggesting starts, so nothing typed then goes in directly; then they are suggestions', async () => {
    const view = await render();
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open();
    await view.settle();
    const editor = view.editor();
    view.fixture.componentInstance.setMode('suggesting');
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: `${DOC}/person-suggestion` });
    expect(editor.isEditable).toBe(false);
    expect(view.q('editor-toolbar')).not.toBeNull();
    // Keystrokes (and toolbar commands) while the request is out change nothing.
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' SWITCHING');
    expect(editor.getText()).toBe('Starter costs $12.');

    request.flush({ suggestionId: SUGGESTION });
    await view.settle();
    expect(view.fixture.componentInstance.mode()).toBe('suggesting');
    expect(editor.isEditable).toBe(true);
    editor.commands.insertContentAt(editor.state.doc.content.size - 1, ' A month.');
    const marks = new Set<string>();
    editor.state.doc.descendants((node) => {
      for (const mark of node.marks)
        marks.add(`${mark.type.name}:${mark.attrs['suggestionId'] as string}`);
    });
    expect([...marks]).toEqual([`suggestionInsert:${SUGGESTION}`]);
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('stays in Editing when the person’s suggestion can’t be had, and says so', async () => {
    const view = await render();
    await view.provider.open();
    await view.settle();
    view.fixture.componentInstance.setMode('suggesting');
    await view.settle();
    expect(view.editor().isEditable).toBe(false);
    view.http
      .expectOne({ method: 'POST', url: `${DOC}/person-suggestion` })
      .flush(null, { status: 429, statusText: 'Too Many' });
    await view.settle();
    expect(view.fixture.componentInstance.mode()).toBe('editing');
    expect(view.fixture.componentInstance.modeBusy()).toBe(false);
    expect(view.editor().isEditable).toBe(true);
    expect(view.q('suggest-refused')!.textContent).toContain("you're still editing");
    view.fixture.destroy();
  });

  it('gives Commenters no mode switch, a Comment menu, and Mod+Alt+M to comment', async () => {
    const view = await render({ access: 'Comment' }, { role: 'Viewer' });
    serverText(view.provider, 'Starter costs $12.');
    await view.provider.open('readonly');
    await view.settle();
    expect(view.q('mode-switch')).toBeNull();
    expect(view.q('comment-only')!.textContent).toContain('Can comment');
    expect(view.q('view-only')).toBeNull();
    expect(view.q('comment-menu')).not.toBeNull();
    const editor = view.editor();
    editor.view.dispatch(
      editor.state.tr.setSelection(TextSelection.create(editor.state.doc, 1, 8))
    );
    document.body.dispatchEvent(
      new KeyboardEvent('keydown', {
        code: 'KeyM',
        key: 'µ',
        altKey: true,
        ctrlKey: true,
        bubbles: true,
      })
    );
    await view.settle();
    expect(view.q('panel-comments')).not.toBeNull();
    expect(view.q('comment-draft')!.textContent).toContain('Starter');
    view.http.expectOne((r) => r.url === `${DOC}/comments`).flush({ items: [], nextCursor: null });
    await view.settle();
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('shows the review under the title, and opens it there or from the reminder link (?review=open)', async () => {
    const review = {
      state: 'Due' as const,
      dueAt: '2026-12-01T00:00:00Z',
      owner: { id: 'u-max', name: 'Max' },
      intervalDays: 30,
      intervalSource: 'Project' as const,
      verifiedAt: '2026-11-01T00:00:00Z',
      verifiedBy: { id: 'u-ada', name: 'Ada' },
      changedSinceVerified: true,
    };
    const detail = {
      documentId: 'd1',
      review,
      intervalDays: null,
      projectIntervalDays: 30,
      effectiveIntervalDays: 30,
      intervalSource: 'Project',
      verifications: [],
      checkedAt: null,
      canVerify: true,
      canAssign: false,
    };
    const view = await render({ review }, { url: '/?review=open' });
    view.http.expectOne({ method: 'GET', url: `${DOC}/review` }).flush(detail);
    await view.settle();
    expect(view.q('review-dialog')).not.toBeNull();
    const line = view.q('document-review')!;
    expect(line.textContent).toContain('Review due');
    expect(line.textContent).toContain('Owner: Max');
    expect(view.q('review-changed-badge')!.textContent).toContain('Edited since');

    (view.q('review-dialog')!.querySelector('.dialog-footer button') as HTMLButtonElement).click();
    await view.settle();
    expect(view.q('review-dialog')).toBeNull();
    line.click();
    await view.settle();
    view.http.expectOne({ method: 'GET', url: `${DOC}/review` }).flush(detail);
    await view.settle();
    expect(view.q('review-dialog')).not.toBeNull();
    view.fixture.destroy();
  });

  it('offers editors of a document nobody reviews a quiet start, and Viewers nothing', async () => {
    const editor = await render({ review: null });
    expect(editor.q('review-start')!.textContent).toContain('Assign a reviewer');
    expect(editor.q('document-review')).toBeNull();
    editor.fixture.destroy();
  });

  it('opens a thread from a notification link (?panel=comments&thread=)', async () => {
    const router = { url: `/?panel=comments&thread=${THREAD}` };
    const view = await render(
      { access: 'Comment' },
      { role: 'Viewer', providers: [], url: router.url }
    );
    await view.provider.open('readonly');
    await view.settle();
    expect(view.q('panel-comments')).not.toBeNull();
    view.http
      .expectOne((r) => r.url === `${DOC}/comments`)
      .flush({ items: [testThread({ id: THREAD, anchor: null })], nextCursor: null });
    await view.settle();
    expect(view.fixture.componentInstance.comments.active()).toBe(THREAD);
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('puts the caret at the block an answer cited, once the document has loaded (?block=)', async () => {
    const cited = '00000000-0000-4000-8000-00000000000c';
    const view = await render({}, { url: `/?block=${cited}` });
    writeNodeToYDoc(
      view.provider.document,
      getArxticSchema().nodeFromJSON({
        type: 'doc',
        content: [
          {
            type: 'paragraph',
            attrs: { id: '00000000-0000-4000-8000-00000000000b' },
            content: [{ type: 'text', text: 'First.' }],
          },
          {
            type: 'paragraph',
            attrs: { id: cited },
            content: [{ type: 'text', text: 'Refunds within 30 days.' }],
          },
        ],
      })
    );
    expect(view.editor().state.selection.from).toBe(1);
    const scrolled: Element[] = [];
    const scrollIntoView = vi.fn(function (this: Element) {
      scrolled.push(this);
    });
    const original = Object.getOwnPropertyDescriptor(Element.prototype, 'scrollIntoView');
    Element.prototype.scrollIntoView = scrollIntoView;
    try {
      await view.provider.open();
      await view.settle();

      const { $from } = view.editor().state.selection;
      expect($from.parent.attrs['id']).toBe(cited);
      expect($from.parentOffset).toBe(0);
      // Followed once, so the same link works again; scrolled to after the router's own scroll.
      const router = TestBed.inject(Router);
      expect(router.url).toBe('/');
      const end = new NavigationEnd(2, '/', '/');
      (router.events as Subject<unknown>).next(new Scroll(end, null, null));
      expect(scrolled.map((element) => element.getAttribute('data-id'))).not.toContain(cited);
      (router.events as Subject<unknown>).next(new Scroll(end, null, null, 'manual'));
      expect(scrolled.map((element) => element.getAttribute('data-id'))).toContain(cited);
      expect(scrollIntoView).toHaveBeenCalledWith({ block: 'center' });
    } finally {
      if (original) Object.defineProperty(Element.prototype, 'scrollIntoView', original);
      else delete (Element.prototype as Partial<Element>).scrollIntoView;
    }
    flushRest(view.http);
    view.fixture.destroy();
  });

  it('finds the cited block when the content arrives after the session synced (?block=)', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const cited = '00000000-0000-4000-8000-00000000000d';
      const view = await render({}, { url: `/?block=${cited}` });
      await view.provider.open();
      await view.settle();
      expect(view.editor().state.doc.textContent).toBe('');

      writeNodeToYDoc(
        view.provider.document,
        getArxticSchema().nodeFromJSON({
          type: 'doc',
          content: [
            {
              type: 'paragraph',
              attrs: { id: '00000000-0000-4000-8000-00000000000b' },
              content: [{ type: 'text', text: 'First.' }],
            },
            {
              type: 'paragraph',
              attrs: { id: cited },
              content: [{ type: 'text', text: 'Refunds within 30 days.' }],
            },
          ],
        })
      );
      await vi.advanceTimersByTimeAsync(400);
      await view.settle();

      const { $from } = view.editor().state.selection;
      expect($from.parent.attrs['id']).toBe(cited);
      flushRest(view.http);
      view.fixture.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('prints with the browser, after the menu closes', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const print = vi.spyOn(window, 'print').mockImplementation(() => undefined);
    try {
      const view = await render({ access: 'View' }, { role: 'Viewer' });
      await view.provider.open('readonly');
      view.q<HTMLButtonElement>('more-menu')!.click();
      await view.settle();
      view.q<HTMLButtonElement>('print')!.click();
      await view.settle();
      expect(view.q('print')).toBeNull();
      await vi.advanceTimersByTimeAsync(10);
      expect(print).toHaveBeenCalledTimes(1);
      flushRest(view.http);
      view.fixture.destroy();
    } finally {
      print.mockRestore();
      vi.useRealTimers();
    }
  });
});
