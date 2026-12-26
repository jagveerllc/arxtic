/**
 * Sharing API types (CONTRACTS C16.4, C16.8, C21): who has access to a document, shares, groups, the link, the public
 * page, the documents shared with the caller, and public pages. Dates are ISO strings; enums are PascalCase strings.
 */
import type { DocumentAccess, UserRef } from './documents';
import type { DocumentReview } from './reviews';
import type { SectionMode, SectionState } from './sections';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';

/** What a share or the link gives. Edit only to Members of the workspace, on a restricted document. */
export type ShareAccess = DocumentAccess;

/**
 * One share. `source: 'Link'` came from opening the link; `isMember`: the person is also a workspace member. Shares a
 * group gave (`'Group'`) never appear in the dialog's list: their group does.
 */
export interface DocumentShare {
  id: string;
  user: UserRef;
  access: ShareAccess;
  source: 'Direct' | 'Link' | 'Group';
  isMember: boolean;
  createdAt: string;
  createdBy: UserRef;
}

/**
 * The Signed link ("signed-in people with the link"). `url` only for callers who can manage sharing, and only while the
 * server can decrypt the link's token (C16.2).
 */
export interface ShareLink {
  url: string | null;
  access: ShareAccess;
  expiresAt: string | null;
  createdAt: string;
  createdBy: UserRef;
  /** The people holding a share from it. */
  redemptions: number;
}

/** The public page's settings. `indexable` is always false in v0.4.0 (never indexed). */
export interface PublicPage {
  /** As the Signed link's. */
  url: string | null;
  showCitations: boolean;
  /** Whether a live section says "Under review" while a change to it waits. */
  showWaiting: boolean;
  expiresAt: string | null;
  createdAt: string;
  createdBy: UserRef;
  indexable: false;
}

/** `GET documents/{id}/sharing`: who has access, and what the caller may change. */
export interface Sharing {
  /** Only the people and groups listed here, and the workspace's Owners and Admins, can open it (C16.9). */
  restricted: boolean;
  /** The caller's own level. */
  access: DocumentAccess;
  /** Change shares and the link (Edit access). */
  canManage: boolean;
  /** Publish and unpublish the public page (Owners and Admins). */
  canPublish: boolean;
  link: ShareLink | null;
  publicPage: PublicPage | null;
  /** A moderator hid the page, or everything public of this person or Team: nobody can open one. */
  pageHidden: boolean;
  shares: DocumentShare[];
  /** The groups it's shared with (C16.8), oldest first. */
  groups: DocumentGroupShare[];
  /** Open invitations by email (C16.10), oldest first. Empty for callers who can't manage sharing. */
  invitations: DocumentInvitation[];
  /** Guests in the workspace against its `guests` limit (null: unlimited). */
  guests: { count: number; limit: number | null };
}

/** An invitation by email that hasn't been accepted yet (C16.10). */
export interface DocumentInvitation {
  id: string;
  address: string;
  access: ShareAccess;
  expiresAt: string;
}

/** `POST documents/{id}/invitations`. */
export interface SentInvitation extends DocumentInvitation {
  /** What the email links to. It opens the document only for the address. */
  url: string;
  /** False: no email went out, so the sender passes `url` on. */
  sent: boolean;
}

/** A group in the workspace's list (C16.8). */
export interface ShareGroup {
  id: string;
  name: string;
  memberCount: number;
  documentCount: number;
  createdAt: string;
  createdBy: UserRef;
}

/** A person in a group: a member of the workspace (with their role) or a guest. */
export interface ShareGroupMember {
  user: UserRef;
  isMember: boolean;
  role: WorkspaceRole | null;
  addedAt: string;
}

/** A document a group is shared with. */
export interface GroupDocument {
  shareId: string;
  documentId: string;
  title: string;
  access: ShareAccess;
  isTrashed: boolean;
  sharedAt: string;
}

/** `GET groups/{id}`: `canManage` for Owners and Admins; `documents` lists the newest 200 of `documentCount`. */
export interface ShareGroupDetail {
  id: string;
  name: string;
  createdAt: string;
  createdBy: UserRef;
  canManage: boolean;
  members: ShareGroupMember[];
  documentCount: number;
  documents: GroupDocument[];
}

