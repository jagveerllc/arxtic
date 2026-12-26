/**
 * Live sections API types (CONTRACTS C11, C12, C14): sections, their runs and progress, suggestions,
 * and templates. Dates are ISO strings; enums are PascalCase strings.
 */
import type { SuggestionChange } from '@arxtic/doc-core';
import type { DocumentSummary, UserRef } from './documents';
import type { ConnectorType } from './types';

/** What a section does when its inputs change. */
export type SectionMode = 'KeepCurrent' | 'AddItems' | 'Watch';

/** Whether changes wait for a person or are applied at once (with guardrails). */
export type ChangesMode = 'AskFirst' | 'ApplyAutomatically';

export type RhythmKind = 'OnChange' | 'Daily' | 'Weekly';

export type Weekday =
  'Monday' | 'Tuesday' | 'Wednesday' | 'Thursday' | 'Friday' | 'Saturday' | 'Sunday';

/** When a section with changed inputs runs. `time` is `HH:mm` (Daily, Weekly); `timezone` an IANA id. */
export interface Rhythm {
  kind: RhythmKind;
  time?: string | null;
  weekday?: Weekday | null;
  timezone: string;
}

export type AddPosition = 'Top' | 'Bottom';

/** Active, Paused (no scheduled runs; Update now still works) or Detached (its node left the document). */
export type SectionStatus = 'Active' | 'Paused' | 'Detached';

/** What the section header shows (C11): `KeptAsWritten` after a reject or "Keep as it is", until a source changes again. */
export type SectionState =
  | 'UpToDate'
  | 'KeptAsWritten'
  | 'UpdateDue'
  | 'WaitingOnInput'
  | 'ChangesWaiting'
  | 'Stale'
  | 'CannotCheck'
  | 'NotFilled'
  | 'Running'
  | 'Failing';

/** A source or an upstream section the section reads, with its current name. */
export interface SectionInput {
  kind: 'Source' | 'Section';
  sourceId?: string | null;
  sectionId?: string | null;
  name: string;
  enabled: boolean;
}

/** `GET sections/{sid}`, `GET documents/{id}/sections`. */
export interface LiveSection {
  id: string;
  documentId: string;
  title: string;
  instruction: string;
  mode: SectionMode;
  changes: ChangesMode;
  rhythm: Rhythm;
  addPosition: AddPosition;
  status: SectionStatus;
  state: SectionState;
  /** Why it is in that state, when it needs a reason. */
  stateReason: string | null;
  /** When a change of its inputs that hasn't been written yet is due to run. */
  nextRunAt: string | null;
  inputs: SectionInput[];
  /** When the last of its sources was read; null while one never was, or it reads none. */
  checkedAt: string | null;
  lastChangedAt: string | null;
  pendingSuggestionIds: string[];
  /** The AI model chosen for the section (C51), or null for the server's default. */
  model?: string | null;
}

/** An input as requests give it: a source or an upstream section; enabled unless `enabled` is false. */
export interface SectionInputRequest {
  kind: 'Source' | 'Section';
  sourceId?: string;
  sectionId?: string;
  enabled?: boolean;
}

/**
 * Where a new section goes: around top-level blocks, after a block, or (`clientInserted`) the editor inserts the
 * node itself once it has the ID, the "Keep this current" flow. None puts it at the end.
 */
export type SectionPlacement =
  { wrapBlocks: string[] } | { afterBlock: string } | { clientInserted: true };

/** `POST documents/{id}/sections`. Omitted settings get their defaults (Keep current, Ask first, On change, Top). */
export interface CreateSectionRequest {
  title?: string;
  instruction?: string;
  mode?: SectionMode;
  changes?: ChangesMode;
  rhythm?: Rhythm;
  addPosition?: AddPosition;
  inputs?: SectionInputRequest[];
  placement?: SectionPlacement;
  /** An offered AI model (C51); absent: the server's default. */
  model?: string;
}

