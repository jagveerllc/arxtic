import { TestBed } from '@angular/core/testing';
import { HttpErrorResponse } from '@angular/common/http';
import { Subject, type Observable } from 'rxjs';
import {
  EDITOR_DOCUMENT_API,
  type EditorDocumentApi,
  type SignedFileUrls,
} from '../editor-document-api';
import { ImageCache, MAX_SIGN_IDS, SIGNED_URL_MARGIN_MS, expiryOf } from './image-cache';

/** A file ID (C22: a GUID) for a number. */
const id = (n: number) => `00000000-0000-4000-8000-${n.toString(16).padStart(12, '0')}`;
const NOW = 1_800_000_000_000;
const signed = (fileId: string, expiresInSeconds = 900) =>
  `/api/files/${fileId}?exp=${NOW / 1000 + expiresInSeconds}&sig=s`;

/** The sign route answers through a subject per call, so a test decides when (and whether) each one comes back. */
class FakeApi implements Partial<EditorDocumentApi> {
  readonly scope = 'workspace' as const;
  readonly signs: { documentId: string; ids: string[]; answer: Subject<SignedFileUrls> }[] = [];
  signFiles(documentId: string, ids: string[]): Observable<SignedFileUrls> {
    const answer = new Subject<SignedFileUrls>();
    this.signs.push({ documentId, ids, answer });
    return answer;
  }

  /** Answers sign request `index` with a URL for each of its IDs (or the ones given). */
  answer(index: number, urls?: Record<string, string>): void {
    const sign = this.signs[index]!;
    sign.answer.next({ urls: urls ?? Object.fromEntries(sign.ids.map((i) => [i, signed(i)])) });
    sign.answer.complete();
  }

  fail(index: number, status: number): void {
    this.signs[index]!.answer.error(new HttpErrorResponse({ status }));
  }
}

function setup() {
  const api = new FakeApi();
  TestBed.configureTestingModule({
    providers: [ImageCache, { provide: EDITOR_DOCUMENT_API, useValue: api }],
  });
  const cache = TestBed.inject(ImageCache);
  cache.now = () => NOW;
  cache.attach('d1');
  return { api, cache };
}

/** Lets the queued sign request go out (it waits for the rest of the task's images). */
const tick = () => new Promise<void>((resolve) => setTimeout(resolve, 0));

describe('ImageCache', () => {
  it(`signs the images asked for in one task together, ${MAX_SIGN_IDS} IDs a request`, async () => {
    const { api, cache } = setup();
    const ids = Array.from({ length: MAX_SIGN_IDS + 50 }, (_, i) => id(i + 1));
    const urls = ids.map((i) => cache.url(i));
    // The same image twice in one render: one ID in the request, both get the URL.
    const again = cache.url(ids[0]!);
    await tick();

    expect(api.signs.map((s) => s.ids.length)).toEqual([MAX_SIGN_IDS, 50]);
    expect(api.signs.every((s) => s.documentId === 'd1')).toBe(true);
    api.answer(0);
    api.answer(1);
    expect(await Promise.all(urls)).toEqual(ids.map((i) => signed(i)));
    expect(await again).toBe(signed(ids[0]!));
  });

  it('reuses a signed URL until a minute before it expires', async () => {
    const { api, cache } = setup();
    const first = cache.url(id(1));
    await tick();
    api.answer(0, { [id(1)]: signed(id(1), 120) });
    expect(await first).toBe(signed(id(1), 120));

    cache.now = () => NOW + 120_000 - SIGNED_URL_MARGIN_MS - 1;
    expect(await cache.url(id(1))).toBe(signed(id(1), 120));
    expect(api.signs).toHaveLength(1);

    cache.now = () => NOW + 120_000 - SIGNED_URL_MARGIN_MS;
    void cache.url(id(1));
    await tick();
    expect(api.signs).toHaveLength(2);
  });

  it('tries an image again after a failed sign, and rejects one the answer leaves out', async () => {
    const { api, cache } = setup();
    const failed = cache.url(id(1));
    await tick();
    api.fail(0, 500);
    await expect(failed).rejects.toBeInstanceOf(HttpErrorResponse);

    const left = cache.url(id(1));
    const other = cache.url(id(2));
    await tick();
    expect(api.signs[1]!.ids).toEqual([id(1), id(2)]);
    api.answer(1, { [id(2)]: signed(id(2)) });
    await expect(left).rejects.toThrow('Not signed');
    expect(await other).toBe(signed(id(2)));
  });

  it('drops what it holds for one document when another opens, and ignores a late answer for the first', async () => {
    const { api, cache } = setup();
    const waiting = cache.url(id(1));
    await tick();
    cache.attach('d2');
    api.answer(0);
    await expect(waiting).rejects.toThrow('Closed');

    const fresh = cache.url(id(1));
    await tick();
    expect(api.signs.map((s) => s.documentId)).toEqual(['d1', 'd2']);
    api.answer(1);
    expect(await fresh).toBe(signed(id(1)));
  });

  it('rejects images still waiting to be signed when another document opens', async () => {
    const { cache } = setup();
    const waiting = cache.url(id(1));
    cache.attach('d2');
    await expect(waiting).rejects.toThrow('Closed');
  });

  it('refuses a malformed file ID without asking', async () => {
    const { api, cache } = setup();
    await expect(cache.url('../../etc/passwd')).rejects.toThrow('Not a file ID');
    await expect(cache.refresh('not-a-guid')).rejects.toThrow('Not a file ID');
    await tick();
    expect(api.signs).toHaveLength(0);
  });

  it('rejects when no document is attached', async () => {
    const api = new FakeApi();
    TestBed.configureTestingModule({
      providers: [ImageCache, { provide: EDITOR_DOCUMENT_API, useValue: api }],
    });
    const cache = TestBed.inject(ImageCache);
    const url = cache.url(id(1));
    await tick();
    await expect(url).rejects.toThrow('No document');
    expect(api.signs).toHaveLength(0);
  });

  it('only shows http(s) URLs from the sign route', async () => {
    const { api, cache } = setup();
    const script = cache.url(id(1));
    const data = cache.url(id(2));
    const absolute = cache.url(id(3));
    await tick();
    api.answer(0, {
      [id(1)]: 'javascript:alert(1)',
      [id(2)]: 'data:image/png;base64,AAAA',
      [id(3)]: 'https://files.example.com/x?exp=1900000000',
    });
    await expect(script).rejects.toThrow('Not signed');
    await expect(data).rejects.toThrow('Not signed');
    expect(await absolute).toBe('https://files.example.com/x?exp=1900000000');
  });
});

describe('expiryOf', () => {
  it("reads the URL's exp, and gives five minutes when it has none or can't be read", () => {
    expect(expiryOf('/api/files/x?exp=1900000000&sig=s', NOW)).toBe(1_900_000_000_000);
    expect(expiryOf('/api/files/x?sig=s', NOW)).toBe(NOW + 5 * 60_000);
    expect(expiryOf('/api/files/x?exp=soon', NOW)).toBe(NOW + 5 * 60_000);
    expect(expiryOf('/api/files/x?exp=-5', NOW)).toBe(NOW + 5 * 60_000);
  });
});
