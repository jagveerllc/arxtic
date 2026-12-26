import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { Subject } from 'rxjs';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import type { JobUpdate } from '@/api/sections';
import { JobStreams } from '@/core/services/job-streams';
import { isZipFile } from '@/api/archives';
import { ArchiveProgressComponent } from './archive-progress';
import { ArchiveHistoryComponent } from './archive-history';
import { ExportArchiveDialogComponent } from './export-archive-dialog';
import { ImportArchiveDialogComponent } from './import-archive-dialog';
import { testArchive } from './testing';

const BASE = '/api/workspaces/acme';

function configure() {
  const stream = new Subject<{ event: string; data: Partial<JobUpdate['data']> }>();
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
      provideSettings(),
      provideTestWorkspaces(),
      { provide: JobStreams, useValue: { follow: () => stream } },
    ],
  });
  return { stream, http: TestBed.inject(HttpTestingController) };
}

async function settle(fixture: { detectChanges(): void; whenStable(): Promise<unknown> }) {
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
}

const find = <T extends Element = HTMLElement>(root: HTMLElement, id: string) =>
  root.querySelector<T>(`[data-testid="${id}"]`);

describe('archive helpers', () => {
  it('knows a zip by its name or type', () => {
    expect(isZipFile(new File([''], 'Export-1234.ZIP'))).toBe(true);
    expect(isZipFile(new File([''], 'download', { type: 'application/x-zip-compressed' }))).toBe(
      true
    );
    expect(isZipFile(new File([''], 'notes.md', { type: 'text/markdown' }))).toBe(false);
  });
});

describe('ArchiveProgressComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("follows the job's progress, then shows the download once the stream ends", async () => {
    const { stream, http } = configure();
    const fixture = TestBed.createComponent(ArchiveProgressComponent);
    fixture.componentRef.setInput('archive', testArchive());
    const finished = vi.fn();
    fixture.componentInstance.finished.subscribe(finished);
    await settle(fixture);
    const element = fixture.nativeElement as HTMLElement;
    expect(element.textContent).toContain('Waiting to start');

    stream.next({ event: 'running', data: { progress: { done: 2, total: 5 } } });
    await settle(fixture);
    const bar = element.querySelector('[role="progressbar"]')!;
    expect(bar.getAttribute('aria-valuenow')).toBe('2');
    expect(bar.getAttribute('aria-valuemax')).toBe('5');
    expect(element.textContent).toContain('2 of 5 documents');

    stream.next({ event: 'succeeded', data: {} });
    stream.complete();
    http.expectOne(`${BASE}/archives/archive-1`).flush(
      testArchive({
        status: 'Succeeded',
        downloadUrl: '/api/archives/archive-1/download?exp=1&sig=s',
        report: {
          documents: 5,
          files: 1,
          liveSections: 0,
          sources: 0,
          skippedCount: 0,
          created: [],
          skipped: [],
        },
      })
    );
    await settle(fixture);

    expect(find(element, 'archive-done')!.textContent).toContain('Ready: 5 documents, 1 file.');
    const download = find<HTMLAnchorElement>(element, 'archive-download')!;
    expect(download.getAttribute('href')).toBe('/api/archives/archive-1/download?exp=1&sig=s');
    expect(download.getAttribute('download')).toBe('Handbook.zip');
    expect(finished).toHaveBeenCalledTimes(1);
  });

  it("lists an import's new documents and what it left out", async () => {
    configure();
    const fixture = TestBed.createComponent(ArchiveProgressComponent);
    fixture.componentRef.setInput(
      'archive',
      testArchive({
        kind: 'Import',
        status: 'Succeeded',
        fileName: 'Notion.zip',
        report: {
          documents: 1,
          files: 2,
          liveSections: 1,
          sources: 0,
          skippedCount: 1,
          created: [{ path: 'Notes/Plan.md', documentId: 'doc-1', title: 'Plan' }],
          skipped: [
            { path: 'Notes/table.csv', reason: 'Only Markdown and HTML files become documents.' },
          ],
        },
      })
    );
    await settle(fixture);
    const element = fixture.nativeElement as HTMLElement;

    expect(find(element, 'archive-done')!.textContent).toContain(
      'Imported 1 document, 2 images, 1 live section.'
    );
    expect(find(element, 'archive-created')!.querySelector('a')!.getAttribute('href')).toBe(
      '/w/acme/d/doc-1'
    );
    const skipped = find(element, 'archive-skipped')!;
    expect(skipped.textContent).toContain('1 item left out');
    expect(skipped.textContent).toContain('Notes/table.csv');
    expect(find(element, 'archive-download')).toBeNull();
  });

  it('says why a job failed', async () => {
    configure();
    const fixture = TestBed.createComponent(ArchiveProgressComponent);
    fixture.componentRef.setInput(
      'archive',
      testArchive({ kind: 'Import', status: 'Failed', error: 'The zip is damaged.' })
    );
    await settle(fixture);

    expect(find(fixture.nativeElement, 'archive-failed')!.textContent).toContain(
      'The import failed: The zip is damaged.'
    );
  });
});

