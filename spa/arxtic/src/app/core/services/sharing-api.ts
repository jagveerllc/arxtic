import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type {
  DocumentGroupShare,
  DocumentShare,
  GroupCandidate,
  LinkRequest,
  PublicPage,
  PublicPageRequest,
  ShareAccess,
  ShareCandidate,
  ShareGroup,
  ShareGroupDetail,
  ShareGroupMember,
  SentInvitation,
  ShareLink,
  Sharing,
} from '@/api/sharing';
import { quiet, workspaceApiUrl } from '@/core/services/api-url';

/**
 * Sharing a document of the current workspace (CONTRACTS C16.3, C16.8): who has access, share candidates, shares,
 * groups, the Signed link and the public page. Any member reads; members with Edit change shares and the link and
 * share with groups; Owners and Admins publish and manage groups.
 */
@Injectable({ providedIn: 'root' })
export class SharingApiService {
  private readonly http = inject(HttpClient);
  private readonly workspaces = inject(WorkspaceService);

  private workspaceUrl(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  private documentUrl(id: string): string {
    return `${this.workspaceUrl()}/documents/${encodeURIComponent(id)}`;
  }

  /** Quiet: the share dialog says in place when it can't be read. */
  sharing(documentId: string): Observable<Sharing> {
    return this.http.get<Sharing>(`${this.documentUrl(documentId)}/sharing`, { context: quiet() });
  }

  /** People matching `q` (at least 3 characters). Quiet: the picker says in place when the lookup fails. */
  candidates(documentId: string, q: string): Observable<ShareCandidate[]> {
    return this.http.post<ShareCandidate[]>(
      `${this.documentUrl(documentId)}/share-candidates`,
      { q },
      { context: quiet() }
    );
  }

  share(documentId: string, userId: string, access: ShareAccess): Observable<DocumentShare> {
    return this.http.post<DocumentShare>(`${this.documentUrl(documentId)}/shares`, {
      userId,
      access,
    });
  }

  updateShare(shareId: string, access: ShareAccess): Observable<DocumentShare> {
    return this.http.put<DocumentShare>(
      `${this.workspaceUrl()}/document-shares/${encodeURIComponent(shareId)}`,
      {
        access,
      }
    );
  }

  removeShare(shareId: string): Observable<void> {
    return this.http.delete<void>(
      `${this.workspaceUrl()}/document-shares/${encodeURIComponent(shareId)}`
    );
  }

  /** Restricts the document to the people it is shared with, or opens it to the workspace again (C16.9). */
  setRestricted(documentId: string, restricted: boolean): Observable<Sharing> {
    return this.http.put<Sharing>(`${this.documentUrl(documentId)}/restricted`, { restricted });
  }

  /** Invites an address (C16.10); again changes the level, starts the time over and sends another email. */
  invite(documentId: string, address: string, access: ShareAccess): Observable<SentInvitation> {
    return this.http.post<SentInvitation>(`${this.documentUrl(documentId)}/invitations`, {
      address,
      access,
    });
  }

  withdrawInvitation(invitationId: string): Observable<void> {
    return this.http.delete<void>(
      `${this.workspaceUrl()}/document-invitations/${encodeURIComponent(invitationId)}`
    );
  }

  // ─── Groups (C16.8) ─────────────────────────────────────────────────────────────────────────────────────

  /** Shares the document with a group; sharing again changes the level. */
  shareWithGroup(
    documentId: string,
    groupId: string,
    access: ShareAccess
  ): Observable<DocumentGroupShare> {
    return this.http.post<DocumentGroupShare>(`${this.documentUrl(documentId)}/group-shares`, {
      groupId,
      access,
    });
  }

  updateGroupShare(groupShareId: string, access: ShareAccess): Observable<DocumentGroupShare> {
    return this.http.put<DocumentGroupShare>(
      `${this.workspaceUrl()}/document-group-shares/${encodeURIComponent(groupShareId)}`,
      { access }
    );
  }

  removeGroupShare(groupShareId: string): Observable<void> {
    return this.http.delete<void>(
      `${this.workspaceUrl()}/document-group-shares/${encodeURIComponent(groupShareId)}`
    );
  }

  /** The workspace's groups by name (Members and above). Quiet: the dialog and the page say so in place. */
  groups(): Observable<ShareGroup[]> {
    return this.http.get<ShareGroup[]>(`${this.workspaceUrl()}/groups`, { context: quiet() });
  }

  /** One group with its members and documents. Quiet: the page says so in place. */
  group(groupId: string): Observable<ShareGroupDetail> {
    return this.http.get<ShareGroupDetail>(
      `${this.workspaceUrl()}/groups/${encodeURIComponent(groupId)}`,
      { context: quiet() }
    );
  }

  createGroup(name: string): Observable<ShareGroup> {
    return this.http.post<ShareGroup>(`${this.workspaceUrl()}/groups`, { name });
  }

  renameGroup(groupId: string, name: string): Observable<ShareGroup> {
    return this.http.put<ShareGroup>(
      `${this.workspaceUrl()}/groups/${encodeURIComponent(groupId)}`,
      { name }
    );
  }

  deleteGroup(groupId: string): Observable<void> {
    return this.http.delete<void>(`${this.workspaceUrl()}/groups/${encodeURIComponent(groupId)}`);
  }

  /** People who could join the group (at least 3 characters). Quiet: the picker says in place when it fails. */
  groupCandidates(groupId: string, q: string): Observable<GroupCandidate[]> {
    return this.http.post<GroupCandidate[]>(
      `${this.workspaceUrl()}/groups/${encodeURIComponent(groupId)}/candidates`,
      { q },
      { context: quiet() }
    );
  }

  addGroupMember(groupId: string, userId: string): Observable<ShareGroupMember> {
    return this.http.put<ShareGroupMember>(
      `${this.workspaceUrl()}/groups/${encodeURIComponent(groupId)}/members/${encodeURIComponent(userId)}`,
      null
    );
  }

  removeGroupMember(groupId: string, userId: string): Observable<void> {
    return this.http.delete<void>(
      `${this.workspaceUrl()}/groups/${encodeURIComponent(groupId)}/members/${encodeURIComponent(userId)}`
    );
  }

  /** Turns the link on, or changes it (the whole link: an expiry left out means none). */
  setLink(documentId: string, request: LinkRequest): Observable<ShareLink> {
    return this.http.put<ShareLink>(`${this.documentUrl(documentId)}/link`, request);
  }

  /** Turns the link off, taking back what it gave. */
  revokeLink(documentId: string): Observable<void> {
    return this.http.delete<void>(`${this.documentUrl(documentId)}/link`);
  }

  publish(documentId: string, request: PublicPageRequest): Observable<PublicPage> {
    return this.http.put<PublicPage>(`${this.documentUrl(documentId)}/public-page`, request);
  }

  unpublish(documentId: string): Observable<void> {
    return this.http.delete<void>(`${this.documentUrl(documentId)}/public-page`);
  }
}