/** A document's share with a group. */
export interface DocumentGroupShare {
  id: string;
  group: { id: string; name: string; memberCount: number };
  access: ShareAccess;
  createdAt: string;
  createdBy: UserRef;
}

/** Someone who could join a group. No email. */
export interface GroupCandidate {
  userId: string;
  name: string;
  isMember: boolean;
  role: WorkspaceRole | null;
}

/** Someone the document could be shared with. No email, even when the match was by email. */
export interface ShareCandidate {
  userId: string;
  name: string;
  isMember: boolean;
  role: WorkspaceRole | null;
  currentAccess: DocumentAccess | null;
}

/** `PUT documents/{id}/link`. `expiresAt` null or left out: no expiry. `rotate` makes a new token. */
export interface LinkRequest {
  access: ShareAccess;
  expiresAt?: string | null;
  rotate?: boolean;
}

/** `PUT documents/{id}/public-page`. */
export interface PublicPageRequest {
  showCitations: boolean;
  showWaiting: boolean;
  expiresAt?: string | null;
}

/** `POST /api/links/{token}/redeem`: the caller's level now, and where the SPA goes next. */
export interface LinkRedemption {
  documentId: string;
  access: DocumentAccess;
  /** `/shared/d/{id}` for guests, `/w/{slug}/d/{id}` for members. */
  url: string;
  /** Members only. */
  workspaceSlug: string | null;
}

/** `GET /api/shared`: a document shared with the caller, who isn't a member of its workspace. */
export interface SharedDocument {
  id: string;
  title: string;
  workspaceName: string;
  access: DocumentAccess;
  sharedBy: UserRef;
  sharedAt: string;
  lastEditedAt: string | null;
}

/** `GET /api/shared/documents/{id}`. */
export interface SharedDocumentDetail {
  id: string;
  title: string;
  brief: string | null;
  workspaceName: string;
  access: DocumentAccess;
  createdBy: UserRef;
  lastEditedAt: string | null;
  liveSectionCount: number;
  isGuest: boolean;
  /** Its review's state, for the header's badge (C12.2); null when it isn't reviewed. */
  review?: DocumentReview | null;
}

/** A live section as readers see it: its state and how fresh it is, no instruction or settings, nor which sources. */
export interface LiveSectionBadge {
  id: string;
  title: string;
  mode: SectionMode;
  state: SectionState;
  lastChangedAt: string | null;
  sources: number;
  /** When the last of them was read. */
  checkedAt: string | null;
}

/** ProseMirror JSON, as doc-core's schema reads it. */
export interface PublicNodeJson {
  type: string;
  attrs?: Record<string, unknown>;
  content?: PublicNodeJson[];
  marks?: { type: string; attrs?: Record<string, unknown> }[];
  text?: string;
}

/**
 * `GET /api/public/{token}` (C21): no user, workspace, document id or project. Images' `attrs.fileId` hold their
 * URL on the page's token (`/api/public/{token}/files/{fileId}`).
 */
export interface PublicPageView {
  title: string;
  /** The last edit. */
  updatedAt: string;
  content: PublicNodeJson;
  sections: PublicSection[];
  /** Only when the publisher turned the citations footer on. */
  citations: { name: string; url: string | null; fetchedAt: string | null }[] | null;
  /** How often an open page checks for changes. */
  pollSeconds: number;
  /** When someone last verified that the document is right (C12.2), with no name; null when nobody has. */
  lastVerifiedAt?: string | null;
  /**
   * Embedded sections (C42.5), by section ID: the section's title and public view, only while its own document has a
   * public page; otherwise only `unavailable`.
   */
  embeds?: Record<string, PublicEmbed>;
}

/** A live section on a public page. */
export interface PublicSection {
  sectionId: string;
  title: string;
  /** When its text last changed. */
  lastChangedAt: string | null;
  /** When the last of its sources was read, to the hour. */
  checkedAt: string | null;
  /** A change waits for review; only when the publisher shows that. */
  underReview: boolean;
}

/** An embedded section on a public page: its title and blocks, or `{unavailable: true}` with no reason. */
export interface PublicEmbed {
  title?: string;
  content?: PublicNodeJson[];
  unavailable?: true;
}
