import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testGoogleAccount } from '@/features/sources/testing';
import { testDocument, testDocumentDetail, testProject } from '../testing';
import { StarredDocumentsStore } from '../starred.store';
import type { DocumentSummary } from '@/api/documents';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import type { ConnectorType } from '@/api/types';
import { DocumentsTabComponent } from './documents-tab';

const DOCUMENTS_URL = '/api/workspaces/acme/documents';

async function render(
  role: WorkspaceRole = 'Member',
  documents = [testDocument()],
  available: ConnectorType[] = ['WebPage'],
  starred: DocumentSummary[] = []
) {
  TestBed.configureTestingModule({
    imports: [DocumentsTabComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings({ connectors: { available, githubApp: false } }),
      provideTestWorkspaces([testWorkspace({ role })]),
    ],
  });
  const fixture = TestBed.createComponent(DocumentsTabComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.detectChanges();
  await fixture.whenStable();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne(`${DOCUMENTS_URL}/starred`).flush(starred);
  const list = http.expectOne((r) => r.url === DOCUMENTS_URL && r.method === 'GET');
  expect(list.request.params.get('projectId')).toBe('project-1');
  list.flush(documents);
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  return {
    fixture,
    element,
    http,
    settle,
    find: <T extends Element = HTMLElement>(id: string) =>
      element.querySelector<T>(`[data-testid="${id}"]`),
    navigate: vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true),
  };
}