/** `PUT sections/{sid}`. Omitted fields stay as they are; `inputs` replaces every input. */
export interface UpdateSectionRequest {
  title?: string;
  instruction?: string;
  mode?: SectionMode;
  changes?: ChangesMode;
  rhythm?: Rhythm;
  addPosition?: AddPosition;
  inputs?: SectionInputRequest[];
  status?: 'Active' | 'Paused';
  /** An offered AI model (C51), or an empty string for the server's default; applies from the next run. */
  model?: string;
}

/**
 * `POST sections/{sid}/run` (202). `followUp`: the section was already running, so another run was recorded to
 * follow it; `jobId` is the running job (C11).
 */
export interface RunRequested {
  jobId: string;
  followUp?: boolean;
}

export type RunTrigger =
  | 'Schedule'
  | 'SourceChange'
  | 'UpstreamChange'
  | 'SettingsChange'
  | 'Manual'
  | 'FirstFill'
  | 'Webhook';

/** Job stream events (`GET /api/jobs/{jobId}/stream`, C11), in the order a run goes through them; `running` for other jobs. */
export type JobEvent =
  | 'queued'
  | 'checking_sources'
  | 'calling_llm'
  | 'applying'
  | 'running'
  | 'succeeded'
  | 'no_change'
  | 'skipped'
  | 'failed';

/** One event of a job's stream. The last one says how it ended. */
export interface JobUpdate {
  event: JobEvent;
  data: {
    jobId: string;
    kind: string;
    sectionId: string | null;
    runId: string | null;
    suggestionId: string | null;
    message: string | null;
    /** For a job that counts what it does (an archive's, C48.5). */
    progress: { done: number; total: number } | null;
  };
}

export type SuggestionAuthorKind = 'Section' | 'Assistant' | 'Agent' | 'Person';

export type SuggestionStatus =
  'Pending' | 'Accepted' | 'Rejected' | 'PartiallyAccepted' | 'Superseded' | 'Orphaned';

/** The source excerpt behind an edit. `verified`: the quote was found in the source's text. */
export interface Citation {
  sourceId: string | null;
  sectionId: string | null;
  name: string;
  quote: string;
  url: string | null;
  fetchedAt: string | null;
  verified: boolean;
  /** It says something else than the edit, which follows a source listed before it. */
  disagrees?: boolean;
}

/**
 * One edit of a suggestion. `Flagged` edits carry `reasons` (C8: `NoCitation`, `CitationNotFound`,
 * `UnsupportedNumber`, `HiddenCharacters`, `UnsupportedLink`, `SourcesDisagree`, and the guardrails'); `Conflict` edits
 * couldn't be applied to the document.
 */
export interface SuggestionEdit {
  block: string;
  op: string;
  verdict: 'Ok' | 'Flagged';
  reasons: string[];
  citations: Citation[];
  status: 'Pending' | 'Accepted' | 'Rejected' | 'Conflict';
  /** The document blocks it changed: its target, or those it inserted. */
  blocks: string[];
  /** Why a `Conflict` edit couldn't be applied (C3). */
  conflictReason: string | null;
}

/** Why someone rejected a live section's change, if they said: its next run is told. */
export type RejectReason = 'Wrong' | 'NotRelevant' | 'SourceWrong' | 'KeepWording';

/** A suggested change. `blocks` are the document blocks where it waits. */
export interface Suggestion {
  id: string;
  documentId: string;
  sectionId: string | null;
  author: { kind: SuggestionAuthorKind; userId: string | null; name: string };
  summary: string;
  status: SuggestionStatus;
  createdAt: string;
  resolvedAt: string | null;
  resolvedBy: UserRef | null;
  edits: SuggestionEdit[];
  blocks: string[];
  rejectReason?: RejectReason | null;
  /** How many other documents show its section, whole or as a live value: they change with it. */
  alsoShownIn?: number;
}

/** A change on the review page: a suggestion, where it is, and what it changes there (doc-core's `suggestionChanges`). */
export interface WaitingChange {
  document: { id: string; title: string; projectId: string };
  section: { id: string; title: string } | null;
  suggestion: Suggestion;
  changes: SuggestionChange[];
}

