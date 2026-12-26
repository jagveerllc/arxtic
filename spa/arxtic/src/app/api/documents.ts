/**
 * Documents API types (CONTRACTS C12): `/api/workspaces/{slug}/documents`, `search`, versions and
 * files. Dates are ISO strings; enums are PascalCase strings.
 */
import type { DocumentReview } from './reviews';
import type { Weekday } from './sections';

/** A person, as documents show them. */
export interface UserRef {
  id: string;
  name: string;
}

/**
 * What the caller may do with a document, each level with all of the ones before it. Suggest changes the text only as
 * suggestions of their own; a trashed document is View.
 */
export type DocumentAccess = 'View' | 'Comment' | 'Suggest' | 'Edit';

/** A document in a list. `changesWaiting` and `staleSections` stay 0 until live sections exist. */
export interface DocumentSummary {
  id: string;
  projectId: string;
  title: string;
  updatedAt: string;
  lastEditedAt: string | null;
  lastEditedBy: UserRef | null;
  liveSectionCount: number;
  changesWaiting: number;
  staleSections: number;
  /** Set while the document is in the trash. */
  deletedAt: string | null;
  /** The template it was made from. */
  templateKey: string | null;
  /** Only the people it is shared with, and the workspace's Owners and Admins, can open it (C16.9). */
  restricted: boolean;
  /** Its review (C12.2): null unless someone owns or verified it. */
  review?: DocumentReview | null;
}

/**
 * One document: C12's `Document`. Named `DocumentDetail` here so it doesn't hide the DOM's global `Document`
 * type in the files that import it.
 */
export interface DocumentDetail extends DocumentSummary {
  brief: string | null;
  createdBy: UserRef;
  createdAt: string;
  access: DocumentAccess;
  /** Only from `POST documents/import` of a Word file: what it left out (at most 20, CONTRACTS C24.1). */
  warnings?: string[];
  /** Only from `POST documents` with a template: the sources it made, an inbound email source with its address (C14). */
  createdSources?: TemplateCreatedSource[];
}

/** A source a template made for one of its slots. */
export interface TemplateCreatedSource {
  slot: string;
  sourceId: string;
  name: string;
  connectorType: string;
  inboundAddress: string | null;
}

/**
 * Initial content of a new document. Omitted, the document starts empty. Templates come with live sections; their
 * rhythms use `timezone` (IANA; UTC when omitted, an unknown zone is 400, CONTRACTS C14).
 */
export type CreateDocumentContent =
  | { markdown: string }
  | { templateKey: string; inputs?: Record<string, unknown>; timezone?: string };

/** `POST documents`. */
export interface CreateDocumentRequest {
  projectId: string;
  title: string;
  content?: CreateDocumentContent;
}

/** `PUT documents/{id}`. Omitted fields stay as they are; an empty `brief` clears it. */
export interface UpdateDocumentRequest {
  title?: string;
  brief?: string;
  projectId?: string;
  /** What the person started from: 409 `document-changed`, with the `current` value, when it is another by now. */
  previousTitle?: string;
  previousBrief?: string;
}

/** `GET documents` filters. */
export interface DocumentListParams {
  projectId?: string;
  /** Title contains (case-insensitive). */
  q?: string;
  /** The trash instead of everything else. */
  deleted?: boolean;
  /** Only the first this many (1 to 200); all when left out. */
  limit?: number;
}

/** A search result. `snippetHtml` may only contain `<mark>` tags; render it with {@link snippetParts}. */
export interface SearchHit {
  documentId: string;
  projectId: string;
  title: string;
  snippetHtml: string;
  updatedAt: string;
}

export interface SearchResults {
  hits: SearchHit[];
  /** What was searched for instead, when the words asked for are in no document. */
  corrected: string | null;
}

/** What narrows a search. */
export interface SearchFilters {
  projectId?: string;
  /** Who edited the document last. */
  editedBy?: string;
  editedAfter?: string;
  /** Only documents with changes the person may decide on. */
  waiting?: true;
}

/** A saved state of a document in its history. */
export interface Version {
  id: string;
  number: number;
  reason: string;
  name: string | null;
  summary: string | null;
  createdAt: string;
  editors: UserRef[];
  suggestionId: string | null;
}

