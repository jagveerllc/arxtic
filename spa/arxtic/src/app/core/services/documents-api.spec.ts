import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { firstValueFrom } from 'rxjs';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { DocumentsApiService } from './documents-api';

const BASE = '/api/workspaces/acme/documents';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  return { api: TestBed.inject(DocumentsApiService), http: TestBed.inject(HttpTestingController) };
}

describe('DocumentsApiService', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("lists the current workspace's documents with only the filters given", () => {
    const { api, http } = setup();

    void firstValueFrom(api.list());
    http.expectOne((r) => r.url === BASE && r.params.keys().length === 0).flush([]);

    void firstValueFrom(api.list({ projectId: 'p1', q: 'pricing' }));
    const filtered = http.expectOne((r) => r.url === BASE && r.params.get('projectId') === 'p1');
    expect(filtered.request.params.get('q')).toBe('pricing');
    expect(filtered.request.params.has('deleted')).toBe(false);
    filtered.flush([]);

    void firstValueFrom(api.list({ deleted: true }));
    http.expectOne((r) => r.url === BASE && r.params.get('deleted') === 'true').flush([]);
  });

  it('imports a file as a multipart form with its project', () => {
    const { api, http } = setup();
    const file = new File(['PK'], 'Plan.docx', {
      type: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
    });

    void firstValueFrom(api.importFile('p1', file));
    const request = http.expectOne({ method: 'POST', url: `${BASE}/import` });
    const form = request.request.body as FormData;
    expect(form.get('projectId')).toBe('p1');
    expect((form.get('file') as File).name).toBe('Plan.docx');
    request.flush({ id: 'd1', warnings: [] });
  });

  it('creates blank and Markdown documents', () => {
    const { api, http } = setup();

    void firstValueFrom(api.create({ projectId: 'p1', title: 'Untitled' }));
    const blank = http.expectOne({ method: 'POST', url: BASE });
    expect(blank.request.body).toEqual({ projectId: 'p1', title: 'Untitled' });
    blank.flush({});

    void firstValueFrom(
      api.create({ projectId: 'p1', title: 'Notes', content: { markdown: '# Notes' } })
    );
    const markdown = http.expectOne({ method: 'POST', url: BASE });
    expect(markdown.request.body.content).toEqual({ markdown: '# Notes' });
    markdown.flush({});
  });

  it('gets, updates, trashes, restores and deletes for good', () => {
    const { api, http } = setup();

    void firstValueFrom(api.get('d1'));
    http.expectOne({ method: 'GET', url: `${BASE}/d1` }).flush({});

    void firstValueFrom(api.update('d1', { title: 'New' }));
    const put = http.expectOne({ method: 'PUT', url: `${BASE}/d1` });
    expect(put.request.body).toEqual({ title: 'New' });
    put.flush({});

    void firstValueFrom(api.moveToTrash('d1'));
    const trash = http.expectOne({ method: 'DELETE', url: `${BASE}/d1` });
    expect(trash.request.params.has('permanent')).toBe(false);
    trash.flush(null);

    void firstValueFrom(api.restoreFromTrash('d1'));
    http.expectOne({ method: 'POST', url: `${BASE}/d1/restore-from-trash` }).flush({});

    void firstValueFrom(api.deletePermanently('d1'));
    const permanent = http.expectOne((r) => r.method === 'DELETE' && r.url === `${BASE}/d1`);
    expect(permanent.request.params.get('permanent')).toBe('true');
    permanent.flush(null);
  });

  it('escapes document ids in the URL', () => {
    const { api, http } = setup();

    void firstValueFrom(api.get('../projects'));
    http.expectOne(`${BASE}/..%2Fprojects`).flush({});
  });

  it('searches the text with GET search, in a project or everywhere', async () => {
    const { api, http } = setup();
    const hit = {
      documentId: 'd1',
      projectId: 'p1',
      title: 'Pricing brief',
      snippetHtml: '<mark>pricing</mark>',
      updatedAt: '2026-10-01T00:00:00Z',
    };

    const result = firstValueFrom(api.search('pricing', { projectId: 'p1' }));
    const request = http.expectOne((r) => r.url === '/api/workspaces/acme/search');
    expect(request.request.method).toBe('GET');
    expect(request.request.params.get('q')).toBe('pricing');
    expect(request.request.params.get('projectId')).toBe('p1');
    request.flush({ hits: [hit], corrected: null });
    expect(await result).toEqual({ hits: [hit], corrected: null });

    void firstValueFrom(api.search('roadmap'));
    const everywhere = http.expectOne((r) => r.url === '/api/workspaces/acme/search');
    expect(everywhere.request.params.keys()).toEqual(['q']);
    everywhere.flush({ hits: [], corrected: null });

    void firstValueFrom(api.search('roadmap', {}, { related: true }));
    http.expectOne((r) => r.urlWithParams.endsWith('/search?q=roadmap&related=true'));
  });
});