/** `GET review`: how many changes wait in the workspace, and the first of them. */
export interface WaitingChanges {
  total: number;
  changes: WaitingChange[];
}

/** Where something listed for the whole workspace is. */
export interface SectionPlace {
  document: WaitingChange['document'];
  section: { id: string; title: string };
}

/** `GET health`: what keeps the workspace's documents from staying current, at most 100 of each kind. */
export interface Health {
  /** Sources that can't be read, with the live sections that read them. */
  sources: {
    id: string;
    name: string;
    type: ConnectorType;
    projectId: string;
    reason: string | null;
    lastReadAt: string | null;
    readBy: SectionPlace[];
  }[];
  sections: (SectionPlace & {
    state: Extract<SectionState, 'Failing' | 'Stale' | 'NotFilled' | 'CannotCheck'>;
    reason: string | null;
  })[];
  /** Overdue for review, or with live sections and nobody who reviews them. */
  documents: DocumentSummary[];
}

/** A template's live section, as the gallery shows it. */
export interface TemplateSection {
  ref: string;
  title: string;
  mode: SectionMode;
}

/**
 * A source a template needs: pick an existing one, or give the connector config `fields` for a new one (none, for a
 * connector that needs no settings). `hint` says what the slot wants, for the form. `sameAs` names an earlier slot
 * whose field values this one usually takes (the same repository): the form reuses them unless told otherwise.
 */
export interface TemplateSlot {
  slot: string;
  label: string;
  connector: ConnectorType;
  fields: string[];
  hint: string | null;
  sameAs?: string | null;
  /** It can be left out: the document then goes without what reads only this. */
  optional?: boolean;
  /** A workspace template's field values, from the source it was made from: the form starts with them (C14.1). */
  defaults?: Record<string, string> | null;
  /** The source a workspace template's slot was made from: the form picks it when the project has it (C14.1). */
  sourceId?: string | null;
}

/**
 * `GET templates` (C14, C44). `requires` is the connectors its slots use; `available` is false when this server hasn't
 * set up one of them, and the gallery shows it disabled.
 */
export interface TemplateSummary {
  key: string;
  name: string;
  description: string;
  sections: TemplateSection[];
  inputs: TemplateSlot[];
  requires: ConnectorType[];
  available: boolean;
  /** The `templateKey` of its sample: the same kind of document with real text, which needs no inputs. */
  sample?: string | null;
  /** Built in, or made in this workspace from a document (C14.1); built in when left out. */
  scope?: 'BuiltIn' | 'Workspace';
  /** A workspace template's id, maker and time; whether this person may rename or delete it. */
  id?: string | null;
  createdBy?: UserRef | null;
  createdAt?: string | null;
  canManage?: boolean;
  /** The answer to saving one: how many section inputs it couldn't keep (sections of other documents). */
  leftOut?: number | null;
}

/** `POST documents/{id}/template` and `PUT templates/{id}` (C14.1). */
export interface WorkspaceTemplateRequest {
  name: string;
  description?: string;
}

/** The longest name and description of a workspace template. */
export const MAX_TEMPLATE_NAME_LENGTH = 100;
export const MAX_TEMPLATE_DESCRIPTION_LENGTH = 500;

/** How a create-from-template request fills a slot: an existing source, or a new one. */
export type TemplateSlotInput =
  { sourceId: string } | { connector: ConnectorType; config: Record<string, string> };

/** The longest section title and instruction the API accepts, and how many inputs a section reads. */
export const MAX_SECTION_TITLE_LENGTH = 200;
export const MAX_INSTRUCTION_LENGTH = 2000;
export const MAX_SECTION_INPUTS = 20;

/** Problem types the live section routes answer (C12). */
export const SECTION_PROBLEMS = {
  detached: 'section-detached',
  resolved: 'suggestion-resolved',
  undoExpired: 'undo-expired',
  invalidPatch: 'invalid-patch',
  collabUnavailable: 'collab-unavailable',
  cycle: 'dependency-cycle',
  documentConflict: 'document-conflict',
} as const;
