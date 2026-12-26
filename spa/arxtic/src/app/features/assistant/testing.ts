/** An assistant the test plays, and its runs. Not imported by application code. */
import { HttpErrorResponse } from '@angular/common/http';
import { Observable, Subject, of, throwError } from 'rxjs';
import type {
  AssistantCitation,
  AssistantEvent,
  AssistantRequest,
  AssistantRun,
  RecentQuestion,
  WorkspaceQuestionRequest,
} from './assistant-api';

export const RUN = '11111111-1111-4111-8111-111111111111';
export const RUN_2 = '22222222-2222-4222-8222-222222222222';

export function testRun(overrides: Partial<AssistantRun> = {}): AssistantRun {
  return {
    id: RUN,
    mode: 'ask',
    status: 'Succeeded',
    prompt: 'What does Starter cost?',
    documentId: null,
    answer: 'Starter costs **$12**.',
    citations: [],
    suggestionId: null,
    edits: null,
    createdDocumentId: null,
    proposals: [],
    steps: 1,
    stepLog: [{ tool: 'read_document', label: 'Reading the document' }],
    error: null,
    previousRunId: null,
    projectId: null,
    createdAt: '2026-12-10T00:00:00Z',
    completedAt: '2026-12-10T00:00:04Z',
    allowedLinks: [],
    ...overrides,
  };
}

export function testCited(overrides: Partial<AssistantCitation> = {}): AssistantCitation {
  return {
    key: 's1',
    quote: 'Starter is $12',
    verified: true,
    label: null,
    sourceId: null,
    documentId: null,
    blockId: null,
    url: null,
    ...overrides,
  };
}

/** The refusal that names the person's request still running. */
export const stillRunning = (runId: string, documentId?: string) =>
  new HttpErrorResponse({ status: 429, error: { type: 'rate-limited', runId, documentId } });

export class FakeAssistantApi {
  readonly asks: (AssistantRequest | WorkspaceQuestionRequest)[] = [];
  readonly cancels: string[] = [];
  readonly runs = new Map<string, AssistantRun>();
  readonly streams = new Map<string, Subject<AssistantEvent>>();
  /** What the next requests answer, in order; then the run {@link RUN}. */
  readonly answers: Observable<{ runId: string }>[] = [];
  recent: RecentQuestion[] = [];
  /** The person's request still running on the document, and how often it was asked for. */
  inProgress: AssistantRun | null = null;
  runningReads = 0;

  ask(_documentId: string, request: AssistantRequest) {
    return this.askWorkspace(request);
  }

  askWorkspace(request: AssistantRequest | WorkspaceQuestionRequest) {
    this.asks.push(request);
    return this.answers.shift() ?? of({ runId: RUN });
  }

  recentQuestions() {
    return of(this.recent);
  }

  running() {
    this.runningReads++;
    return of(this.inProgress);
  }

  run(id: string) {
    const found = this.runs.get(id);
    return found ? of(found) : throwError(() => new HttpErrorResponse({ status: 404 }));
  }

  stream(id: string) {
    const stream = new Subject<AssistantEvent>();
    this.streams.set(id, stream);
    return stream;
  }

  cancel(id: string) {
    this.cancels.push(id);
    return of(undefined);
  }

  step(id: string, label: string): void {
    this.streams.get(id)!.next({ event: 'step', data: { tool: 'read_document', label } });
  }

  /** The run's stream ends. Reading it then gives `result`. */
  finish(id: string, result: AssistantRun): void {
    this.runs.set(id, result);
    const stream = this.streams.get(id)!;
    stream.next({ event: 'done', data: { status: result.status } });
    stream.complete();
  }
}
