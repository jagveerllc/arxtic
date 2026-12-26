import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';

import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type {
  WorkspaceDetail,
  Project,
  CreateProjectRequest,
  UpdateProjectRequest,
  WorkspaceSourceRow,
} from '@/api/types';
import { quiet, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Core API service for communicating with the Arxtic backend.
 * Provides typed HTTP methods for all backend endpoints.
 *
 * Content lives in a workspace: project calls go to
 * `/api/workspaces/{slug}/projects/...` for the current workspace
 * ({@link WorkspaceService.current}, set by the `/w/:slug` route). Documents
 * have their own client, `DocumentsApiService`, and sources theirs,
 * `SourcesApiService`.
 */
@Injectable({ providedIn: 'root' })
export class ApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  /** `/api/workspaces/{slug}` for the current workspace, or another one by slug. */
  private workspaceUrl(slug?: string): string {
    return workspaceApiUrl(slug ?? this.workspaces.current()?.slug);
  }

  /** `/api/workspaces/{slug}/projects/{id}` in the current workspace. */
  private projectUrl(projectId: string): string {
    return `${this.workspaceUrl()}/projects/${encodeURIComponent(projectId)}`;
  }

  // ===========================================================================
  // WORKSPACES
  // ===========================================================================

  /** The workspace with its members. `quiet`: the caller copes with a failure itself. */
  getWorkspaceDetail(slug: string, options?: { quiet?: boolean }): Observable<WorkspaceDetail> {
    return this.http.get<WorkspaceDetail>(this.workspaceUrl(slug), {
      context: options?.quiet ? quiet() : undefined,
    });
  }

  // ===========================================================================
  // PROJECTS
  // ===========================================================================

  /** The current workspace's projects. */
  getProjects(): Observable<Project[]> {
    return this.http.get<Project[]>(`${this.workspaceUrl()}/projects`);
  }

  /** Quiet: the project's page says why it isn't there. */
  getProject(id: string): Observable<Project> {
    return this.http.get<Project>(this.projectUrl(id), { context: quiet() });
  }

  /** Creates a project in the current workspace. */
  createProject(request: CreateProjectRequest): Observable<Project> {
    return this.http.post<Project>(`${this.workspaceUrl()}/projects`, request);
  }

  updateProject(id: string, request: UpdateProjectRequest): Observable<Project> {
    return this.http.put<Project>(this.projectUrl(id), request);
  }

  archiveProject(id: string): Observable<Project> {
    return this.http.post<Project>(`${this.projectUrl(id)}/archive`, {});
  }

  unarchiveProject(id: string): Observable<Project> {
    return this.http.post<Project>(`${this.projectUrl(id)}/unarchive`, {});
  }

  // ===========================================================================
  // SOURCES
  // ===========================================================================

  /** Every source of the workspace's projects (archived ones too), each with its project, in one request. Quiet. */
  getWorkspaceSources(slug?: string): Observable<WorkspaceSourceRow[]> {
    return this.http.get<WorkspaceSourceRow[]>(`${this.workspaceUrl(slug)}/sources`, {
      context: quiet(),
    });
  }
}
