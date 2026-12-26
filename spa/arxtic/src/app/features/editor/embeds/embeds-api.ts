import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { Observable, catchError, map, of } from 'rxjs';
import type { JSONContent } from '@tiptap/core';
import type { SectionMode } from '@/api/sections';
import { quiet, quietIf, type QuietOption } from '@/core/services/api-url';

/** Why an embed shows a placeholder (C42.5). Guests only ever get `not-available`. */
export type EmbedReason = 'not-available' | 'source-in-trash' | 'section-removed';

/**
 * An embedded section as the caller may see it (C42.6 `SectionEmbedView`). `content` is the other document's reader
 * view, cut to the section: no pending suggestions, no comment or suggestion marks. An unavailable answer names
 * nothing beyond the section ID.
 */
export interface SectionEmbedView {
  sectionId: string;
  status: 'ok' | 'unavailable';
  reason: EmbedReason | null;
  title: string | null;
  content: JSONContent[] | null;
  renderHash: string | null;
  lastChangedAt: string | null;
  source: { documentId: string; title: string; url: string } | null;
  pollSeconds: number;
}

/** A section the picker offers (C42.6 `EmbeddableSection`). */
export interface EmbeddableSection {
  sectionId: string;
  title: string;
  documentId: string;
  documentTitle: string;
  mode: SectionMode;
  lastChangedAt: string | null;
  /** How many documents show it now. */
  embeddedIn: number;
  /** What it says, when live values were asked for. */
  value?: string | null;
}

/** What the picker puts in: a section as a block of its own, or its value in the text (C42.8). */
export type PickKind = 'embed' | 'value';

/** A live value of a document (C42.8 `LiveValueView`). */
export interface LiveValue {
  sectionId: string;
  /** It is kept current in the document. */
  kept: boolean;
  /** Null when the section is gone, or isn't for the person or the document to see. */
  source: {
    documentId: string;
    documentTitle: string;
    title: string;
    /** Null while the section doesn't say one short text. */
    value: string | null;
    lastChangedAt: string | null;
  } | null;
}

/** `embedded-in`: the documents that show a section. */
export interface EmbeddedIn {
  documents: { id: string; title: string }[];
}

/** One poll of an embed. */
export type EmbedAnswer =
  | { status: 'ok'; view: SectionEmbedView; etag: string | null }
  /** 304: the copy shown is current. */
  | { status: 'unchanged' }
  /** 404: the host's stored projection doesn't list the embed (yet: it trails the editor by the save debounce). */
  | { status: 'missing' }
  | { status: 'busy'; retryAfter: number | null }
  | { status: 'failed' };

/**
 * The embed routes (CONTRACTS C42.6), through the editor's document API: members' calls go to
 * `/api/workspaces/{slug}/…`, a guest's to `/api/shared/…`, so a guest gets C42.5's guest answers. Polls are quiet:
 * an embed shows its own state in place.
 */
@Injectable({ providedIn: 'root' })
export class EmbedsApi {
  private readonly http = inject(HttpClient);

  /** `GET …/documents/{hostId}/embeds/{sectionId}`, with `If-None-Match` when the caller has a copy. */
  get(
    routesBase: string,
    hostId: string,
    sectionId: string,
    etag: string | null
  ): Observable<EmbedAnswer> {
    const url = `${routesBase}/documents/${encodeURIComponent(hostId)}/embeds/${encodeURIComponent(sectionId)}`;
    const headers = etag ? new HttpHeaders({ 'If-None-Match': etag }) : undefined;
    return this.http
      .get<SectionEmbedView>(url, { observe: 'response', headers, context: quiet() })
      .pipe(
        map((response): EmbedAnswer => {
          if (response.status === 304 || !response.body) return { status: 'unchanged' };
          return { status: 'ok', view: response.body, etag: response.headers.get('ETag') };
        }),
        catchError((error: unknown) => of(failure(error)))
      );
  }

  /**
   * The picker (`GET sections`), members only: the sections a document can embed (its own never), or the live values it
   * can show.
   */
  sections(
    workspaceBase: string,
    query: string,
    documentId: string | null,
    kind: PickKind = 'embed'
  ): Observable<EmbeddableSection[]> {
    const params: Record<string, string> = {};
    if (query.trim()) params['q'] = query.trim().slice(0, 200);
    if (documentId) params[kind === 'value' ? 'valuesFor' : 'exclude'] = documentId;
    return this.http.get<EmbeddableSection[]>(`${workspaceBase}/sections`, { params });
  }

  /** A live value of a document, for its dialog. Quiet: the dialog says when it can't be read. */
  value(workspaceBase: string, documentId: string, sectionId: string): Observable<LiveValue> {
    return this.http.get<LiveValue>(valueUrl(workspaceBase, documentId, sectionId), {
      context: quiet(),
    });
  }

  /** Keeps a section's value current in a document from now on. */
  keepValue(
    workspaceBase: string,
    documentId: string,
    sectionId: string,
    options?: QuietOption
  ): Observable<LiveValue> {
    return this.http.put<LiveValue>(valueUrl(workspaceBase, documentId, sectionId), null, {
      context: quietIf(options),
    });
  }

  /** The documents that show a section, for its delete confirmation. Quiet: the confirmation works without it. */
  embeddedIn(workspaceBase: string, sectionId: string): Observable<EmbeddedIn> {
    return this.http.get<EmbeddedIn>(
      `${workspaceBase}/sections/${encodeURIComponent(sectionId)}/embedded-in`,
      { context: quiet() }
    );
  }
}

const valueUrl = (base: string, documentId: string, sectionId: string) =>
  `${base}/documents/${encodeURIComponent(documentId)}/values/${encodeURIComponent(sectionId)}`;

function failure(error: unknown): EmbedAnswer {
  if (!(error instanceof HttpErrorResponse)) return { status: 'failed' };
  if (error.status === 304) return { status: 'unchanged' };
  if (error.status === 404) return { status: 'missing' };
  if (error.status === 429) {
    const seconds = Number.parseInt(error.headers?.get('Retry-After') ?? '', 10);
    return { status: 'busy', retryAfter: Number.isFinite(seconds) && seconds > 0 ? seconds : null };
  }
  return { status: 'failed' };
}
