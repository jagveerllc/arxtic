import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testDocumentDetail } from './testing';
import { ToastService } from '@jagveerllc/platform/ui';
import { CreateDocumentDialogComponent } from './create-document-dialog';

const DOCUMENTS_URL = '/api/workspaces/acme/documents';

/** What the dialog uses of a File (jsdom's has no `text()`). */
function fakeFile(name: string, content: string) {
  return { name, size: content.length, text: vi.fn(() => Promise.resolve(content)) };
}

async function render() {
  TestBed.configureTestingModule({
    imports: [CreateDocumentDialogComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const fixture = TestBed.createComponent(CreateDocumentDialogComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.componentRef.setInput('markdown', true);
  fixture.detectChanges();
  await fixture.whenStable();
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const find = <T extends Element = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`);
  return {
    fixture,
    component: fixture.componentInstance,
    element,
    http: TestBed.inject(HttpTestingController),
    settle,
    find,
    type: async (id: string, value: string) => {
      const field = find<HTMLInputElement | HTMLTextAreaElement>(id)!;
      field.value = value;
      field.dispatchEvent(new Event('input'));
      await settle();
    },
    chooseFile: async (file: Pick<File, 'name' | 'size' | 'text'>) => {
      const input = find<HTMLInputElement>('document-file')!;
      Object.defineProperty(input, 'files', { value: [file], configurable: true });
      input.dispatchEvent(new Event('change'));
      await settle();
      // File.text() resolves outside Angular.
      await new Promise((resolve) => setTimeout(resolve));
      await settle();
    },
  };
}

describe('CreateDocumentDialogComponent importing Markdown', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('needs some Markdown before it can import', async () => {
    const view = await render();

    expect(view.find<HTMLButtonElement>('create-document-submit')!.disabled).toBe(true);
    await view.type('document-markdown', '   ');
    expect(view.find<HTMLButtonElement>('create-document-submit')!.disabled).toBe(true);
  });

  it('imports pasted Markdown, titled after its first heading', async () => {
    const view = await render();
    const created = vi.fn();
    view.component.created.subscribe(created);

    await view.type('document-markdown', 'Intro\n\n# Release notes\n\n- Faster sync');
    expect(view.find<HTMLInputElement>('document-title-input')!.value).toBe('Release notes');
    view.find<HTMLButtonElement>('create-document-submit')!.click();
    await view.settle();

    const request = view.http.expectOne({ method: 'POST', url: DOCUMENTS_URL });
    expect(request.request.body).toEqual({
      projectId: 'project-1',
      title: 'Release notes',
      content: { markdown: 'Intro\n\n# Release notes\n\n- Faster sync' },
    });
    request.flush(testDocumentDetail({ id: 'd1' }));
    expect(created).toHaveBeenCalledWith(expect.objectContaining({ id: 'd1' }));
  });

  it('reads a chosen file, titled after its name when it has no heading', async () => {
    const view = await render();

    await view.chooseFile(fakeFile('meeting-notes.md', 'Just text'));

    expect(view.find<HTMLTextAreaElement>('document-markdown')!.value).toBe('Just text');
    expect(view.find<HTMLInputElement>('document-title-input')!.value).toBe('meeting-notes');
  });

  it('keeps a title the user typed', async () => {
    const view = await render();

    await view.type('document-title-input', 'My title');
    await view.type('document-markdown', '# Another');

    expect(view.find<HTMLInputElement>('document-title-input')!.value).toBe('My title');
  });

  it('refuses Markdown over the limit before sending it', async () => {
    const view = await render();

    view.component.onText('x'.repeat(1_000_001));
    await view.settle();

    expect(view.find('document-error')!.textContent).toContain('more than 1,000,000 characters');
    expect(view.find<HTMLButtonElement>('create-document-submit')!.disabled).toBe(true);
    view.component.submit();
    view.http.expectNone(DOCUMENTS_URL);
  });

  it('refuses a file too large to be within the limit without reading it', async () => {
    const view = await render();
    const file = { ...fakeFile('huge.md', 'x'), size: 5_000_000 };

    await view.chooseFile(file);

    expect(file.text).not.toHaveBeenCalled();
    expect(view.find('document-error')!.textContent).toContain('too large');
    expect(view.find<HTMLButtonElement>('create-document-submit')!.disabled).toBe(true);
  });
});

describe('CreateDocumentDialogComponent importing a Word file', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  /** A real File (the form sends it), whose text is never read. */
  const word = (name = 'Quarterly plan.docx') =>
    Object.assign(
      new File(['PK'], name, {
        type: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
      }),
      {
        text: vi.fn(),
      }
    );

  it('sends a Word file whole to the import route, without reading it, and says what it left out', async () => {
    const view = await render();
    const created = vi.fn();
    view.component.created.subscribe(created);
    const warning = vi.spyOn(TestBed.inject(ToastService), 'warning');
    const file = word();

    await view.chooseFile(file);

    expect(file.text).not.toHaveBeenCalled();
    expect(view.find('document-word-file')!.textContent).toContain('Quarterly plan.docx');
    expect(view.find('document-markdown')).toBeNull();
    expect(view.find('document-title-input')).toBeNull();
    expect(view.find<HTMLButtonElement>('create-document-submit')!.disabled).toBe(false);

    view.find<HTMLButtonElement>('create-document-submit')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/import` });
    const form = request.request.body as FormData;
    expect(form.get('projectId')).toBe('project-1');
    expect((form.get('file') as File).name).toBe('Quarterly plan.docx');
    request.flush({
      ...testDocumentDetail({ id: 'd2', title: 'Quarterly plan' }),
      warnings: ['An image in EMF was left out.'],
    });

    expect(warning).toHaveBeenCalledWith(
      'Word document imported. An image in EMF was left out.',
      8000
    );
    expect(created).toHaveBeenCalledWith(expect.objectContaining({ id: 'd2' }));
  });

  it('says so plainly when nothing was left out, and goes back to Markdown when another file is chosen', async () => {
    const view = await render();
    const success = vi.spyOn(TestBed.inject(ToastService), 'success');

    await view.chooseFile(word());
    view.find<HTMLButtonElement>('create-document-submit')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${DOCUMENTS_URL}/import` })
      .flush({ ...testDocumentDetail({ id: 'd3' }), warnings: [] });
    expect(success).toHaveBeenCalledWith('Word document imported.');

    await view.chooseFile(fakeFile('notes.md', '# Notes'));
    expect(view.find('document-word-file')).toBeNull();
    expect(view.find<HTMLTextAreaElement>('document-markdown')!.value).toBe('# Notes');
  });

  it('accepts Word files in its picker', async () => {
    const view = await render();
    expect(view.find<HTMLInputElement>('document-file')!.accept).toContain('.docx');
    expect(view.find<HTMLInputElement>('document-file')!.accept).not.toContain('.zip');
  });

  it('hands a zip to the zip import when it offers one (C48.2)', async () => {
    const view = await render();
    view.fixture.componentRef.setInput('zip', true);
    await view.settle();
    const chosen = vi.fn();
    view.component.zipChosen.subscribe(chosen);
    expect(view.find<HTMLInputElement>('document-file')!.accept).toContain('.zip');

    const zip = { name: 'Notion export.zip', size: 10, type: 'application/zip', text: vi.fn() };
    await view.chooseFile(zip);

    expect(chosen).toHaveBeenCalledWith(zip);
    expect(zip.text).not.toHaveBeenCalled();
  });
});
