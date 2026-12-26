import { Injectable, InjectionToken, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { SectionsApiService } from '@/core/services/sections-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { DocumentDetail } from '@/api/documents';
import type { LiveSection, Suggestion, SuggestionStatus } from '@/api/sections';
import type { LiveSectionBadge } from '@/api/sharing';
import type { CollabToken } from './editor-api';
import { quiet, quietIf, type QuietOption, workspaceApiUrl } from '@/core/services/api-url';

/** `POST …/files/sign` (C22): a signed, expiring URL per file the caller can read. */
export interface SignedFileUrls {
  urls: Record<string, string>;
}

/**
 * The calls the editor makes about the document it shows, wherever its reader comes from (C16.3, C22). Members go
 * through `/api/workspaces/{slug}/…` ({@link WorkspaceEditorDocumentApi}, the default); guests through
 * `/api/shared/documents/{id}/…`, with an implementation the guest shell provides on its route
 * (`{ provide: EDITOR_DOCUMENT_API, useClass: … }`).
 *
 * Everything else the editor calls (versions, uploads, mention lookups, section settings and runs, accepting) is for
 * members, and only reachable with Edit access or a workspace role, which guests never have.
 */
export interface EditorDocumentApi {
  /** Whose routes these are. `shared`: a guest's, with no workspace in the page (no History, no workspace links). */
  readonly scope: 'workspace' | 'shared';
  /**
   * The prefix of the routes that differ only by it (C19.5's comment routes: `documents/{id}/comments`,
   * `comment-threads/{tid}/…`, `comments/{cid}`, `documents/{id}/mention-candidates`): `/api/workspaces/{slug}` for
   * members, `/api/shared` for guests.
   */
  routesBase(): string;
  /**
   * C12's `Document`. The shared implementation maps `SharedDocumentDetail` onto it: `projectId` and `templateKey`
   * empty, `deletedAt` null (guests lose access to a trashed document), counts from `liveSectionCount`.
   */
  document(id: string, options?: QuietOption): Observable<DocumentDetail>;
  /** C17: a fresh token for every connection. `quiet` for reconnects, whose failures the editor shows in place. */
  collabToken(documentId: string, options?: QuietOption): Observable<CollabToken>;
  /**
   * The document's live sections, for their headers. The shared route returns `LiveSectionBadge`s; map them with
   * {@link sectionFromBadge} (state only: guests never see instructions, sources or settings).
   */
  sections(documentId: string, options?: QuietOption): Observable<LiveSection[]>;
  /** `GET …/suggestions?status=`: pending ones only reach Comment access and above. */
  suggestions(
    documentId: string,
    status: SuggestionStatus,
    options?: QuietOption
  ): Observable<Suggestion[]>;
  /**
   * Suggesting mode (C20.4), from Suggest access on: the caller's open Person suggestion on the document, or a new one,
   * registered with the collab service so the marks written under it are kept. `quiet` for a renewal, which retries by
   * itself rather than toast.
   */
  startPersonSuggestion(
    documentId: string,
    options?: QuietOption
  ): Observable<{ suggestionId: string }>;
  /** Rejects a suggestion, or its changes in some blocks. Without Edit access, only the caller's own (C16.9). */
  rejectSuggestion(suggestionId: string, blocks?: string[]): Observable<Suggestion>;
  /** C22: signed URLs for the document's images (at most 200 IDs a call). Always quiet: images fail in place. */
  signFiles(documentId: string, fileIds: string[]): Observable<SignedFileUrls>;
  /** The server's export of the accepted view. */
  exportFile(documentId: string, format: 'md' | 'html' | 'docx'): Observable<Blob>;
}

/** A guest's view of a live section: its state, and nothing a guest may not see. */
export function sectionFromBadge(badge: LiveSectionBadge, documentId: string): LiveSection {
  return {
    id: badge.id,
    documentId,
    title: badge.title,
    instruction: '',
    mode: badge.mode,
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    addPosition: 'Bottom',
    status: 'Active',
    state: badge.state,
    stateReason: null,
    nextRunAt: null,
    // How many, not which.
    inputs: Array.from({ length: badge.sources }, () => ({
      kind: 'Source' as const,
      name: '',
      enabled: true,
    })),
    checkedAt: badge.checkedAt,
    lastChangedAt: badge.lastChangedAt,
    pendingSuggestionIds: [],
  };
}

/** The members' implementation: the current workspace's routes. */
@Injectable({ providedIn: 'root' })
export class WorkspaceEditorDocumentApi implements EditorDocumentApi {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);
  private readonly sectionsApi = inject(SectionsApiService);

  readonly scope = 'workspace' as const;

  routesBase(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  private workspaceUrl(): string {
    return this.routesBase();
  }

  private documentUrl(id: string): string {
    return `${this.workspaceUrl()}/documents/${encodeURIComponent(id)}`;
  }

  document(id: string, options?: QuietOption): Observable<DocumentDetail> {
    return this.http.get<DocumentDetail>(this.documentUrl(id), { context: quietIf(options) });
  }

  collabToken(documentId: string, options?: QuietOption): Observable<CollabToken> {
    return this.http.post<CollabToken>(
      `${this.documentUrl(documentId)}/collab-token`,
      {},
      { context: quietIf(options) }
    );
  }

  sections(documentId: string, options?: QuietOption): Observable<LiveSection[]> {
    return this.sectionsApi.list(documentId, options);
  }

  suggestions(
    documentId: string,
    status: SuggestionStatus,
    options?: QuietOption
  ): Observable<Suggestion[]> {
    return this.sectionsApi.suggestions(documentId, status, options);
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
    return this.sectionsApi.reject(suggestionId, blocks);
  }

  signFiles(_documentId: string, fileIds: string[]): Observable<SignedFileUrls> {
    return this.http.post<SignedFileUrls>(
      `${this.workspaceUrl()}/files/sign`,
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

/**
 * The editor's document API. Members get {@link WorkspaceEditorDocumentApi}; the guest shell provides the shared one
 * on its route, so the same editor page serves both.
 */
export const EDITOR_DOCUMENT_API = new InjectionToken<EditorDocumentApi>('EDITOR_DOCUMENT_API', {
  providedIn: 'root',
  factory: () => inject(WorkspaceEditorDocumentApi),
});
