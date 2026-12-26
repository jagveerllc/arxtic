import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { firstValueFrom } from 'rxjs';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { EDITOR_DOCUMENT_API } from '@/features/editor/editor-document-api';
import type { SharedDocumentDetail } from '@/api/sharing';
import { routes } from '../../app.routes';
import { SharedEditorDocumentApi, documentFromShared } from './shared-editor-document-api';
import { SHARED_DOCUMENT_ROUTES } from './shared.routes';

const DOC = '/api/shared/documents/d1';

const detail: SharedDocumentDetail = {
  id: 'd1',
  title: 'Roadmap',
  brief: 'What ships when',
  workspaceName: 'Globex',
  access: 'Comment',
  createdBy: { id: 'u1', name: 'Ada' },
  lastEditedAt: '2026-11-05T10:00:00Z',
  liveSectionCount: 2,
  isGuest: true,
};

function setup() {
  TestBed.configureTestingModule({
    providers: [provideHttpClient(), provideHttpClientTesting(), SharedEditorDocumentApi],
  });
  return {
    api: TestBed.inject(SharedEditorDocumentApi),
    http: TestBed.inject(HttpTestingController),
  };
}

describe('SharedEditorDocumentApi', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('reads the document through the shared routes, as a document with no workspace around it', async () => {
    const { api, http } = setup();
    expect(api.scope).toBe('shared');
    expect(api.routesBase()).toBe('/api/shared');
    const read = firstValueFrom(api.document('d1', { quiet: true }));
    const request = http.expectOne(DOC);
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush(detail);
    expect(await read).toEqual(documentFromShared(detail));
    expect(await read).toMatchObject({
      projectId: '',
      deletedAt: null,
      templateKey: null,
      access: 'Comment',
      brief: 'What ships when',
    });
  });

  it('gets collab tokens, sections as badges, suggestions, files and exports from the shared routes', async () => {
    const { api, http } = setup();
    void firstValueFrom(api.collabToken('d1'));
    expect(
      http
        .expectOne({ method: 'POST', url: `${DOC}/collab-token` })
        .request.context.get(SKIP_ERROR_TOAST)
    ).toBe(false);

    const sections = firstValueFrom(api.sections('d1'));
    http.expectOne(`${DOC}/sections`).flush([
      {
        id: 's1',
        title: 'Pricing',
        mode: 'KeepCurrent',
        state: 'Stale',
        lastChangedAt: null,
        sources: 2,
        checkedAt: '2026-11-04T10:00:00Z',
      },
    ]);
    const [section] = await sections;
    expect(section).toMatchObject({
      id: 's1',
      documentId: 'd1',
      title: 'Pricing',
      state: 'Stale',
      instruction: '',
      inputs: [
        { kind: 'Source', name: '' },
        { kind: 'Source', name: '' },
      ],
      checkedAt: '2026-11-04T10:00:00Z',
    });

    void firstValueFrom(api.suggestions('d1', 'Pending'));
    expect(http.expectOne((r) => r.url === `${DOC}/suggestions`).request.params.get('status')).toBe(
      'Pending'
    );

    void firstValueFrom(api.startPersonSuggestion('d1'));
    http.expectOne({ method: 'POST', url: `${DOC}/person-suggestion` });
    void firstValueFrom(api.rejectSuggestion('s1', ['b1']));
    const reject = http.expectOne({ method: 'POST', url: '/api/shared/suggestions/s1/reject' });
    expect(reject.request.body).toEqual({ blocks: ['b1'] });

    void firstValueFrom(api.signFiles('d1', ['f1']));
    const sign = http.expectOne({ method: 'POST', url: `${DOC}/files/sign` });
    expect(sign.request.body).toEqual({ fileIds: ['f1'] });
    expect(sign.request.context.get(SKIP_ERROR_TOAST)).toBe(true);

    void firstValueFrom(api.exportFile('d1', 'md'));
    expect(http.expectOne((r) => r.url === `${DOC}/export`).request.params.get('format')).toBe(
      'md'
    );
    void firstValueFrom(api.exportFile('d1', 'docx'));
    expect(http.expectOne((r) => r.url === `${DOC}/export`).request.params.get('format')).toBe(
      'docx'
    );
    // Never a workspace route.
    http.expectNone((r) => r.url.includes('/workspaces/'));
  });
});

describe('the guest shell route', () => {
  it('hosts the editor page with the shared API, in the full layout', async () => {
    const route = routes
      .find((r) => r.path === '')!
      .children!.find((r) => r.path === 'shared/d/:docId')!;
    expect(route.data).toEqual({ layout: 'full' });
    expect(await route.loadChildren!()).toBe(SHARED_DOCUMENT_ROUTES);

    TestBed.configureTestingModule({
      providers: [provideRouter([{ path: 'shared/d/:docId', children: SHARED_DOCUMENT_ROUTES }])],
    });
    const router = TestBed.inject(Router);
    const child = router.config[0]!.children![0]!;
    const provider = child.providers![0] as { provide: unknown; useClass: unknown };
    expect(provider.provide).toBe(EDITOR_DOCUMENT_API);
    expect(provider.useClass).toBe(SharedEditorDocumentApi);
    expect(await child.loadComponent!()).toBe(
      (await import('@/features/editor/editor.page')).EditorPageComponent
    );
  });
});