describe('ExportArchiveDialogComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('starts a project export when it opens', async () => {
    const { http } = configure();
    const fixture = TestBed.createComponent(ExportArchiveDialogComponent);
    fixture.componentRef.setInput('projectId', 'project-1');
    fixture.componentRef.setInput('name', 'Handbook');
    await settle(fixture);

    http
      .expectOne({ method: 'POST', url: `${BASE}/projects/project-1/export` })
      .flush(testArchive());
    await settle(fixture);

    expect(fixture.nativeElement.textContent).toContain('Export project');
    expect(fixture.nativeElement.querySelector('app-archive-progress')).not.toBeNull();
  });

  it('exports the workspace without a project', async () => {
    const { http } = configure();
    const fixture = TestBed.createComponent(ExportArchiveDialogComponent);
    await settle(fixture);

    http
      .expectOne({ method: 'POST', url: `${BASE}/export` })
      .flush('busy', { status: 429, statusText: 'Too Many Requests' });
    await settle(fixture);

    expect(fixture.nativeElement.textContent).toContain('Export workspace');
    expect(fixture.nativeElement.textContent).toContain("couldn't start");
  });
});

describe('ImportArchiveDialogComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  async function render(initialFile: File | null = null) {
    const env = configure();
    const fixture = TestBed.createComponent(ImportArchiveDialogComponent);
    fixture.componentRef.setInput('projectId', 'project-1');
    fixture.componentRef.setInput('projectName', 'Handbook');
    fixture.componentRef.setInput('initialFile', initialFile);
    await settle(fixture);
    return { ...env, fixture, element: fixture.nativeElement as HTMLElement };
  }

  it('refuses a file that is not a zip', async () => {
    const { fixture, element } = await render();
    const input = find<HTMLInputElement>(element, 'archive-file')!;
    Object.defineProperty(input, 'files', {
      value: [new File(['# Hi'], 'notes.md')],
      configurable: true,
    });
    input.dispatchEvent(new Event('change'));
    await settle(fixture);

    expect(element.textContent).toContain('Choose a .zip file.');
    expect(find<HTMLButtonElement>(element, 'archive-upload')!.disabled).toBe(true);
  });

  it('uploads the zip it was handed, then follows the import and reports new documents', async () => {
    const { fixture, element, http, stream } = await render(
      new File(['PK'], 'Notion.zip', { type: 'application/zip' })
    );
    const imported = vi.fn();
    fixture.componentInstance.imported.subscribe(imported);
    expect(find(element, 'archive-chosen')!.textContent).toContain('Notion.zip');

    find<HTMLButtonElement>(element, 'archive-upload')!.click();
    await settle(fixture);
    const request = http.expectOne({ method: 'POST', url: `${BASE}/projects/project-1/import` });
    expect(((request.request.body as FormData).get('file') as File).name).toBe('Notion.zip');
    request.event({ type: 1, loaded: 1, total: 2 });
    await settle(fixture);
    expect(element.textContent).toContain('Uploading… 50%');

    request.flush(testArchive({ kind: 'Import', fileName: 'Notion.zip' }));
    await settle(fixture);
    expect(element.querySelector('app-archive-progress')).not.toBeNull();

    stream.complete();
    http.expectOne(`${BASE}/archives/archive-1`).flush(
      testArchive({
        kind: 'Import',
        status: 'Succeeded',
        report: {
          documents: 2,
          files: 0,
          liveSections: 0,
          sources: 0,
          skippedCount: 0,
          created: [],
          skipped: [],
        },
      })
    );
    await settle(fixture);
    expect(imported).toHaveBeenCalledTimes(1);
  });
});

describe('ArchiveHistoryComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("lists this project's exports and imports, and removes one", async () => {
    const { http } = configure();
    const fixture = TestBed.createComponent(ArchiveHistoryComponent);
    fixture.componentRef.setInput('projectId', 'project-1');
    await settle(fixture);

    http.expectOne(`${BASE}/archives`).flush([
      testArchive({
        status: 'Succeeded',
        downloadUrl: '/api/archives/archive-1/download?exp=1&sig=s',
        report: {
          documents: 3,
          files: 0,
          liveSections: 0,
          sources: 0,
          skippedCount: 0,
          created: [],
          skipped: [],
        },
      }),
      testArchive({ id: 'archive-2', projectId: 'project-2', fileName: 'Other.zip' }),
      testArchive({ id: 'archive-3', scope: 'Workspace', projectId: null, fileName: 'Acme.zip' }),
    ]);
    await settle(fixture);
    const element = fixture.nativeElement as HTMLElement;

    const rows = element.querySelectorAll('[data-testid="archive-history"] > li');
    expect(rows.length).toBe(1);
    expect(rows[0].textContent).toContain('Handbook.zip');
    expect(find(element, 'archive-status')!.textContent).toContain('3 documents');

    find<HTMLButtonElement>(element, 'archive-remove')!.click();
    http.expectOne({ method: 'DELETE', url: `${BASE}/archives/archive-1` }).flush(null);
    await settle(fixture);
    expect(find(element, 'archive-history-empty')).not.toBeNull();
  });

  it('shows the workspace exports in the workspace scope', async () => {
    const { http } = configure();
    const fixture = TestBed.createComponent(ArchiveHistoryComponent);
    fixture.componentRef.setInput('scope', 'Workspace');
    await settle(fixture);

    http.expectOne(`${BASE}/archives`).flush([
      testArchive(),
      testArchive({
        id: 'archive-3',
        scope: 'Workspace',
        projectId: null,
        fileName: 'Acme.zip',
        status: 'Running',
        itemsDone: 1,
        itemsTotal: 4,
      }),
    ]);
    await settle(fixture);
    const element = fixture.nativeElement as HTMLElement;

    expect(element.querySelectorAll('[data-testid="archive-history"] > li').length).toBe(1);
    expect(find(element, 'archive-status')!.textContent).toContain('Running: 1 of 4');
    expect(find(element, 'archive-remove')).toBeNull();
  });
});
