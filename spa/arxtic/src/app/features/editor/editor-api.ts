import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import type { JSONContent } from '@tiptap/core';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { FileRef, Version } from '@/api/documents';
import { workspaceApiUrl } from '@/core/services/api-url';

/**
 * `POST …/documents/{id}/collab-token` (CONTRACTS C6, C17). `url` is a path on this origin (`/collab`); `documentName`
 * is `doc:<id>` from Comment access on, and `view:<id>` (the reader document, C18) for View.
 */
export interface CollabToken {
  token: string;
  url: string;
  documentName: string;
  expiresAt: string;
}

/** `GET documents/{id}/versions/{versionId}`: the version with its content and accepted Markdown. */
export interface VersionContent {
  version: Version;
  content: JSONContent;
  markdown: string;
}

/**
 * The editor's calls for members (CONTRACTS C12): versions, uploads and the `@` lookups. What any reader needs (the
 * document, its collab token, sections, suggestions, images and the export) goes through `EDITOR_DOCUMENT_API`,
 * which also serves guests.
 */
@Injectable({ providedIn: 'root' })
export class EditorApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private workspaceUrl(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  private documentUrl(id: string): string {
    return `${this.workspaceUrl()}/documents/${encodeURIComponent(id)}`;
  }

  /** Newest first, as the API returns them. */
  versions(documentId: string): Observable<Version[]> {
    return this.http.get<Version[]>(`${this.documentUrl(documentId)}/versions`);
  }

  version(documentId: string, versionId: string): Observable<VersionContent> {
    return this.http.get<VersionContent>(
      `${this.documentUrl(documentId)}/versions/${encodeURIComponent(versionId)}`
    );
  }

  /** Records the current state as a named version. */
  nameVersion(documentId: string, name: string): Observable<Version> {
    return this.http.post<Version>(`${this.documentUrl(documentId)}/versions`, { name });
  }

  /** Writes the version's content as a new change (history stays linear) and returns the version that records it. */
  restoreVersion(documentId: string, versionId: string): Observable<Version> {
    return this.http.post<Version>(
      `${this.documentUrl(documentId)}/versions/${encodeURIComponent(versionId)}/restore`,
      {}
    );
  }

  /** Uploads a file for the document. The API reads the type from the bytes: PNG, JPEG, GIF, WebP, PDF, text. */
  uploadFile(file: File, documentId: string): Observable<FileRef> {
    const form = new FormData();
    form.append('file', file, file.name);
    form.append('documentId', documentId);
    return this.http.post<FileRef>(`${this.workspaceUrl()}/files`, form);
  }
}
