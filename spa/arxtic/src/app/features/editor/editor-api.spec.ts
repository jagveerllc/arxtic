import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { firstValueFrom } from 'rxjs';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { EditorApiService } from './editor-api';

const WS = '/api/workspaces/acme';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  return { api: TestBed.inject(EditorApiService), http: TestBed.inject(HttpTestingController) };
}

describe('EditorApiService', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists, reads, names and restores versions', () => {
    const { api, http } = setup();
    void firstValueFrom(api.versions('d1'));
    http.expectOne({ method: 'GET', url: `${WS}/documents/d1/versions` }).flush([]);

    void firstValueFrom(api.version('d1', 'v1'));
    http.expectOne({ method: 'GET', url: `${WS}/documents/d1/versions/v1` }).flush({});

    void firstValueFrom(api.nameVersion('d1', 'Sent to legal'));
    const name = http.expectOne({ method: 'POST', url: `${WS}/documents/d1/versions` });
    expect(name.request.body).toEqual({ name: 'Sent to legal' });
    name.flush({});

    void firstValueFrom(api.restoreVersion('d1', 'v1'));
    http.expectOne({ method: 'POST', url: `${WS}/documents/d1/versions/v1/restore` }).flush({});
  });

  it('uploads files for the document as multipart', () => {
    const { api, http } = setup();
    void firstValueFrom(api.uploadFile(new File(['x'], 'a.png', { type: 'image/png' }), 'd1'));
    const upload = http.expectOne({ method: 'POST', url: `${WS}/files` });
    const form = upload.request.body as FormData;
    expect((form.get('file') as File).name).toBe('a.png');
    expect(form.get('documentId')).toBe('d1');
    upload.flush({
      id: 'f1',
      url: `${WS}/files/f1`,
      name: 'a.png',
      contentType: 'image/png',
      size: 1,
    });
  });

  it('escapes IDs in URLs', () => {
    const { api, http } = setup();
    void firstValueFrom(api.version('../x', '../y'));
    http.expectOne(`${WS}/documents/..%2Fx/versions/..%2Fy`).flush({});
  });
});
