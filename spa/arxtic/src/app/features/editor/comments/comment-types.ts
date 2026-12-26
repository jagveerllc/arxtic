/**
 * Comment API types (CONTRACTS C19.5): threads, comments and mention candidates. Members reach the routes under
 * `/api/workspaces/{slug}`, guests under `/api/shared` (EDITOR_DOCUMENT_API.routesBase). Dates are ISO strings.
 */
import type { TextPoint } from '@arxtic/doc-core';
import type { UserRef } from '@/api/documents';

/** A person as comments show them: a guest isn't a member of the document's workspace. */
export type CommentPerson = UserRef & { isGuest: boolean };

export type CommentThreadStatus = 'Open' | 'Resolved';

/** Which threads a list holds. */
export type CommentThreadFilter = CommentThreadStatus | 'All';

/** Where a thread is anchored. `Detached`: all of its text was deleted; the stored quote stays. */
export interface CommentAnchor {
  quote: string;
  blocks: string[];
  state: 'Anchored' | 'Detached';
}

export interface Comment {
  id: string;
  threadId: string;
  author: CommentPerson;
  /** Plain text with C2 mentions (`@[label](arxtic-user:<id>)`); empty when deleted. */
  body: string;
  createdAt: string;
  editedAt: string | null;
  deleted: boolean;
  mentions: UserRef[];
  /** The agent that wrote it for its author (an agent token's name), shown "via" it; null when the author wrote it. */
  viaAgent: string | null;
  /** Its reactions in the fixed order of COMMENT_REACTIONS, only those someone added; empty when deleted (C19.8). */
  reactions: CommentReaction[];
}

/** One reaction to a comment: how many people added it, whether the caller did, and the first ten of them. */
export interface CommentReaction {
  reaction: CommentReactionKey;
  count: number;
  reacted: boolean;
  people: UserRef[];
}

export interface CommentThread {
  id: string;
  documentId: string;
  status: CommentThreadStatus;
  /** Null for a thread on the whole document. */
  anchor: CommentAnchor | null;
  suggestionId: string | null;
  createdBy: CommentPerson;
  createdAt: string;
  resolvedBy: UserRef | null;
  resolvedAt: string | null;
  /** The person the thread is assigned to (C19.8), who gets a notification and may resolve it; null when nobody is. */
  assignee: CommentPerson | null;
  assignedBy: UserRef | null;
  assignedAt: string | null;
  /** The caller may resolve it: its author, the person it's assigned to, or someone who can edit. */
  canResolve: boolean;
  /** Oldest first. */
  comments: Comment[];
}

/** A page of threads, newest activity first; `nextCursor` continues it. */
export interface CommentThreadPage {
  items: CommentThread[];
  nextCursor: string | null;
}

/** The range commented on, from the editor's own copy of the document (C19.2), and its text. */
export interface CommentAnchorRequest {
  start: TextPoint;
  end: TextPoint;
  quote: string;
}

/** `POST documents/{id}/comments`. `anchor: null` starts a thread on the whole document. */
export interface StartThreadRequest {
  anchor: CommentAnchorRequest | null;
  suggestionId?: string;
  body: string;
}

/** Someone who can be mentioned: their level on the document is at least Comment. No handles or emails. */
export interface MentionCandidate {
  userId: string;
  name: string;
  isGuest: boolean;
}

/** The reactions a comment can have (C19.8), in the order they are shown. The key is what the API stores. */
export const COMMENT_REACTIONS = [
  { key: 'thumbs-up', emoji: '\u{1F44D}', label: $localize`Thumbs up` },
  { key: 'heart', emoji: '\u2764\uFE0F', label: $localize`Heart` },
  { key: 'laugh', emoji: '\u{1F604}', label: $localize`Laugh` },
  { key: 'tada', emoji: '\u{1F389}', label: $localize`Celebrate` },
  { key: 'eyes', emoji: '\u{1F440}', label: $localize`Looking` },
  { key: 'check', emoji: '\u2705', label: $localize`Done` },
] as const;

export type CommentReactionKey = (typeof COMMENT_REACTIONS)[number]['key'];

/** The emoji and name of a reaction key; an unknown key (a newer server) shows as itself. */
export function reactionInfo(key: string): { emoji: string; label: string } {
  return COMMENT_REACTIONS.find((r) => r.key === key) ?? { emoji: key, label: key };
}

/** Problems the comment routes answer that the editor branches on (C19.5). */
export const COMMENT_PROBLEMS = {
  anchorMoved: 'anchor-moved',
  invalid: 'invalid-comment',
} as const;

/** The longest comment body the API accepts (C19.5). */
export const MAX_COMMENT_LENGTH = 10_000;
/** The most mentions in one comment (C19.5). */
export const MAX_COMMENT_MENTIONS = 20;
