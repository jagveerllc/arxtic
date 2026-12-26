import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import { EventStreams } from '@jagveerllc/platform/http';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { quiet, workspaceApiUrl } from '@/core/services/api-url';
import { AiModelChoice } from '@jagveerllc/platform/shell';

/** What the assistant is asked to do (C28.1); `workspace` is a question to the whole workspace (C49). */
export type AssistantMode = 'ask' | 'refine' | 'draft' | 'suggest_sections' | 'check' | 'workspace';

export type AssistantRunStatus = 'Running' | 'Succeeded' | 'Failed' | 'Cancelled';

/**
 * A citation in an answer (C28.3): the key the model used (`s1`, `d1` or a block ID), the quote, and whether the
 * quote was found in what the request read. `label` names the source or document.
 */
export interface AssistantCitation {
  key: string;
  quote: string;
  verified: boolean;
  label: string | null;
  sourceId: string | null;
  documentId: string | null;
  blockId: string | null;
  url: string | null;
}

/** A source of a proposed live section: an existing source, or a web page to add. */
export interface ProposalSource {
  sourceId: string | null;
  url: string | null;
}

/** A live section the assistant proposes (C28.5 `SectionProposal`): only a proposal until the person creates it. */
export interface SectionProposal {
  title: string;
  instruction: string;
  mode: 'KeepCurrent' | 'AddItems' | 'Watch';
  blocks: string[];
  sources: ProposalSource[];
}

/** What became of one proposed edit that didn't go in as asked. */
export interface AssistantEditNote {
  edit: number;
  block: string;
  outcome: 'dropped' | 'flagged' | 'conflict';
  reason: string;
}

export interface AssistantEditOutcome {
  proposed: number;
  applied: number;
  notes: AssistantEditNote[];
}

export interface AssistantStepEntry {
  tool: string;
  label: string;
}

/** `GET assistant/runs/{id}` (C28.5 `AssistantRun`, with the steps, edit notes and error the panel shows). */
export interface AssistantRun {
  id: string;
  mode: AssistantMode;
  status: AssistantRunStatus;
  prompt: string;
  documentId: string | null;
  answer: string | null;
  citations: AssistantCitation[];
  suggestionId: string | null;
  edits: AssistantEditOutcome | null;
  createdDocumentId: string | null;
  proposals: SectionProposal[];
  steps: number;
  stepLog: AssistantStepEntry[];
  error: string | null;
  previousRunId: string | null;
  /** A draft's project, or the project a question to the workspace was limited to. */
  projectId: string | null;
  createdAt: string;
  completedAt: string | null;
  /** The only addresses the answer may link to (C28.3); every other link shows as text. */
  allowedLinks: string[];
  /** The model the run used (C51), when it has started. */
  model?: string | null;
}

/** `POST documents/{id}/assistant`. */
export interface AssistantRequest {
  mode: Exclude<AssistantMode, 'draft' | 'workspace'>;
  prompt: string;
  selection?: { blocks: string[] };
  sourceIds?: string[];
  previousRunId?: string;
  /** An offered model (C51); absent: the default. The service adds the person's choice. */
  model?: string;
}

/** `POST assistant` (a draft in a project). */
export interface DraftRequest {
  mode: 'draft';
  prompt: string;
  projectId: string;
  sourceIds?: string[];
  /** An offered model (C51); absent: the default. The service adds the person's choice. */
  model?: string;
}

/** `POST ask` (C49.4): a question to the workspace, optionally about one project, or a follow-up of an earlier one. */
export interface WorkspaceQuestionRequest {
  question: string;
  projectId?: string;
  previousRunId?: string;
  /** An offered model (C51); absent: the default. The service adds the person's choice. */
  model?: string;
}

/** `GET ask/recent` (C49.4): one of the person's own latest questions to the workspace. */
export interface RecentQuestion {
  runId: string;
  question: string;
  projectId: string | null;
  previousRunId: string | null;
  status: AssistantRunStatus;
  createdAt: string;
}

/** The stream's events (C28.5); `done` is the last. */
export type AssistantEvent =
  | { event: 'step'; data: AssistantStepEntry }
  | { event: 'document'; data: { documentId: string } }
  | { event: 'answer'; data: { markdown: string; citations: AssistantCitation[] } }
  | {
      event: 'suggestion';
      data: { suggestionId: string | null; edits: AssistantEditOutcome | null };
    }
  | { event: 'sections'; data: { proposals: SectionProposal[] } }
  | { event: 'failed'; data: { message: string } }
  | { event: 'done'; data: { status: AssistantRunStatus } };

/** The longest prompt the server takes (C28.2). */
export const MAX_PROMPT = 4000;
/** The most blocks a selection may hold (C28.2). */
export const MAX_SELECTION = 40;

/**
 * The assistant's routes (C28.5) in the current workspace. A conversation shows why a request didn't start.
 */
@Injectable({ providedIn: 'root' })
export class AssistantApiService {
  private readonly http = inject(HttpClient);
  private readonly streams = inject(EventStreams);
  private readonly workspaces = inject(WorkspaceService);
  private readonly models = inject(AiModelChoice);

  private base(): string {
    return workspaceApiUrl(this.workspaces.current()?.slug);
  }

  /** The request with the person's model (C51) when it isn't the default and the request names none. */
  private withModel<T extends { model?: string }>(request: T): T {
    const model = request.model ?? this.models.requested();
    return model ? { ...request, model } : request;
  }

  ask(documentId: string, request: AssistantRequest): Observable<{ runId: string }> {
    return this.http.post<{ runId: string }>(
      `${this.base()}/documents/${encodeURIComponent(documentId)}/assistant`,
      this.withModel(request),
      { context: quiet() }
    );
  }

  draft(request: DraftRequest): Observable<{ runId: string }> {
    return this.http.post<{ runId: string }>(`${this.base()}/assistant`, this.withModel(request));
  }

  /** Asks the workspace (C49.4); the run is followed like any other (`run`, `stream`, `cancel`). */
  askWorkspace(request: WorkspaceQuestionRequest): Observable<{ runId: string }> {
    return this.http.post<{ runId: string }>(`${this.base()}/ask`, this.withModel(request), {
      context: quiet(),
    });
  }

  /** The person's own latest questions to the workspace, newest first (at most 20). Quiet: the list is a convenience. */
  recentQuestions(): Observable<RecentQuestion[]> {
    return this.http.get<RecentQuestion[]>(`${this.base()}/ask/recent`, { context: quiet() });
  }

  /**
   * The person's own request still running on the document, or null (204): what a panel opened after a reload
   * follows again.
   */
  running(documentId: string): Observable<AssistantRun | null> {
    return this.http.get<AssistantRun | null>(`${this.base()}/assistant/running`, {
      params: { documentId },
    });
  }

  run(runId: string): Observable<AssistantRun> {
    return this.http.get<AssistantRun>(
      `${this.base()}/assistant/runs/${encodeURIComponent(runId)}`
    );
  }

  cancel(runId: string): Observable<void> {
    return this.http.post<void>(
      `${this.base()}/assistant/runs/${encodeURIComponent(runId)}/cancel`,
      null
    );
  }

  /** The run's events until `done`, from its start. When it can't be followed, the caller reads the run instead. */
  stream(runId: string): Observable<AssistantEvent> {
    return this.streams.follow<AssistantEvent>(
      `${this.base()}/assistant/runs/${encodeURIComponent(runId)}/stream`
    );
  }
}
