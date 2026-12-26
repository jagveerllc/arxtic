import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocument, testDocumentDetail, testProject } from '@/features/projects/testing';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import { TrashPageComponent } from './trash.page';

const DOCUMENTS_URL = '/api/workspaces/acme/documents';
const STARRED_URL = '/api/workspaces/acme/documents/starred';

async function render(role: WorkspaceRole = 'Member', { fail = false } = {}) {
  TestBed.configureTestingModule({
    imports: [TrashPageComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
    ],
  });
  const fixture = TestBed.createComponent(TrashPageComponent);
  fixture.detectChanges();
  await fixture.whenStable();
  const http = TestBed.inject(HttpTestingController);
  http
    .expectOne('/api/workspaces/acme/projects')
    .flush([testProject({ id: 'project-1', name: 'Payments' })]);
  const list = http.expectOne((r) => r.url === DOCUMENTS_URL && r.method === 'GET');
  expect(list.request.params.get('deleted')).toBe('true');
  // The API's order (last edit), not the order they were deleted in.
  if (fail) list.flush({}, { status: 500, statusText: 'Error' });
  else
    list.flush([
      testDocument({ id: 'old', title: 'Deleted long ago', deletedAt: '2026-09-01T00:00:00Z' }),
      testDocument({ id: 'new', title: 'Deleted today', deletedAt: '2026-10-31T00:00:00Z' }),
      testDocument({ id: 'mid', title: 'Deleted last week', deletedAt: '2026-10-24T00:00:00Z' }),
    ]);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  return {
    element,
    http,
    settle,
    titles: () =>
      Array.from(element.querySelectorAll('[data-testid="document-title"]')).map((e) =>
        e.textContent?.trim()
      ),
    buttons: (testId: string) =>
      Array.from(element.querySelectorAll<HTMLButtonElement>(`[data-testid="${testId}"]`)),
  };
}

describe('TrashPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('says when the trash fails to load instead of calling it empty, and loads it again', async () => {
    const view = await render('Member', { fail: true });

    expect(view.element.querySelector('[data-testid="trash-error"]')).not.toBeNull();
    expect(view.element.querySelector('[data-testid="trash-empty"]')).toBeNull();
    view.element.querySelector<HTMLButtonElement>('[data-testid="trash-error"] button')!.click();
    view.http.expectOne((r) => r.url === DOCUMENTS_URL && r.method === 'GET').flush([]);
    await view.settle();
    expect(view.element.querySelector('[data-testid="trash-error"]')).toBeNull();
    expect(view.element.querySelector('[data-testid="trash-empty"]')).not.toBeNull();
  });

  it('lists the trash most recently deleted first, with each project', async () => {
    const view = await render();

    expect(view.titles()).toEqual(['Deleted today', 'Deleted last week', 'Deleted long ago']);
    expect(view.element.textContent).toContain('Payments');
    expect(view.element.textContent).toContain('Deleted');
    expect(view.element.querySelector('[data-testid="document-link"]')).toBeNull();
  });

  it('restores a document', async () => {
    const view = await render();

    view.buttons('restore')[0].click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/new/restore-from-trash` })
      .flush(testDocumentDetail({ id: 'new' }));
    await view.settle();

    expect(view.titles()).toEqual(['Deleted last week', 'Deleted long ago']);
  });

  it('reloads the starred list after a restore: a star the document had comes back with it', async () => {
    const view = await render();
    const starred = TestBed.inject(StarredDocumentsStore);
    starred.ensureLoaded();
    view.http.expectOne(STARRED_URL).flush([]);

    view.buttons('restore')[0].click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/new/restore-from-trash` })
      .flush(testDocumentDetail({ id: 'new' }));
    view.http.expectOne(STARRED_URL).flush([testDocument({ id: 'new', title: 'Back' })]);
    await view.settle();

    expect(starred.isStarred('new')).toBe(true);
  });

  it('deletes a document for good only after confirming', async () => {
    const view = await render();

    view.buttons('delete-forever')[1].click();
    await view.settle();
    expect(view.element.textContent).toContain("can't be undone");
    view.http.expectNone((r) => r.method === 'DELETE');
    view.element.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click();
    await view.settle();

    const request = view.http.expectOne(
      (r) => r.method === 'DELETE' && r.url === `${DOCUMENTS_URL}/mid`
    );
    expect(request.request.params.get('permanent')).toBe('true');
    request.flush(null);
    await view.settle();
    expect(view.titles()).toEqual(['Deleted today', 'Deleted long ago']);
  });

  it('keeps the document when deleting fails', async () => {
    const view = await render();

    view.buttons('delete-forever')[0].click();
    await view.settle();
    view.element.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click();
    await view.settle();
    view.http
      .expectOne((r) => r.method === 'DELETE')
      .flush({ type: 'document-conflict' }, { status: 409, statusText: 'Conflict' });
    await view.settle();

    expect(view.titles().length).toBe(3);
    expect(view.buttons('restore').every((b) => !b.disabled)).toBe(true);
  });

  it('lets Viewers see the trash but not restore or delete', async () => {
    const view = await render('Viewer');

    expect(view.titles().length).toBe(3);
    expect(view.buttons('restore')).toEqual([]);
    expect(view.buttons('delete-forever')).toEqual([]);
    expect(view.element.textContent).toContain("You're a Viewer here");
  });
});
