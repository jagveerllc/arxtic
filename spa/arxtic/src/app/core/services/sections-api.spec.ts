import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { firstValueFrom } from 'rxjs';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { SectionsApiService } from './sections-api';

const WS = '/api/workspaces/a%20b';

describe('SectionsApiService', () => {
  let api: SectionsApiService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideTestWorkspaces([testWorkspace({ slug: 'a b' })]),
      ],
    });
    api = TestBed.inject(SectionsApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('reads and changes sections under the workspace (C12)', () => {
    void firstValueFrom(api.list('d/1'));
    const list = http.expectOne(`${WS}/documents/d%2F1/sections`);
    expect(list.request.context.get(SKIP_ERROR_TOAST)).toBe(false);
    list.flush([]);

    void firstValueFrom(api.list('d1', { quiet: true }));
    expect(
      http.expectOne(`${WS}/documents/d1/sections`).request.context.get(SKIP_ERROR_TOAST)
    ).toBe(true);

    void firstValueFrom(
      api.create('d1', { title: 'Pricing', placement: { clientInserted: true } })
    );
    const create = http.expectOne({ method: 'POST', url: `${WS}/documents/d1/sections` });
    expect(create.request.body).toEqual({ title: 'Pricing', placement: { clientInserted: true } });

    void firstValueFrom(api.update('s1', { status: 'Paused' }));
    expect(http.expectOne({ method: 'PUT', url: `${WS}/sections/s1` }).request.body).toEqual({
      status: 'Paused',
    });

    void firstValueFrom(api.remove('s1'));
    http.expectOne({ method: 'DELETE', url: `${WS}/sections/s1` });

    void firstValueFrom(api.run('s1'));
    http.expectOne({ method: 'POST', url: `${WS}/sections/s1/run` });

    void firstValueFrom(api.keep('s1'));
    http.expectOne({ method: 'POST', url: `${WS}/sections/s1/keep` });
  });

  it('lists and resolves suggestions', () => {
    void firstValueFrom(api.suggestions('d1'));
    expect(
      http.expectOne((r) => r.url === `${WS}/documents/d1/suggestions`).request.params.get('status')
    ).toBe('Pending');

    void firstValueFrom(api.accept('g1'));
    expect(
      http.expectOne({ method: 'POST', url: `${WS}/suggestions/g1/accept` }).request.body
    ).toEqual({});
    void firstValueFrom(api.reject('g1', ['b1']));
    expect(
      http.expectOne({ method: 'POST', url: `${WS}/suggestions/g1/reject` }).request.body
    ).toEqual({ blocks: ['b1'] });
    void firstValueFrom(api.acceptAll('s1'));
    http.expectOne({ method: 'POST', url: `${WS}/sections/s1/suggestions/accept-all` });
  });

  it('reads needs-review and templates', () => {
    void firstValueFrom(api.needsReview());
    http.expectOne(`${WS}/needs-review`);
    void firstValueFrom(api.templates());
    http.expectOne(`${WS}/templates`);
  });
});
