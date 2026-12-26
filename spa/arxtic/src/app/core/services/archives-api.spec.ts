import { TestBed } from '@angular/core/testing';
import { HttpEventType, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { ArchivesApiService } from './archives-api';

const BASE = '/api/workspaces/acme';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  return { api: TestBed.inject(ArchivesApiService), http: TestBed.inject(HttpTestingController) };
}

describe('ArchivesApiService (C48)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('starts a project export and a workspace export in the current workspace', () => {
    const { api, http } = setup();

    api.exportProject('p/1').subscribe();
    api.exportWorkspace().subscribe();

    expect(
      http.expectOne({ method: 'POST', url: `${BASE}/projects/p%2F1/export` }).request.body
    ).toBeNull();
    http.expectOne({ method: 'POST', url: `${BASE}/export` }).flush({});
  });

  it('uploads a zip as the form field file, with upload progress', () => {
    const { api, http } = setup();
    const file = new File(['PK'], 'notes.zip', { type: 'application/zip' });
    const types: HttpEventType[] = [];

    api.importZip('p1', file).subscribe((event) => types.push(event.type));

    const request = http.expectOne({ method: 'POST', url: `${BASE}/projects/p1/import` });
    expect(request.request.reportProgress).toBe(true);
    const form = request.request.body as FormData;
    expect((form.get('file') as File).name).toBe('notes.zip');
    request.flush({ id: 'a1' });
    expect(types).toContain(HttpEventType.Response);
  });

  it('lists and reads quietly, and deletes', () => {
    const { api, http } = setup();

    api.list().subscribe();
    api.get('a1').subscribe();
    api.delete('a1').subscribe();

    expect(http.expectOne(`${BASE}/archives`).request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    expect(
      http
        .expectOne({ method: 'GET', url: `${BASE}/archives/a1` })
        .request.context.get(SKIP_ERROR_TOAST)
    ).toBe(true);
    expect(
      http
        .expectOne({ method: 'DELETE', url: `${BASE}/archives/a1` })
        .request.context.get(SKIP_ERROR_TOAST)
    ).toBe(false);
  });
});
