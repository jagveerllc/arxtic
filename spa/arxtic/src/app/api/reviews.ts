/**
 * Document reviews (CONTRACTS C12.2): an owner who answers for a document, how often it should be checked, and who
 * last verified it. `GET|PUT /api/workspaces/{slug}/documents/{id}/review`, `POST …/review/verify` and
 * `GET|PUT …/projects/{id}/review-settings`. Dates are ISO strings.
 */
import type { UserRef } from './documents';

/** Verified, and not due yet; due (its interval passed, or it has an owner and was never verified); due a week or more. */
export type ReviewState = 'Verified' | 'Due' | 'Overdue';

/** Where the interval comes from: the document's own, its project's default, or the built-in 90 days. */
export type ReviewIntervalSource = 'Document' | 'Project' | 'Default';

/** A reviewed document's state, on every document and list entry (null when nobody owns or verified it). */
export interface DocumentReview {
  state: ReviewState;
  dueAt: string;
  owner: UserRef | null;
  intervalDays: number;
  intervalSource: ReviewIntervalSource;
  verifiedAt: string | null;
  verifiedBy: UserRef | null;
  /** People (not live sections) edited the text after the last verification. */
  changedSinceVerified: boolean;
}

/** One verification in the history, newest first. */
export interface Verification {
  id: string;
  verifiedBy: UserRef;
  note: string | null;
  verifiedAt: string;
}

/** `GET …/documents/{id}/review`: the settings, the state, the history and what the caller may do. */
export interface DocumentReviewDetail {
  documentId: string;
  review: DocumentReview | null;
  /** The document's own interval; null for the project's (else the built-in one). */
  intervalDays: number | null;
  projectIntervalDays: number | null;
  effectiveIntervalDays: number;
  intervalSource: ReviewIntervalSource;
  verifications: Verification[];
  /** When a weekly check last compared it with its project's sources (C12.3). */
  checkedAt: string | null;
  /** Members who edit it. */
  canVerify: boolean;
  /** Owners and Admins. */
  canAssign: boolean;
}

/** `PUT …/review`: both as given; null is nobody, and the project's interval. */
export interface UpdateDocumentReviewRequest {
  ownerUserId: string | null;
  intervalDays: number | null;
}

/** `GET|PUT …/projects/{id}/review-settings`. */
export interface ProjectReviewSettings {
  projectId: string;
  intervalDays: number | null;
  defaultIntervalDays: number;
  /** Its documents are checked against its sources once a week (C12.3). */
  weeklyChecks: boolean;
}

/** The longest note a verification keeps. */
export const MAX_VERIFICATION_NOTE_LENGTH = 500;

/** The intervals the pickers offer, in days; any other from 1 to 730 is kept as it is. */
export const REVIEW_INTERVAL_CHOICES: readonly number[] = [7, 14, 30, 60, 90, 180, 365];

/** "Every 30 days", "Every day", "Every year". */
export function intervalLabel(days: number): string {
  if (days === 1) return $localize`Every day`;
  if (days === 7) return $localize`Every week`;
  if (days === 365) return $localize`Every year`;
  return $localize`Every ${days}:days: days`;
}

/** The badge's words for a state. */
export function reviewLabel(review: Pick<DocumentReview, 'state' | 'verifiedAt'>): string {
  switch (review.state) {
    case 'Verified':
      return $localize`:a document's review|:Verified`;
    case 'Due':
      return review.verifiedAt ? $localize`Review due` : $localize`Not verified yet`;
    case 'Overdue':
      return review.verifiedAt ? $localize`Review overdue` : $localize`Not verified yet`;
  }
}
