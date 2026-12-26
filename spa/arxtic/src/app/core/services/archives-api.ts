import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpEvent } from '@angular/common/http';
import { Observable } from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { ArchiveView } from '@/api/archives';
import { quiet, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Exports and imports as zips (CONTRACTS C48), in the current workspace: start one (201 with the archive and its job),
 * follow it, list and delete the caller's own. The zip downloads from the archive's `downloadUrl`.
 */
@Injectable({ providedIn: 'root' })
export class ArchivesApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private workspaceUrl(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  /** Any member who can read the project. 429 `archive-busy` while the workspace has two running. */
  exportProject(projectId: string): Observable<ArchiveView> {
    return this.http.post<ArchiveView>(
      `${this.workspaceUrl()}/projects/${encodeURIComponent(projectId)}/export`,
      null
    );
  }

  /** Owners and Admins: every project of the workspace. */
  exportWorkspace(): Observable<ArchiveView> {
    return this.http.post<ArchiveView>(`${this.workspaceUrl()}/export`, null);
  }

  /** Uploads a zip into a project (Members and above), with upload progress events. 422 `invalid-archive` at once for a refused zip. */
  importZip(projectId: string, file: File): Observable<HttpEvent<ArchiveView>> {
    const form = new FormData();
    form.append('file', file, file.name);
    return this.http.post<ArchiveView>(
      `${this.workspaceUrl()}/projects/${encodeURIComponent(projectId)}/import`,
      form,
      {
        reportProgress: true,
        observe: 'events',
      }
    );
  }

  /** The caller's own exports and imports here, newest first. Quiet: the list says when it couldn't load. */
  list(): Observable<ArchiveView[]> {
    return this.http.get<ArchiveView[]>(`${this.workspaceUrl()}/archives`, { context: quiet() });
  }

  /** Quiet: a progress view retries, then says it couldn't follow the job. */
  get(id: string): Observable<ArchiveView> {
    return this.http.get<ArchiveView>(`${this.workspaceUrl()}/archives/${encodeURIComponent(id)}`, {
      context: quiet(),
    });
  }

  /** 409 `archive-not-ready` while its job runs. */
  delete(id: string): Observable<void> {
    return this.http.delete<void>(`${this.workspaceUrl()}/archives/${encodeURIComponent(id)}`);
  }
}
