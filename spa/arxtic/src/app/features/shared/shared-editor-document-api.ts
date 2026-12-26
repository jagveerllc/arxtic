import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, map } from 'rxjs';
import { environment } from '../../../environments/environment';
import type { DocumentDetail } from '@/api/documents';
import type { LiveSection, Suggestion, SuggestionStatus } from '@/api/sections';
import type { LiveSectionBadge, SharedDocumentDetail } from '@/api/sharing';
import type { CollabToken } from '@/features/editor/editor-api';
import {
  sectionFromBadge,
  type EditorDocumentApi,
  type SignedFileUrls,
} from '@/features/editor/editor-document-api';
import { quiet, quietIf, type QuietOption } from '@/core/services/api-url';

/**
 * C12's `Document` from a shared document (C16.4 `SharedDocumentDetail`): no project or template, never in the trash
 * (guests lose access to a trashed document), and no counts of changes waiting or stale sections (a guest's page shows
 * them from the document itself).
 */
export function documentFromShared(shared: SharedDocumentDetail): DocumentDetail {
  return {
    id: shared.id,
    projectId: '',
    title: shared.title,
    updatedAt: shared.lastEditedAt ?? '',
    lastEditedAt: shared.lastEditedAt,
    lastEditedBy: null,
    liveSectionCount: shared.liveSectionCount,
    changesWaiting: 0,
    staleSections: 0,
    deletedAt: null,
    brief: shared.brief,
    createdBy: shared.createdBy,
    createdAt: '',
    access: shared.access,
    templateKey: null,
    restricted: false,
    review: shared.review ?? null,
  };
}

/**
 * The guest shell's editor calls (CONTRACTS C16.3, C22): `/api/shared/documents/{id}/…`, which resolve the person's
 * level on every request, so no workspace route is ever reached. Provided on the `/shared/d/:docId` route as
 * `EDITOR_DOCUMENT_API`, so the same editor page serves guests.
 */
@Injectable()
export class SharedEditorDocumentApi implements EditorDocumentApi {
  private readonly http = inject(HttpClient);

  readonly scope = 'shared' as const;

  routesBase(): string {
    return `${environment.apiUrl}/shared`;
  }

  private documentUrl(id: string): string {
    return `${this.routesBase()}/documents/${encodeURIComponent(id)}`;
  }

  document(id: string, options?: QuietOption): Observable<DocumentDetail> {
    return this.http
      .get<SharedDocumentDetail>(this.documentUrl(id), { context: quietIf(options) })
      .pipe(map(documentFromShared));
  }

  collabToken(documentId: string, options?: QuietOption): Observable<CollabToken> {
    return this.http.post<CollabToken>(
      `${this.documentUrl(documentId)}/collab-token`,
      {},
      { context: quietIf(options) }
    );
  }

  sections(documentId: string, options?: QuietOption): Observable<LiveSection[]> {
    return this.http
      .get<LiveSectionBadge[]>(`${this.documentUrl(documentId)}/sections`, {
        context: quietIf(options),
      })
      .pipe(map((badges) => badges.map((badge) => sectionFromBadge(badge, documentId))));
  }

  suggestions(
    documentId: string,
    status: SuggestionStatus,
    options?: QuietOption
  ): Observable<Suggestion[]> {
    return this.http.get<Suggestion[]>(`${this.documentUrl(documentId)}/suggestions`, {
      params: { status },
      context: quietIf(options),
    });
  }

  startPersonSuggestion(
    documentId: string,
    options?: QuietOption
  ): Observable<{ suggestionId: string }> {
    return this.http.post<{ suggestionId: string }>(
      `${this.documentUrl(documentId)}/person-suggestion`,
      {},
      { context: quietIf(options) }
    );
  }

  rejectSuggestion(suggestionId: string, blocks?: string[]): Observable<Suggestion> {
    return this.http.post<Suggestion>(
      `${this.routesBase()}/suggestions/${encodeURIComponent(suggestionId)}/reject`,
      { blocks }
    );
  }

  signFiles(documentId: string, fileIds: string[]): Observable<SignedFileUrls> {
    return this.http.post<SignedFileUrls>(
      `${this.documentUrl(documentId)}/files/sign`,
      { fileIds },
      { context: quiet() }
    );
  }

  exportFile(documentId: string, format: 'md' | 'html' | 'docx'): Observable<Blob> {
    return this.http.get(`${this.documentUrl(documentId)}/export`, {
      params: { format },
      responseType: 'blob',
    });
  }
}
