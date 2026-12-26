import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { firstValueFrom } from 'rxjs';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import {
  EDITOR_DOCUMENT_API,
  WorkspaceEditorDocumentApi,
  sectionFromBadge,
} from './editor-document-api';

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
  return { api: TestBed.inject(EDITOR_DOCUMENT_API), http: TestBed.inject(HttpTestingController) };
}

describe('EDITOR_DOCUMENT_API (members)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('defaults to the workspace routes', () => {
    const { api } = setup();
    expect(api).toBeInstanceOf(WorkspaceEditorDocumentApi);
    expect(api.scope).toBe('workspace');
    expect(api.routesBase()).toBe(WS);
  });

  it('reads the document and asks for a collab token (C17); quiet when asked', async () => {
    const { api, http } = setup();
    void firstValueFrom(api.document('d1'));
    http.expectOne({ method: 'GET', url: `${WS}/documents/d1` }).flush({});
    void firstValueFrom(api.document('d1', { quiet: true }));
    const quietDocument = http.expectOne({ method: 'GET', url: `${WS}/documents/d1` });
    expect(quietDocument.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    quietDocument.flush({});

    const token = firstValueFrom(api.collabToken('d1'));
    const loud = http.expectOne({ method: 'POST', url: `${WS}/documents/d1/collab-token` });
    expect(loud.request.context.get(SKIP_ERROR_TOAST)).toBe(false);
    loud.flush({
      token: 't',
      url: '/collab',
      documentName: 'view:d1',
      expiresAt: '2026-11-01T12:15:00Z',
    });
    expect((await token).documentName).toBe('view:d1');

    void firstValueFrom(api.collabToken('d1', { quiet: true }));
    const quiet = http.expectOne({ method: 'POST', url: `${WS}/documents/d1/collab-token` });
    expect(quiet.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    quiet.flush({});
  });

  it('lists sections and suggestions for the document', () => {
    const { api, http } = setup();
    void firstValueFrom(api.sections('d1', { quiet: true }));
    const sections = http.expectOne(`${WS}/documents/d1/sections`);
    expect(sections.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    sections.flush([]);

    void firstValueFrom(api.suggestions('d1', 'Pending'));
    const suggestions = http.expectOne((r) => r.url === `${WS}/documents/d1/suggestions`);
    expect(suggestions.request.params.get('status')).toBe('Pending');
    suggestions.flush([]);
  });

  it('signs image URLs and reads blobs quietly: images fail in place (C22)', async () => {
    const { api, http } = setup();
    const signed = firstValueFrom(api.signFiles('d1', ['f1', 'f2']));
    const sign = http.expectOne({ method: 'POST', url: `${WS}/files/sign` });
    expect(sign.request.body).toEqual({ fileIds: ['f1', 'f2'] });
    expect(sign.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    sign.flush({ urls: { f1: '/api/files/f1?exp=1&sig=a' } });
    expect((await signed).urls['f1']).toBe('/api/files/f1?exp=1&sig=a');
  });

  it('downloads the server export', () => {
    const { api, http } = setup();
    void firstValueFrom(api.exportFile('d1', 'html'));
    const request = http.expectOne((r) => r.url === `${WS}/documents/d1/export`);
    expect(request.request.params.get('format')).toBe('html');
    expect(request.request.responseType).toBe('blob');
    request.flush(new Blob(['<p>x</p>']));

    void firstValueFrom(api.exportFile('d1', 'docx'));
    const docx = http.expectOne(
      (r) => r.url === `${WS}/documents/d1/export` && r.params.get('format') === 'docx'
    );
    expect(docx.request.responseType).toBe('blob');
    docx.flush(new Blob(['PK']));
  });

  it('escapes IDs in URLs', () => {
    const { api, http } = setup();
    void firstValueFrom(api.collabToken('../x'));
    http.expectOne(`${WS}/documents/..%2Fx/collab-token`).flush({});
  });
});

describe('sectionFromBadge', () => {
  it("gives a guest a section's state and how fresh it is, not which sources it reads", () => {
    const section = sectionFromBadge(
      {
        id: 's1',
        title: 'Pricing',
        mode: 'KeepCurrent',
        state: 'Stale',
        lastChangedAt: '2026-11-01T00:00:00Z',
        sources: 1,
        checkedAt: '2026-11-02T00:00:00Z',
      },
      'd1'
    );
    expect(section).toMatchObject({
      id: 's1',
      documentId: 'd1',
      title: 'Pricing',
      state: 'Stale',
      status: 'Active',
    });
    expect(section.instruction).toBe('');
    expect(section.inputs).toEqual([{ kind: 'Source', name: '', enabled: true }]);
    expect(section.checkedAt).toBe('2026-11-02T00:00:00Z');
    expect(section.pendingSuggestionIds).toEqual([]);
  });
});
