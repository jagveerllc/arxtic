import { Injectable, signal } from '@angular/core';
import { EMPTY, catchError, expand, take, toArray } from 'rxjs';
import type { AssistantRun, RecentQuestion } from '@/features/assistant/assistant-api';
import { Conversation, type RunTurn } from '@/features/assistant/conversation';

/** One question of the conversation. */
export interface AskTurn extends RunTurn {
  /** The project it was limited to. */
  projectId: string | null;
}

/** How many questions a conversation opened from a link shows. */
const MAX_CHAIN = 5;

/**
 * The Ask page's conversation (C49.4, C49.7). A question names the last answered one, so the model sees the earlier
 * turns.
 */
@Injectable()
export class AskStore extends Conversation<AskTurn> {
  /** The person's own latest questions to the workspace (null until loaded). */
  readonly recent = signal<RecentQuestion[] | null>(null);

  loadRecent(): void {
    this.api.recentQuestions().subscribe({
      next: (recent) => this.recent.set(recent),
      error: () => this.recent.set([]),
    });
  }

  /** Asks, continuing the conversation. `started` gets the run's ID. */
  ask(question: string, projectId: string | null, started?: (runId: string) => void): void {
    if (this.running()) return;
    const previousRunId = this.lastAnswered();
    this.start(
      { ...this.newTurn(question), projectId },
      this.api.askWorkspace({
        question,
        ...(projectId ? { projectId } : {}),
        ...(previousRunId ? { previousRunId } : {}),
      }),
      started
    );
  }

  /** Asks a question that failed again. */
  retry(turn: AskTurn, started?: (runId: string) => void): void {
    this.remove(turn.id);
    this.ask(turn.question, turn.projectId, started);
  }

  /**
   * Opens a question from a link or the recent list with the ones it followed, oldest first. `missing` is called when it
   * can't be read (not the person's, gone).
   */
  open(runId: string, missing?: () => void): void {
    this.clear();
    this.following.add(
      this.api
        .run(runId)
        .pipe(
          expand((run) =>
            run.previousRunId
              ? this.api.run(run.previousRunId).pipe(catchError(() => EMPTY))
              : EMPTY
          ),
          take(MAX_CHAIN),
          toArray()
        )
        .subscribe({
          next: (runs) => {
            for (const run of runs.reverse()) this.show(run);
            if (!this.turns().length) missing?.();
          },
          error: () => missing?.(),
        })
    );
  }

  protected override turnOf(run: AssistantRun): AskTurn | null {
    return run.mode === 'workspace'
      ? { ...this.newTurn(run.prompt), projectId: run.projectId }
      : null;
  }
}