/** When a document's weekly report is made, and who gets it (C12.4). */
export interface WeeklyReportRequest {
  weekday: Weekday;
  /** HH:mm in `timezone`. */
  time: string;
  timezone: string;
  /** The ids of members who can open the document. */
  readers: string[];
}

export interface WeeklyReportDetail {
  report: (WeeklyReportRequest & { nextAt: string }) | null;
  /** The members it can go to. */
  people: UserRef[];
  you: string;
  lastReportAt: string | null;
}

/** An uploaded file (`POST files`). */
export interface FileRef {
  id: string;
  url: string;
  name: string;
  contentType: string;
  size: number;
}

/** The largest Markdown `POST documents` accepts, in characters (the API's validator). */
export const MAX_MARKDOWN_LENGTH = 1_000_000;

/** The longest document title the API accepts. */
export const MAX_TITLE_LENGTH = 200;

/** `PUT documents/{id}/star` (CONTRACTS C12.1): the caller's star, and when they starred it. */
export interface DocumentStar {
  documentId: string;
  starredAt: string;
}

/** `POST documents/{id}/duplicate` (C12): the original's project and "Copy of …" when left out. */
export interface DuplicateDocumentRequest {
  projectId?: string;
  title?: string;
}

/** The title a duplicate gets unless it's named: "Copy of" and the original's, cut as the API cuts it. */
export function copyTitle(title: string): string {
  return $localize`Copy of ${title.trim() || $localize`Untitled`}:title:`
    .slice(0, MAX_TITLE_LENGTH)
    .trimEnd();
}

/** One run of a search snippet: plain text, highlighted or not. */
export interface SnippetPart {
  text: string;
  mark: boolean;
}

const ENTITIES: Record<string, string> = {
  amp: '&',
  lt: '<',
  gt: '>',
  quot: '"',
  apos: "'",
  nbsp: ' ',
};

/**
 * Splits a search snippet into text runs, highlighted where the server put `<mark>…</mark>`. Everything else is
 * treated as text (entities decoded, any other tag dropped), so the snippet is rendered with interpolation and never
 * as HTML.
 */
export function snippetParts(html: string | null | undefined): SnippetPart[] {
  const parts: SnippetPart[] = [];
  let mark = false;
  for (const token of (html ?? '').split(/(<\/?mark\s*>)/i)) {
    if (/^<mark\s*>$/i.test(token)) {
      mark = true;
    } else if (/^<\/mark\s*>$/i.test(token)) {
      mark = false;
    } else {
      const text = decodeEntities(token.replace(/<[^>]*>?/g, ''));
      if (text) {
        parts.push({ text, mark });
      }
    }
  }
  return parts;
}

function decodeEntities(text: string): string {
  return text.replace(/&(#x[0-9a-f]+|#\d+|[a-z]+);/gi, (entity, body: string) => {
    if (body[0] === '#') {
      const code =
        body[1] === 'x' || body[1] === 'X'
          ? parseInt(body.slice(2), 16)
          : parseInt(body.slice(1), 10);
      return Number.isFinite(code) && code > 0 && code <= 0x10ffff
        ? String.fromCodePoint(code)
        : entity;
    }
    return ENTITIES[body.toLowerCase()] ?? entity;
  });
}

// ---- Word files (CONTRACTS C24): converted by the server, never in the browser ----

/** A Word file's media type. */
export const DOCX_TYPE = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';

/** What a file picker accepts for a Word file. */
export const DOCX_ACCEPT = `.docx,${DOCX_TYPE}`;

/** Whether a chosen file is a Word file, by its name or type (the server checks its bytes). */
export function isWordFile(file: Pick<File, 'name' | 'type'>): boolean {
  return /\.docx$/i.test(file.name) || file.type === DOCX_TYPE;
}

/** What a Word import left out, as one message; null when nothing was. */
export function importWarnings(warnings: readonly string[] | undefined): string | null {
  if (!warnings?.length) return null;
  const shown = warnings.slice(0, 3).join(' ');
  return warnings.length > 3
    ? $localize`${shown}:messages: (and ${warnings.length - 3}:count: more)`
    : shown;
}
