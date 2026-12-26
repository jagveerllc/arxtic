import { Injectable, InjectionToken, inject } from '@angular/core';
import { environment } from '../../../environments/environment';
import type { PublicPageView } from '@/api/sharing';

/** How the public page reaches the API; tests replace it. */
export const PUBLIC_FETCH = new InjectionToken<typeof fetch>('PUBLIC_FETCH', {
  providedIn: 'root',
  factory: () => (input, init) => globalThis.fetch(input, init),
});

export type PublicPageResult =
  | { status: 'ok'; view: PublicPageView; etag: string | null }
  | { status: 'unchanged' }
  | { status: 'missing' }
  | { status: 'busy'; retryAfter: number | null }
  | { status: 'failed' };

/**
 * `GET /api/public/{token}` (CONTRACTS C21) with `fetch`, not HttpClient: a public page is anonymous, so it sends no
 * credentials, no bearer token and no referrer, and none of the app's interceptors (sign-in, retries, toasts) apply.
 * `If-None-Match` makes an unchanged poll a 304.
 */
@Injectable({ providedIn: 'root' })
export class PublicPageClient {
  private readonly fetch = inject(PUBLIC_FETCH);

  async get(token: string, etag: string | null): Promise<PublicPageResult> {
    let response: Response;
    try {
      response = await this.fetch(`${environment.apiUrl}/public/${encodeURIComponent(token)}`, {
        method: 'GET',
        headers: { Accept: 'application/json', ...(etag ? { 'If-None-Match': etag } : {}) },
        credentials: 'omit',
        referrerPolicy: 'no-referrer',
        cache: 'no-cache',
      });
    } catch {
      return { status: 'failed' };
    }
    if (response.status === 304) return { status: 'unchanged' };
    if (response.status === 404) return { status: 'missing' };
    if (response.status === 429) {
      const seconds = Number.parseInt(response.headers.get('Retry-After') ?? '', 10);
      return {
        status: 'busy',
        retryAfter: Number.isFinite(seconds) && seconds > 0 ? seconds : null,
      };
    }
    if (!response.ok) return { status: 'failed' };
    try {
      const view = (await response.json()) as PublicPageView;
      if (!view || typeof view !== 'object' || typeof view.title !== 'string')
        return { status: 'failed' };
      return { status: 'ok', view, etag: response.headers.get('ETag') };
    } catch {
      return { status: 'failed' };
    }
  }
}
