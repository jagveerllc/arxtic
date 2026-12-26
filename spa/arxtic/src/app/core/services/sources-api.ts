import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type {
  CheckRequestResult,
  ConnectorDescriptor,
  CredentialProvider,
  ProjectCredential,
  PutCredentialRequest,
  PutSourceHookRequest,
  SourceHook,
} from '@/api/sources';
import type { CreateSourceRequest, Source, UpdateSourceRequest } from '@/api/types';
import { quiet, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Connectors and what sources read through (CONTRACTS C31.4, C32, C33.4, C34.2): the catalog, a project's connected
 * accounts and the connect round trip, a source's hook, and "check now", and the sources themselves.
 */
@Injectable({ providedIn: 'root' })
export class SourcesApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private projectUrl(projectId: string): string {
    return `${workspaceApiUrl(this.workspaces.current()?.slug)}/projects/${encodeURIComponent(projectId)}`;
  }

  private sourceUrl(projectId: string, sourceId: string): string {
    return `${this.projectUrl(projectId)}/sources/${encodeURIComponent(sourceId)}`;
  }

  // ─── Sources ──────────────────────────────────────────────────────────────────────────────────────────────

  /** A project's sources. `quiet`: the caller says in place that they couldn't load. */
  list(projectId: string, options?: { quiet?: boolean }): Observable<Source[]> {
    return this.http.get<Source[]>(`${this.projectUrl(projectId)}/sources`, {
      context: options?.quiet ? quiet() : undefined,
    });
  }

  /** One source, with how the text last read from it starts. Quiet: asked again while it is being read. */
  get(projectId: string, sourceId: string): Observable<Source> {
    return this.http.get<Source>(this.sourceUrl(projectId, sourceId), { context: quiet() });
  }

  create(projectId: string, request: CreateSourceRequest): Observable<Source> {
    return this.http.post<Source>(`${this.projectUrl(projectId)}/sources`, request);
  }

  /** A StaticDoc source from a file (PDF, CSV, text): the server reads it and keeps its text. */
  upload(projectId: string, file: File, name: string): Observable<Source> {
    const form = new FormData();
    form.append('file', file);
    form.append('name', name);
    return this.http.post<Source>(`${this.projectUrl(projectId)}/sources/upload`, form);
  }

  update(projectId: string, sourceId: string, request: UpdateSourceRequest): Observable<Source> {
    return this.http.put<Source>(this.sourceUrl(projectId, sourceId), request);
  }

  /** Deletes the source and what was read from it. */
  remove(projectId: string, sourceId: string): Observable<void> {
    return this.http.delete<void>(this.sourceUrl(projectId, sourceId));
  }

  // ─── Catalog ──────────────────────────────────────────────────────────────────────────────────────────────

  /** Every connector, including those this server hasn't set up (`available: false`). Quiet: the picker says why. */
  catalog(): Observable<ConnectorDescriptor[]> {
    return this.http.get<ConnectorDescriptor[]>(`${environment.apiUrl}/connectors`, {
      context: quiet(),
    });
  }

  // ─── Connected accounts ───────────────────────────────────────────────────────────────────────────────────

  /** The project's connected accounts, for any member. Quiet: the Sources tab says when they couldn't load. */
  credentials(projectId: string): Observable<ProjectCredential[]> {
    return this.http.get<ProjectCredential[]>(`${this.projectUrl(projectId)}/credentials`, {
      context: quiet(),
    });
  }

  /** Connects a token kind (Notion, Confluence, Slack, Jira, Linear). The server checks it first: 422 `credential-rejected`. */
  putToken(
    projectId: string,
    provider: CredentialProvider,
    request: PutCredentialRequest
  ): Observable<ProjectCredential> {
    return this.http.put<ProjectCredential>(
      `${this.projectUrl(projectId)}/credentials/${encodeURIComponent(provider)}`,
      request
    );
  }

  /** Disconnects (and, where the provider can, revokes) one of the project's accounts. */
  disconnect(projectId: string, accountId: string): Observable<void> {
    return this.http.delete<void>(`${this.projectUrl(projectId)}/credentials/${accountId}`);
  }

  /**
   * Where to send the browser to connect: the provider's sign-in, GitHub's App installation or Google's file picker.
   * It comes back to `/connected` with `connector`, `result` and `reason`.
   */
  authorizeUrl(
    provider: CredentialProvider,
    projectId: string
  ): Observable<{ authorizeUrl: string }> {
    return this.http.get<{ authorizeUrl: string }>(
      `${environment.apiUrl}/connectors/${encodeURIComponent(provider)}/authorize`,
      { params: { projectId } }
    );
  }

  // ─── Hooks and checks ─────────────────────────────────────────────────────────────────────────────────────

  /** The source's hook with its URL and secret. Quiet: 404 means it has none yet. */
  hook(projectId: string, sourceId: string): Observable<SourceHook> {
    return this.http.get<SourceHook>(`${this.sourceUrl(projectId, sourceId)}/hook`, {
      context: quiet(),
    });
  }

  /** Turns the hook on (a new URL and secret the first time), off, or to another mode. */
  putHook(
    projectId: string,
    sourceId: string,
    request: PutSourceHookRequest
  ): Observable<SourceHook> {
    return this.http.put<SourceHook>(`${this.sourceUrl(projectId, sourceId)}/hook`, request);
  }

  /** A new URL and secret; the old ones stop at once. */
  rotateHook(projectId: string, sourceId: string): Observable<SourceHook> {
    return this.http.post<SourceHook>(`${this.sourceUrl(projectId, sourceId)}/hook/rotate`, {});
  }

  deleteHook(projectId: string, sourceId: string): Observable<void> {
    return this.http.delete<void>(`${this.sourceUrl(projectId, sourceId)}/hook`);
  }

  /** An inbound email source's new address; the old one stops at once (C40.1). */
  rotateInboundAddress(
    projectId: string,
    sourceId: string
  ): Observable<{ inboundAddress: string }> {
    return this.http.post<{ inboundAddress: string }>(
      `${this.sourceUrl(projectId, sourceId)}/inbound-address/rotate`,
      {}
    );
  }

  /** Asks for a check soon (never inline). Rate-limited. */
  requestCheck(projectId: string, sourceId: string): Observable<CheckRequestResult> {
    return this.http.post<CheckRequestResult>(`${this.sourceUrl(projectId, sourceId)}/check`, {});
  }
}
