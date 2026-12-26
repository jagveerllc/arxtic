import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type {
  DocumentReviewDetail,
  ProjectReviewSettings,
  UpdateDocumentReviewRequest,
} from '@/api/reviews';
import { quiet, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Document reviews in the current workspace (CONTRACTS C12.2): a document's owner, interval, verifications and
 * history, and a project's default interval. Members only; guests see the state on the document alone. Reading is
 * quiet: what can't be read is said in place.
 */
@Injectable({ providedIn: 'root' })
export class ReviewsApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private workspaceUrl(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  private reviewUrl(documentId: string): string {
    return `${this.workspaceUrl()}/documents/${encodeURIComponent(documentId)}/review`;
  }

  get(documentId: string): Observable<DocumentReviewDetail> {
    return this.http.get<DocumentReviewDetail>(this.reviewUrl(documentId), { context: quiet() });
  }

  /** Owners and Admins: the owner and the document's own interval, both as given. */
  update(
    documentId: string,
    request: UpdateDocumentReviewRequest
  ): Observable<DocumentReviewDetail> {
    return this.http.put<DocumentReviewDetail>(this.reviewUrl(documentId), request);
  }

  /** Members who edit it: says it is right now, with an optional note for the history. */
  verify(documentId: string, note?: string): Observable<DocumentReviewDetail> {
    return this.http.post<DocumentReviewDetail>(
      `${this.reviewUrl(documentId)}/verify`,
      note ? { note } : {}
    );
  }

  projectSettings(projectId: string): Observable<ProjectReviewSettings> {
    return this.http.get<ProjectReviewSettings>(this.projectUrl(projectId), { context: quiet() });
  }

  /** Owners and Admins; null for the built-in interval. */
  updateProjectSettings(
    projectId: string,
    settings: Pick<ProjectReviewSettings, 'intervalDays' | 'weeklyChecks'>
  ): Observable<ProjectReviewSettings> {
    return this.http.put<ProjectReviewSettings>(this.projectUrl(projectId), settings);
  }

  private projectUrl(projectId: string): string {
    return `${this.workspaceUrl()}/projects/${encodeURIComponent(projectId)}/review-settings`;
  }
}
