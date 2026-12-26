import { HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, computed, inject, signal } from '@angular/core';
import type { AssistantSource, AssistantTurn } from '@jagveerllc/platform/assistant';
import { errorMessage } from '@jagveerllc/platform/http';
import { isPublicHref } from '@arxtic/doc-core';
import {
  type Observable,
  Subscription,
  catchError,
  concat,
  defer,
  first,
  ignoreElements,
  repeat,
  tap,
  timer,
} from 'rxjs';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import {
  AssistantApiService,
  type AssistantCitation,
  type AssistantRun,
  type AssistantRunStatus,
} from './assistant-api';

/** How long to wait between reads of a run when its stream isn't available. */
const POLL_MS = 1000;

const STATES: Record<AssistantRunStatus, AssistantTurn['state']> = {
  Running: 'running',
  Succeeded: 'done',
  Failed: 'failed',
  Cancelled: 'stopped',
};

/** A request to the assistant and what came of it, as `<app-assistant>` shows it. */
export interface RunTurn extends AssistantTurn {
  id: number;
  /** Null until the server has started it. */
  runId: string | null;
  /** The run, once it has ended. */
  run: AssistantRun | null;
}

/**
 * A conversation with the assistant (C28, C49). Each turn is a run on the server, followed through its stream until it
 * ends and then read whole. The runs go on when the conversation is closed. The editor's Assistant tab and the Ask page
 * each have one, with their own requests and fields.
 */
export abstract class Conversation<T extends RunTurn> {
  protected readonly api = inject(AssistantApiService);
  private readonly workspaces = inject(WorkspaceService);

  readonly turns = signal<T[]>([]);
  readonly running = computed(() => this.turns().some((turn) => turn.state === 'running'));
  /** The document it is about, or null for the whole workspace. */
  readonly documentId = signal<string | null>(null);

  /** Every request and stream of this conversation. */
  protected following = new Subscription();
  private ids = 0;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.following.unsubscribe());
  }

  /** The turn for a run read from the server, or null when the run belongs to another conversation. */
  protected abstract turnOf(run: AssistantRun): T | null;
  /** A run of this conversation has ended. */
  protected ended(): void {}

  /** Starts over: the next request continues nothing. */
  clear(): void {
    this.following.unsubscribe();
    this.following = new Subscription();
    this.turns.set([]);
  }

  /** Stops the running request. Its stream then ends it. */
  stop(): void {
    const runId = this.turns().find((turn) => turn.state === 'running')?.runId;
    if (runId) this.api.cancel(runId).subscribe({ error: () => undefined });
  }

  has(runId: string): boolean {
    return this.turns().some((turn) => turn.runId === runId);
  }

  protected newTurn(question: string): RunTurn {
    return { id: ++this.ids, question, state: 'running', steps: [], runId: null, run: null };
  }

  /**
   * Adds the turn and starts its run. A 429 that names the person's request still running here (one this page lost, after
   * a reload) shows that one instead.
   */
  protected start(
    turn: T,
    request: Observable<{ runId: string }>,
    started?: (runId: string) => void
  ): void {
    this.turns.update((turns) => [...turns, turn]);
    this.following.add(
      request.subscribe({
        next: ({ runId }) => {
          this.change(turn.id, (t) => ({ ...t, runId }));
          this.follow(turn.id, runId);
          started?.(runId);
        },
        error: (error: unknown) => {
          const running = runningRequest(error, this.documentId());
          if (!running) {
            this.fail(turn.id, error);
            return;
          }
          this.remove(turn.id);
          this.following.add(
            this.api
              .run(running)
              .subscribe({ next: (run) => this.show(run), error: () => undefined })
          );
        },
      })
    );
  }

  /** Adds a run read from the server, and follows it if it still runs. */
  protected show(run: AssistantRun): void {
    const turn = this.has(run.id) ? null : this.turnOf(run);
    if (!turn) return;
    const { id } = turn;
    this.turns.update((turns) => [...turns, { ...turn, runId: run.id }]);
    // The stream replays the steps from the start.
    if (run.status === 'Running') this.follow(id, run.id);
    else this.end(id, run);
  }

  /** The last answered run, which the next request continues. */
  protected lastAnswered(counts: (turn: T) => boolean = () => true): string | null {
    return (
      this.turns()
        .filter((turn) => turn.state === 'done' && counts(turn))
        .at(-1)?.runId ?? null
    );
  }

  protected remove(id: number): void {
    this.turns.update((turns) => turns.filter((turn) => turn.id !== id));
  }

  protected change(id: number, change: (turn: T) => T): void {
    this.turns.update((turns) => turns.map((turn) => (turn.id === id ? change(turn) : turn)));
  }

  private follow(id: number, runId: string): void {
    const stream = this.api.stream(runId).pipe(
      tap((event) => {
        if (event.event === 'step') {
          const step = event.data;
          this.change(id, (turn) => ({ ...turn, steps: [...(turn.steps ?? []), step] }));
        }
      }),
      // No stream (a proxy that buffers, a dropped connection): the run is read until it ends.
      catchError(() => timer(POLL_MS)),
      ignoreElements()
    );
    const end = defer(() => this.api.run(runId)).pipe(
      tap((run) => this.change(id, (turn) => ({ ...turn, steps: run.stepLog }))),
      repeat({ delay: POLL_MS }),
      first((run) => run.status !== 'Running')
    );
    this.following.add(
      concat(stream, end).subscribe({
        next: (run) => {
          this.end(id, run);
          this.ended();
        },
        error: (error: unknown) => this.fail(id, error),
      })
    );
  }

  private end(id: number, run: AssistantRun): void {
    this.change(id, (turn) => ({
      ...turn,
      run,
      state: STATES[run.status],
      steps: run.stepLog,
      answer: run.answer,
      allowedLinks: run.allowedLinks,
      sources: run.citations.map((citation) => this.source(citation)),
      error: run.error,
    }));
  }

  private fail(id: number, error: unknown): void {
    this.change(id, (turn) => ({ ...turn, state: 'failed', error: errorMessage(error) }));
  }

  /** A citation opens its document at the quoted block, or its page elsewhere. */
  private source(citation: AssistantCitation): AssistantSource {
    const { documentId, blockId, url, label, quote, verified } = citation;
    const here = documentId !== null && documentId === this.documentId();
    return {
      label:
        label ||
        (here ? $localize`This document` : documentId ? $localize`Untitled` : citation.key),
      quote,
      unverified: !verified,
      ...(documentId
        ? {
            link: ['/w', this.workspaces.current()?.slug, 'd', documentId],
            ...(blockId ? { queryParams: { block: blockId } } : {}),
          }
        : url && isPublicHref(url)
          ? { href: url }
          : {}),
    };
  }
}

/** The running request a 429 `rate-limited` names (C28.5), when it is about the same thing. */
function runningRequest(error: unknown, documentId: string | null): string | null {
  if (!(error instanceof HttpErrorResponse) || error.status !== 429) return null;
  const body = error.error as { runId?: unknown; documentId?: unknown } | null;
  return typeof body?.runId === 'string' && (body.documentId ?? null) === documentId
    ? body.runId
    : null;
}
