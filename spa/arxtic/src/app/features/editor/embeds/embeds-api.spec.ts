import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { firstValueFrom } from 'rxjs';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { EmbedsApi } from './embeds-api';
import { HOST, SECTION, embedUrl, testEmbedView } from './testing';

describe('EmbedsApi', () => {
  let api: EmbedsApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(EmbedsApi);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const poll = (etag: string | null = null) =>
    firstValueFrom(api.get('/api/workspaces/acme', HOST, SECTION, etag));

  it('asks quietly, with If-None-Match when it has a copy, and reads the view and its ETag', async () => {
    const answer = poll('"r1.abc"');
    const request = http.expectOne(embedUrl());
    expect(request.request.headers.get('If-None-Match')).toBe('"r1.abc"');
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush(testEmbedView(), { headers: { ETag: '"r2.abc"' } });
    expect(await answer).toEqual({ status: 'ok', view: testEmbedView(), etag: '"r2.abc"' });
  });

  it('maps 304, 404, 429 with Retry-After, and anything else', async () => {
    const unchanged = poll('"r1"');
    http.expectOne(embedUrl()).flush(null, { status: 304, statusText: 'Not Modified' });
    expect(await unchanged).toEqual({ status: 'unchanged' });

    const missing = poll();
    http
      .expectOne(embedUrl())
      .flush({ type: 'not-found' }, { status: 404, statusText: 'Not Found' });
    expect(await missing).toEqual({ status: 'missing' });

    const busy = poll();
    http
      .expectOne(embedUrl())
      .flush(
        { type: 'rate-limited' },
        { status: 429, statusText: 'Too Many', headers: { 'Retry-After': '12' } }
      );
    expect(await busy).toEqual({ status: 'busy', retryAfter: 12 });

    const failed = poll();
    http.expectOne(embedUrl()).flush(null, { status: 502, statusText: 'Bad Gateway' });
    expect(await failed).toEqual({ status: 'failed' });
  });

  it('searches the picker with q and exclude, cut to 200 characters', async () => {
    const list = firstValueFrom(
      api.sections('/api/workspaces/acme', `  ${'x'.repeat(250)} `, HOST)
    );
    const request = http.expectOne((r) => r.url === '/api/workspaces/acme/sections');
    expect(request.request.params.get('q')).toHaveLength(200);
    expect(request.request.params.get('exclude')).toBe(HOST);
    request.flush([]);
    expect(await list).toEqual([]);

    const hosts = firstValueFrom(api.embeddedIn('/api/workspaces/acme', SECTION));
    const embedded = http.expectOne(`/api/workspaces/acme/sections/${SECTION}/embedded-in`);
    expect(embedded.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    embedded.flush({ documents: [{ id: 'd2', title: 'Board memo' }] });
    expect(await hosts).toEqual({ documents: [{ id: 'd2', title: 'Board memo' }] });
  });
});
