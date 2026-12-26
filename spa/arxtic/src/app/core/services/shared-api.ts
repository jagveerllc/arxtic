import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';
import type { LinkRedemption, SharedDocument } from '@/api/sharing';
import { quiet } from '@/core/services/api-url';

/**
 * What any signed-in person reaches outside a workspace (CONTRACTS C16.3): redeeming a link, accepting an
 * invitation, and the documents shared with them. The editor's calls for one shared document are in `SharedEditorDocumentApi`.
 */
@Injectable({ providedIn: 'root' })
export class SharedApiService {
  private readonly http = inject(HttpClient);
  private readonly base = environment.apiUrl;

  /** Opens a link: a share at its level for a guest. Quiet: the link page says in place what went wrong. */
  redeem(token: string): Observable<LinkRedemption> {
    return this.http.post<LinkRedemption>(
      `${this.base}/links/${encodeURIComponent(token)}/redeem`,
      {},
      { context: quiet() }
    );
  }

  /** Opens the document an email invited the caller to (C16.10). Quiet, like a link. */
  acceptInvitation(documentId: string): Observable<LinkRedemption> {
    return this.http.post<LinkRedemption>(
      `${this.base}/shared/documents/${encodeURIComponent(documentId)}/accept-invitation`,
      {},
      { context: quiet() }
    );
  }

  /** Documents shared with the caller where they aren't a member, newest first. Quiet: the page shows a failure. */
  list(): Observable<SharedDocument[]> {
    return this.http.get<SharedDocument[]>(`${this.base}/shared`, { context: quiet() });
  }

  /** Leaves a shared document: removes the caller's own shares on it. */
  leave(documentId: string): Observable<void> {
    return this.http.delete<void>(
      `${this.base}/shared/documents/${encodeURIComponent(documentId)}`
    );
  }
}
