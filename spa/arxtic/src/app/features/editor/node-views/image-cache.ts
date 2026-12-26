import { Injectable, OnDestroy, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';

const FILE_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** The most file IDs one sign request takes (C22). */
export const MAX_SIGN_IDS = 200;
/** A signed URL is used again only while it has at least this long left. */
export const SIGNED_URL_MARGIN_MS = 60_000;
/** When a signed URL doesn't say when it expires (`exp`), it's treated as good for this long. */
const UNKNOWN_EXPIRY_MS = 5 * 60_000;

interface Entry {
  url: Promise<string>;
  /** When the URL stops working, by this page's clock (Infinity until it is signed). */
  expires: number;
}

interface Waiting {
  resolve: (url: string) => void;
  reject: (error: unknown) => void;
}

/**
 * URLs for the document's images. They come signed from the API (C22, `POST …/files/sign`): an `<img src>` can't
 * send the API's credentials with OIDC, and a signed URL needs none. The images shown together are signed in one
 * request, and a URL is signed again once it is close to expiring, or when it fails to load (`refresh`).
 *
 * Provided by the editor page, which says which document's images these are (`attach`).
 */
@Injectable()
export class ImageCache implements OnDestroy {
  private readonly api = inject(EDITOR_DOCUMENT_API);
  private readonly entries = new Map<string, Entry>();
  private documentId: string | null = null;
  private waiting = new Map<string, Waiting[]>();
  /** A sign request is queued for the images asked for in this task (the node views of one render). */
  private flushQueued = false;
  private generation = 0;

  /** The clock (tests). */
  now: () => number = Date.now;

  /** The images are the document's from now on; anything cached for another document is forgotten. */
  attach(documentId: string): void {
    if (documentId === this.documentId) return;
    this.clear();
    this.documentId = documentId;
  }

  /** The image's URL. Rejects for a malformed file ID, or a file that can't be read or isn't an image. */
  url(fileId: string): Promise<string> {
    if (!FILE_ID.test(fileId)) return Promise.reject(new Error('Not a file ID'));
    const entry = this.entries.get(fileId);
    if (entry && entry.expires - this.now() > SIGNED_URL_MARGIN_MS) return entry.url;
    return this.load(fileId);
  }

  /** The URL failed to load (expired, or the file changed hands): a fresh one. */
  refresh(fileId: string): Promise<string> {
    if (!FILE_ID.test(fileId)) return Promise.reject(new Error('Not a file ID'));
    this.entries.delete(fileId);
    return this.load(fileId);
  }

  /** Forgets every image: another document is opening in the same page. */
  clear(): void {
    this.generation++;
    this.entries.clear();
    const waiting = this.waiting;
    this.waiting = new Map();
    for (const list of waiting.values()) for (const w of list) w.reject(new Error('Closed'));
  }

  ngOnDestroy(): void {
    this.clear();
  }

  private load(fileId: string): Promise<string> {
    const url = this.signed(fileId);
    const entry: Entry = { url, expires: Infinity };
    this.entries.set(fileId, entry);
    // A failed load is tried again the next time the image is shown.
    url.catch(() => {
      if (this.entries.get(fileId) === entry) this.entries.delete(fileId);
    });
    return url;
  }

  /** Queued: the images asked for in the same task (one render of the document) are signed together. */
  private signed(fileId: string): Promise<string> {
    return new Promise<string>((resolve, reject) => {
      const list = this.waiting.get(fileId) ?? [];
      list.push({ resolve, reject });
      this.waiting.set(fileId, list);
      if (!this.flushQueued) {
        this.flushQueued = true;
        queueMicrotask(() => this.flush());
      }
    });
  }

  private flush(): void {
    this.flushQueued = false;
    const waiting = this.waiting;
    this.waiting = new Map();
    const ids = [...waiting.keys()];
    for (let i = 0; i < ids.length; i += MAX_SIGN_IDS) {
      void this.sign(ids.slice(i, i + MAX_SIGN_IDS), waiting);
    }
  }

  private async sign(ids: string[], waiting: Map<string, Waiting[]>): Promise<void> {
    const generation = this.generation;
    const settle = (id: string, result: { url: string } | { error: unknown }) => {
      for (const w of waiting.get(id) ?? []) {
        if ('url' in result) w.resolve(result.url);
        else w.reject(result.error);
      }
    };
    const documentId = this.documentId;
    if (!documentId) {
      for (const id of ids) settle(id, { error: new Error('No document') });
      return;
    }
    // Another document opened meanwhile: these images are no longer shown, and nothing is cached for them.
    const closed = () => {
      for (const id of ids) settle(id, { error: new Error('Closed') });
    };
    let urls: Record<string, string>;
    try {
      urls = (await firstValueFrom(this.api.signFiles(documentId, ids))).urls ?? {};
    } catch (error) {
      if (generation !== this.generation) return closed();
      for (const id of ids) settle(id, { error });
      return;
    }
    if (generation !== this.generation) return closed();
    for (const id of ids) {
      const url = safeUrl(urls[id]);
      if (!url) {
        settle(id, { error: new Error('Not signed') });
        continue;
      }
      const entry = this.entries.get(id);
      if (entry) entry.expires = expiryOf(url, this.now());
      settle(id, { url });
    }
  }
}

/** Only an http(s) URL (relative ones resolve against the page) goes into an `<img src>`. */
function safeUrl(value: unknown): string | null {
  if (typeof value !== 'string' || !value) return null;
  try {
    const url = new URL(value, globalThis.location?.href ?? 'http://localhost/');
    return url.protocol === 'https:' || url.protocol === 'http:' ? value : null;
  } catch {
    return null;
  }
}

/** When a signed URL expires: its `exp` (unix seconds, C22), by the API's clock. */
export function expiryOf(url: string, now: number): number {
  try {
    const exp = Number(new URL(url, 'http://localhost/').searchParams.get('exp'));
    if (Number.isFinite(exp) && exp > 0) return exp * 1000;
  } catch {
    // Not a URL we can read: assume a short life.
  }
  return now + UNKNOWN_EXPIRY_MS;
}
