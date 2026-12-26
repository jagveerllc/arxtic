import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { DocumentSummary } from '@/api/documents';
import type {
  CreateSectionRequest,
  Health,
  LiveSection,
  RejectReason,
  RunRequested,
  Suggestion,
  SuggestionStatus,
  TemplateSummary,
  UpdateSectionRequest,
  WaitingChanges,
  WorkspaceTemplateRequest,
} from '@/api/sections';
import { quiet, quietIf, type QuietOption, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Live sections in the current workspace (CONTRACTS C12): sections and their runs, suggestions,
 * needs-review and templates. `JobStreams` follows their jobs (C11).
 */
@Injectable({ providedIn: 'root' })
export class SectionsApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private workspaceUrl(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  private sectionUrl(id: string): string {
    return `${this.workspaceUrl()}/sections/${encodeURIComponent(id)}`;
  }

  private documentUrl(id: string): string {
    return `${this.workspaceUrl()}/documents/${encodeURIComponent(id)}`;
  }

  // ─── Sections ─────────────────────────────────────────────────────────────────────────────────────────────

  list(documentId: string, options?: QuietOption): Observable<LiveSection[]> {
    return this.http.get<LiveSection[]>(`${this.documentUrl(documentId)}/sections`, {
      context: quietIf(options),
    });
  }

  get(sectionId: string, options?: QuietOption): Observable<LiveSection> {
    return this.http.get<LiveSection>(this.sectionUrl(sectionId), {
      context: quietIf(options),
    });
  }

  /** 201 with the section. With `placement: {clientInserted: true}` the editor inserts the node itself. */
  create(documentId: string, request: CreateSectionRequest): Observable<LiveSection> {
    return this.http.post<LiveSection>(`${this.documentUrl(documentId)}/sections`, request);
  }

  update(sectionId: string, request: UpdateSectionRequest): Observable<LiveSection> {
    return this.http.put<LiveSection>(this.sectionUrl(sectionId), request);
  }

  /** Unwraps the section: its content stays in the document as ordinary blocks. */
  remove(sectionId: string, options?: QuietOption): Observable<void> {
    return this.http.delete<void>(this.sectionUrl(sectionId), { context: quietIf(options) });
  }

  /** Update now (on a Watch section, "Suggest an update"). 202 with the job to follow. */
  run(sectionId: string): Observable<RunRequested> {
    return this.http.post<RunRequested>(`${this.sectionUrl(sectionId)}/run`, {});
  }

  /** "Keep as it is" on a stale section: its text stays until its sources change again. */
  keep(sectionId: string): Observable<LiveSection> {
    return this.http.post<LiveSection>(`${this.sectionUrl(sectionId)}/keep`, {});
  }

  // ─── Suggestions ──────────────────────────────────────────────────────────────────────────────────────────

  suggestions(
    documentId: string,
    status: SuggestionStatus = 'Pending',
    options?: QuietOption
  ): Observable<Suggestion[]> {
    return this.http.get<Suggestion[]>(`${this.documentUrl(documentId)}/suggestions`, {
      params: { status },
      context: quietIf(options),
    });
  }

  /** Without `blocks` the whole suggestion; with them only its changes in those blocks. */
  accept(suggestionId: string, blocks?: string[]): Observable<Suggestion> {
    return this.http.post<Suggestion>(
      this.suggestionUrl(suggestionId, 'accept'),
      blocks ? { blocks } : {}
    );
  }

  reject(suggestionId: string, blocks?: string[]): Observable<Suggestion> {
    return this.http.post<Suggestion>(
      this.suggestionUrl(suggestionId, 'reject'),
      blocks ? { blocks } : {}
    );
  }

  acceptAll(sectionId: string): Observable<Suggestion[]> {
    return this.http.post<Suggestion[]>(`${this.sectionUrl(sectionId)}/suggestions/accept-all`, {});
  }

  /** Takes back an accept or a reject of these blocks: possible for a few minutes, while their text is unchanged. */
  undo(suggestionId: string, blocks: string[]): Observable<Suggestion> {
    return this.http.post<Suggestion>(this.suggestionUrl(suggestionId, 'undo'), { blocks });
  }

  /** Says why it was rejected. */
  explainReject(suggestionId: string, reason: RejectReason): Observable<Suggestion> {
    return this.http.put<Suggestion>(this.suggestionUrl(suggestionId, 'reason'), { reason });
  }

  /** The changes waiting in the workspace; with a `limit` of 0 only how many there are. */
  waiting(limit: number): Observable<WaitingChanges> {
    return this.http.get<WaitingChanges>(`${this.workspaceUrl()}/review`, {
      params: { limit },
      context: quiet(),
    });
  }

  /** Tells the people responsible for the document that its waiting changes need a review. */
  requestReview(documentId: string): Observable<void> {
    return this.http.post<void>(`${this.documentUrl(documentId)}/review-request`, {});
  }

  private suggestionUrl(id: string, action: 'accept' | 'reject' | 'undo' | 'reason'): string {
    return `${this.workspaceUrl()}/suggestions/${encodeURIComponent(id)}/${action}`;
  }

  // ─── Review, templates ─────────────────────────────────────────────────────────────────────────────────────

  /** Documents with changes waiting or stale sections. */
  needsReview(options?: QuietOption): Observable<DocumentSummary[]> {
    return this.http.get<DocumentSummary[]>(`${this.workspaceUrl()}/needs-review`, {
      context: quietIf(options),
    });
  }

  health(options?: QuietOption): Observable<Health> {
    return this.http.get<Health>(`${this.workspaceUrl()}/health`, { context: quietIf(options) });
  }

  templates(options?: QuietOption): Observable<TemplateSummary[]> {
    return this.http.get<TemplateSummary[]>(`${this.workspaceUrl()}/templates`, {
      context: quietIf(options),
    });
  }

  /** Saves a document as a template of the workspace (C14.1). Quiet: the dialog says what went wrong. */
  saveAsTemplate(
    documentId: string,
    request: WorkspaceTemplateRequest
  ): Observable<TemplateSummary> {
    return this.http.post<TemplateSummary>(`${this.documentUrl(documentId)}/template`, request, {
      context: quiet(),
    });
  }

  /** Renames a workspace template. Quiet: the dialog says what went wrong. */
  updateTemplate(id: string, request: WorkspaceTemplateRequest): Observable<TemplateSummary> {
    return this.http.put<TemplateSummary>(
      `${this.workspaceUrl()}/templates/${encodeURIComponent(id)}`,
      request,
      { context: quiet() }
    );
  }

  deleteTemplate(id: string): Observable<void> {
    return this.http.delete<void>(`${this.workspaceUrl()}/templates/${encodeURIComponent(id)}`);
  }
}
