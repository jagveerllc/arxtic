import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type {
  CreateDocumentRequest,
  DocumentDetail,
  DocumentListParams,
  DocumentStar,
  DocumentSummary,
  DuplicateDocumentRequest,
  SearchFilters,
  SearchResults,
  UpdateDocumentRequest,
  WeeklyReportDetail,
  WeeklyReportRequest,
} from '@/api/documents';
import { given, quiet, type QuietOption, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Documents in the current workspace (CONTRACTS C12): `/api/workspaces/{slug}/documents` and `search`, and the
 * caller's own starred and recent documents (C12.1). The editor's collab-token call, versions and files belong to the
 * editor's own client.
 */
@Injectable({ providedIn: 'root' })
export class DocumentsApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private workspaceUrl(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  private documentUrl(id: string): string {
    return `${this.workspaceUrl()}/documents/${encodeURIComponent(id)}`;
  }

  /**
   * Most recently edited first, also in the trash (`deleted: true`); `limit` keeps the first that many. `quiet` leaves
   * an error to the caller (the command palette, which asks as the person types).
   */
  list(params: DocumentListParams = {}, options: QuietOption = {}): Observable<DocumentSummary[]> {
    return this.http.get<DocumentSummary[]>(`${this.workspaceUrl()}/documents`, {
      params: given(params),
      context: options.quiet ? quiet() : undefined,
    });
  }

  get(id: string): Observable<DocumentDetail> {
    return this.http.get<DocumentDetail>(this.documentUrl(id));
  }

  /** A blank document, or one from Markdown (`content: {markdown}`). */
  create(request: CreateDocumentRequest): Observable<DocumentDetail> {
    return this.http.post<DocumentDetail>(`${this.workspaceUrl()}/documents`, request);
  }

  /**
   * A file as a new document in the project (`POST documents/import`, multipart): Markdown, HTML or Word (.docx, whose
   * images become files of the document; the answer's `warnings` say what was left out). Titled after the file.
   */
  importFile(projectId: string, file: File): Observable<DocumentDetail> {
    const form = new FormData();
    form.append('projectId', projectId);
    form.append('file', file, file.name);
    return this.http.post<DocumentDetail>(`${this.workspaceUrl()}/documents/import`, form);
  }

  /**
   * A Google Doc chosen for the project as a new document in it (`POST documents/import-google`, CONTRACTS C36.5):
   * exported from Drive, then imported as a Word file is, with its `warnings`. Titled after the Doc.
   */
  importGoogleDoc(projectId: string, file: string): Observable<DocumentDetail> {
    return this.http.post<DocumentDetail>(`${this.workspaceUrl()}/documents/import-google`, {
      projectId,
      file,
    });
  }

  /** 409 for a document in the trash. */
  update(id: string, request: UpdateDocumentRequest): Observable<DocumentDetail> {
    return this.http.put<DocumentDetail>(this.documentUrl(id), request);
  }

  moveToTrash(id: string): Observable<void> {
    return this.http.delete<void>(this.documentUrl(id));
  }

  restoreFromTrash(id: string): Observable<DocumentDetail> {
    return this.http.post<DocumentDetail>(`${this.documentUrl(id)}/restore-from-trash`, {});
  }

  /** Only for a document in the trash (409 otherwise). */
  deletePermanently(id: string): Observable<void> {
    return this.http.delete<void>(this.documentUrl(id), { params: { permanent: 'true' } });
  }

  /**
   * A copy of the document (`POST documents/{id}/duplicate`, C12): its accepted text, brief and live sections (which
   * ask first), in its project or `projectId`, titled "Copy of …" or `title`. Members and above; 409 in the trash.
   */
  duplicate(id: string, request: DuplicateDocumentRequest = {}): Observable<DocumentDetail> {
    return this.http.post<DocumentDetail>(`${this.documentUrl(id)}/duplicate`, request);
  }

  /** The document's weekly report and who it can go to (C12.4), for who can edit the document. Quiet. */
  weeklyReport(id: string): Observable<WeeklyReportDetail> {
    return this.http.get<WeeklyReportDetail>(`${this.documentUrl(id)}/report`, {
      context: quiet(),
    });
  }

  setWeeklyReport(id: string, request: WeeklyReportRequest): Observable<unknown> {
    return this.http.put(`${this.documentUrl(id)}/report`, request);
  }

  stopWeeklyReport(id: string): Observable<void> {
    return this.http.delete<void>(`${this.documentUrl(id)}/report`);
  }

  /** The caller's starred documents (C12.1), the latest star first, outside the trash. */
  starred(): Observable<DocumentSummary[]> {
    return this.http.get<DocumentSummary[]>(`${this.workspaceUrl()}/documents/starred`);
  }

  /**
   * The documents the caller opened last (C12.1), the latest first, outside the trash; at most `limit` (1 to 50).
   * Quiet: home shows the documents edited last instead when it fails.
   */
  recent(limit?: number): Observable<DocumentSummary[]> {
    const params: Record<string, string> = limit ? { limit: String(limit) } : {};
    return this.http.get<DocumentSummary[]>(`${this.workspaceUrl()}/documents/recent`, {
      params,
      context: quiet(),
    });
  }

  /** Idempotent; 409 for a document in the trash, or past the 200 a person may star in a workspace. */
  star(id: string): Observable<DocumentStar> {
    return this.http.put<DocumentStar>(`${this.documentUrl(id)}/star`, {});
  }

  unstar(id: string): Observable<void> {
    return this.http.delete<void>(`${this.documentUrl(id)}/star`);
  }

  /** The caller opened the document (C12.1), for their recent documents. Quiet: nothing to tell anyone if it fails. */
  recordVisit(id: string): Observable<void> {
    return this.http.post<void>(`${this.documentUrl(id)}/visits`, {}, { context: quiet() });
  }

  /**
   * Full-text search of the workspace's documents (`GET search`, C12): best match first, at most 50, trashed
   * documents left out. Every word must match, the last one also as a prefix; when nothing does, words are taken for
   * the ones spelled most like them. `snippetHtml` holds only `<mark>`. With `related` it is the documents that say
   * something similar in other words instead (C43.5): at most 10, none where AI is off.
   */
  search(
    q: string,
    filters: SearchFilters = {},
    options: QuietOption & { related?: true } = {}
  ): Observable<SearchResults> {
    return this.http.get<SearchResults>(`${this.workspaceUrl()}/search`, {
      params: { q, ...given({ ...filters, related: options.related }) },
      context: options.quiet ? quiet() : undefined,
    });
  }
}