describe('DocumentsTabComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("lists the project's documents, each opening the editor", async () => {
    const view = await render('Member', [
      testDocument({ id: 'd1', title: 'Pricing brief', liveSectionCount: 2 }),
      testDocument({ id: 'd2', title: '' }),
    ]);

    const rows = view.element.querySelectorAll('[data-testid="document-row"]');
    expect(rows.length).toBe(2);
    expect(rows[0].querySelector('a')!.getAttribute('href')).toBe('/w/acme/d/d1');
    expect(rows[0].textContent).toContain('2 live');
    expect(rows[1].textContent).toContain('Untitled');
  });

  it('offers to try again when the documents could not be read, instead of saying there are none', async () => {
    const view = await render('Member', []);
    view.fixture.componentRef.setInput('projectId', 'project-2');
    await view.settle();
    const list = () => view.http.expectOne((r) => r.url === DOCUMENTS_URL && r.method === 'GET');
    list().flush(null, { status: 500, statusText: 'Server Error' });
    await view.settle();
    expect(view.find('documents-empty')).toBeNull();

    view.find('documents-error')!.querySelector('button')!.click();
    list().flush([]);
    await view.settle();
    expect(view.find('documents-error')).toBeNull();
    expect(view.find('documents-empty')).not.toBeNull();
  });

  it('creates an untitled document and opens it', async () => {
    const view = await render();

    view.find<HTMLButtonElement>('new-document')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: DOCUMENTS_URL });
    expect(request.request.body).toEqual({ projectId: 'project-1', title: 'Untitled' });
    request.flush(testDocumentDetail({ id: 'd9' }));
    await view.settle();

    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'd9']);
  });

  it('re-enables New document when creating fails (the interceptor shows why)', async () => {
    const view = await render();

    view.find<HTMLButtonElement>('new-document')!.click();
    await view.settle();
    expect(view.find<HTMLButtonElement>('new-document')!.disabled).toBe(true);
    view.http
      .expectOne({ method: 'POST', url: DOCUMENTS_URL })
      .flush({ type: 'collab-unavailable' }, { status: 502, statusText: 'Bad Gateway' });
    await view.settle();

    expect(view.find<HTMLButtonElement>('new-document')!.disabled).toBe(false);
    expect(view.navigate).not.toHaveBeenCalled();
  });

  it('moves a document to the trash after confirming', async () => {
    const view = await render('Member', [testDocument({ id: 'd1' }), testDocument({ id: 'd2' })]);

    view.find<HTMLButtonElement>('trash-document')!.click();
    await view.settle();
    view.find<HTMLButtonElement>('confirm')!.click();
    await view.settle();
    view.http.expectOne({ method: 'DELETE', url: `${DOCUMENTS_URL}/d1` }).flush(null);
    await view.settle();

    expect(view.element.querySelectorAll('[data-testid="document-row"]').length).toBe(1);
  });

  it('shows Viewers the documents without New, Import or Trash', async () => {
    const view = await render('Viewer');

    expect(view.element.querySelectorAll('[data-testid="document-row"]').length).toBe(1);
    expect(view.find('new-document')).toBeNull();
    expect(view.find('import-markdown')).toBeNull();
    expect(view.find('trash-document')).toBeNull();
    expect(view.find('duplicate-document')).toBeNull();
    expect(view.find('star-document')).not.toBeNull();
  });

  it('filters to the documents due for review while some are, each with its badge', async () => {
    const due = (state: 'Due' | 'Overdue' | 'Verified') => ({
      state,
      dueAt: '2026-12-01T00:00:00Z',
      owner: { id: 'u-max', name: 'Max' },
      intervalDays: 90,
      intervalSource: 'Default' as const,
      verifiedAt: '2026-09-01T00:00:00Z',
      verifiedBy: { id: 'u-max', name: 'Max' },
      changedSinceVerified: false,
    });
    const view = await render('Member', [
      testDocument({ id: 'd1', title: 'Pricing', review: due('Overdue') }),
      testDocument({ id: 'd2', title: 'Roadmap', review: due('Verified') }),
      testDocument({ id: 'd3', title: 'Plain' }),
    ]);

    const rows = () => [...view.element.querySelectorAll('[data-testid="document-row"]')];
    expect(
      rows().map(
        (row) => row.querySelector('[data-testid="review-badge"]')?.textContent?.trim() ?? null
      )
    ).toEqual(['Review overdue', null, null]);
    expect(view.find('documents-filter-due')?.textContent).toContain('1');
    view.find<HTMLButtonElement>('documents-filter-due')!.click();
    await view.settle();
    expect(rows().map((row) => row.textContent)).toEqual([expect.stringContaining('Pricing')]);
    expect(view.find('documents-filter-due')!.getAttribute('aria-pressed')).toBe('true');
    view.find<HTMLButtonElement>('documents-filter-all')!.click();
    await view.settle();
    expect(rows().length).toBe(3);
  });

  it('offers no review filter while nothing is due', async () => {
    const view = await render('Member', [testDocument({ id: 'd1' })]);

    expect(view.find('documents-filter')).toBeNull();
  });

  it('says so when the project has no documents', async () => {
    const view = await render('Member', []);

    expect(view.find('documents-empty')!.textContent).toContain('No documents yet');
  });

  it('offers Import from Google Docs when the server has Google Drive, and opens the new document', async () => {
    const view = await render('Member', [testDocument()], ['WebPage', 'GoogleDrive']);
    view.find<HTMLButtonElement>('import-google-doc')!.click();
    await view.settle();
    view.http
      .expectOne('/api/workspaces/acme/projects/project-1/credentials')
      .flush([testGoogleAccount({ Policy: 'document' })]);
    await view.settle();

    const select = view.find<HTMLSelectElement>('drive-file')!;
    select.value = 'file-policy';
    select.dispatchEvent(new Event('change'));
    await view.settle();
    view.find<HTMLButtonElement>('import-google-submit')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/import-google` })
      .flush(testDocumentDetail({ id: 'doc-google' }), { status: 201, statusText: 'Created' });
    await view.settle();

    expect(view.find('import-google-dialog')).toBeNull();
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'doc-google']);
  });

  it("doesn't offer Google Docs without Google Drive on the server, or to Viewers", async () => {
    const without = await render('Member');
    expect(without.find('import-google-doc')).toBeNull();
    TestBed.resetTestingModule();

    const viewer = await render('Viewer', [testDocument()], ['GoogleDrive']);
    expect(viewer.find('import-google-doc')).toBeNull();
  });

  it('duplicates a document into the project chosen, then opens the copy', async () => {
    const view = await render('Member', [
      testDocument({ id: 'd1', title: 'Pricing brief', projectId: 'project-1' }),
    ]);

    view.find<HTMLButtonElement>('duplicate-document')!.click();
    await view.settle();
    view.http
      .expectOne('/api/workspaces/acme/projects')
      .flush([
        testProject({ id: 'project-1', name: 'Payments' }),
        testProject({ id: 'project-2', name: 'Research' }),
      ]);
    await view.settle();
    expect(view.find<HTMLInputElement>('duplicate-title')!.value).toBe('Copy of Pricing brief');
    const project = view.find<HTMLSelectElement>('duplicate-project')!;
    expect(project.value).toBe('project-1');
    project.value = 'project-2';
    project.dispatchEvent(new Event('change'));
    await view.settle();
    view.find<HTMLButtonElement>('duplicate-submit')!.click();
    await view.settle();

    const request = view.http.expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/d1/duplicate` });
    expect(request.request.body).toEqual({
      title: 'Copy of Pricing brief',
      projectId: 'project-2',
    });
    request.flush(testDocumentDetail({ id: 'copy', projectId: 'project-2' }));
    await view.settle();

    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'copy']);
    expect(view.find('duplicate-dialog')).toBeNull();
  });

  it('takes a document moved to the trash out of the starred list', async () => {
    const starred = testDocument({ id: 'd1', title: 'Starred one' });
    const view = await render(
      'Member',
      [starred, testDocument({ id: 'd2' })],
      ['WebPage'],
      [starred]
    );
    const store = TestBed.inject(StarredDocumentsStore);
    expect(store.isStarred('d1')).toBe(true);
    expect(view.find('star-document')!.getAttribute('aria-pressed')).toBe('true');

    view.find<HTMLButtonElement>('trash-document')!.click();
    await view.settle();
    view.find<HTMLButtonElement>('confirm')!.click();
    await view.settle();
    view.http.expectOne({ method: 'DELETE', url: `${DOCUMENTS_URL}/d1` }).flush(null);
    await view.settle();

    expect(store.documents()).toEqual([]);
  });
});
