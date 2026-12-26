/**
 * The workspace activity log (CONTRACTS C50): who shared, published, connected and changed what, newest first,
 * for the workspace's Owners and Admins. Entries are kept for a year.
 */
import type { UserRef } from './documents';

/** The filters `GET activity?category=` takes (C50.2). */
export type ActivityCategory = 'sharing' | 'public_pages' | 'accounts' | 'agents' | 'exports';

export const ACTIVITY_CATEGORIES: readonly { key: ActivityCategory; label: string }[] = [
  { key: 'sharing', label: $localize`Sharing` },
  { key: 'public_pages', label: $localize`Public pages` },
  { key: 'accounts', label: $localize`Connected accounts` },
  { key: 'agents', label: $localize`API keys` },
  { key: 'exports', label: $localize`Exports` },
];

export type ActivityTargetKind = 'document' | 'project' | 'agent_token';

export interface ActivityTarget {
  kind: ActivityTargetKind;
  id: string;
  /** Its name now when it still exists in the workspace, else its name when the entry was recorded. */
  label: string;
  exists: boolean;
}

export interface ActivityEntry {
  id: number;
  at: string;
  /** One of C50.2's actions, such as `share.added`; an action this app doesn't know yet is shown as it is. */
  action: string;
  category: ActivityCategory | string;
  /** Who did it; null for a former member whose account was erased. */
  actor: UserRef | null;
  /** Whom it was about (shared with, added to a group), when someone. */
  person: UserRef | null;
  target: ActivityTarget | null;
  /** The connected account's provider (`github`, `slack`, ...). */
  subject: string | null;
  from: string | null;
  to: string | null;
}

export interface ActivityPage {
  items: ActivityEntry[];
  /** Pass as `cursor` for the next, older page; null on the last page. */
  nextCursor: string | null;
}
