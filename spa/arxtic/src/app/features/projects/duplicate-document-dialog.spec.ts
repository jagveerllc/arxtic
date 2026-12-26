import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { ToastService } from '@jagveerllc/platform/ui';
import { copyTitle, type DocumentSummary } from '@/api/documents';
import { testDocument, testDocumentDetail, testProject } from './testing';
import { DuplicateDocumentDialogComponent } from './duplicate-document-dialog';

const DOCUMENTS_URL = '/api/workspaces/acme/documents';

async function render(
  document: DocumentSummary = testDocument({ id: 'd1', title: 'Pricing brief', projectId: 'p1' })
) {
  TestBed.configureTestingModule({
    imports: [DuplicateDocumentDialogComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const fixture = TestBed.createComponent(DuplicateDocumentDialogComponent);
  fixture.componentRef.setInput('document', document);
  const closed = vi.fn();
  const created = vi.fn();
  fixture.componentInstance.close.subscribe(closed);
  fixture.componentInstance.created.subscribe(created);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http
    .expectOne('/api/workspaces/acme/projects')
    .flush([
      testProject({ id: 'p1', name: 'Payments' }),
      testProject({ id: 'p2', name: 'Research' }),
      testProject({ id: 'p-old', name: 'Old', archivedAt: '2026-10-01T00:00:00Z' }),
    ]);
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const find = <T extends Element = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`);
  return {
    fixture,
    element,
    http,
    settle,
    find,
    closed,
    created,
    type: async (value: string) => {
      const field = find<HTMLInputElement>('duplicate-title')!;
      field.value = value;
      field.dispatchEvent(new Event('input'));
      await settle();
    },
  };
}

describe('copyTitle', () => {
  it('puts "Copy of" before the title, cut at the limit as the API cuts it', () => {
    expect(copyTitle('  Plan ')).toBe('Copy of Plan');
    expect(copyTitle('')).toBe('Copy of Untitled');
    const long = copyTitle('x'.repeat(300));
    expect(long).toHaveLength(200);
    expect(long.startsWith('Copy of x')).toBe(true);
    expect(copyTitle(`${'y'.repeat(191)} z`)).toBe(`Copy of ${'y'.repeat(191)}`);
  });
});

describe('DuplicateDocumentDialogComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('starts from "Copy of" the title, in the same project, and says what comes along', async () => {
    const view = await render();

    expect(view.find('duplicate-dialog')!.getAttribute('role')).toBe('dialog');
    expect(view.find<HTMLInputElement>('duplicate-title')!.value).toBe('Copy of Pricing brief');
    const project = view.find<HTMLSelectElement>('duplicate-project')!;
    expect(project.value).toBe('p1');
    expect(Array.from(project.options).map((o) => o.textContent?.trim())).toEqual([
      'Payments',
      'Research',
    ]);
    expect(view.find('duplicate-dialog')!.textContent).toContain(
      'ask first before they change anything'
    );
  });

  it('sends the title and project, says the live sections ask first, and hands the copy on', async () => {
    const view = await render();
    const success = vi.spyOn(TestBed.inject(ToastService), 'success');
    await view.type('  Pricing brief for EMEA  ');

    view.find<HTMLButtonElement>('duplicate-submit')!.click();
    await view.settle();
    expect(view.find<HTMLButtonElement>('duplicate-submit')!.disabled).toBe(true);
    const request = view.http.expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/d1/duplicate` });
    expect(request.request.body).toEqual({ title: 'Pricing brief for EMEA', projectId: 'p1' });
    const copy = testDocumentDetail({ id: 'copy', liveSectionCount: 2 });
    request.flush(copy);
    await view.settle();

    expect(view.created).toHaveBeenCalledWith(copy);
    expect(success).toHaveBeenCalledWith(
      'Duplicated. Its live sections ask before they change anything.'
    );
  });

  it('starts with the first active project when the document is in an archived one', async () => {
    const view = await render(testDocument({ id: 'd1', title: 'Old plan', projectId: 'p-old' }));

    expect(view.find<HTMLSelectElement>('duplicate-project')!.value).toBe('p1');
    view.find<HTMLButtonElement>('duplicate-submit')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/d1/duplicate` });
    expect(request.request.body).toEqual({ title: 'Copy of Old plan', projectId: 'p1' });
    request.flush(testDocumentDetail({ id: 'copy' }));
  });

  it('needs a title', async () => {
    const view = await render();
    await view.type('   ');

    expect(view.find<HTMLButtonElement>('duplicate-submit')!.disabled).toBe(true);
    view.find<HTMLButtonElement>('duplicate-submit')!.click();
    await view.settle();
    view.http.expectNone(`${DOCUMENTS_URL}/d1/duplicate`);
  });

  it('can be tried again after a refusal (the interceptor says why), and closes on Escape', async () => {
    const view = await render();

    view.find<HTMLButtonElement>('duplicate-submit')!.click();
    await view.settle();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.closed).not.toHaveBeenCalled();
    view.http
      .expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/d1/duplicate` })
      .flush({ type: 'limit-reached' }, { status: 402, statusText: 'Payment Required' });
    await view.settle();

    expect(view.find<HTMLButtonElement>('duplicate-submit')!.disabled).toBe(false);
    expect(view.created).not.toHaveBeenCalled();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await view.settle();
    expect(view.closed).toHaveBeenCalledTimes(1);
  });
});
