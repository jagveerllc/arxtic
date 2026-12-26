import { Injectable, inject, signal } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import type { SectionInputRequest } from '@/api/sections';
import { SectionsApiService } from '@/core/services/sections-api';
import { SourcesApiService } from '@/core/services/sources-api';
import type {
  AssistantMode,
  AssistantRun,
  SectionProposal,
} from '@/features/assistant/assistant-api';
import { Conversation, type RunTurn } from '@/features/assistant/conversation';
import { LiveSectionsStore } from '../live-sections/live-sections.store';

/** What the Assistant tab does: a draft is made elsewhere, and the Ask page asks the workspace. */
export type PanelMode = Exclude<AssistantMode, 'draft' | 'workspace'>;

/** One request of the conversation. */
export interface EditorTurn extends RunTurn {
  mode: PanelMode;
  /** What the person decided about its suggestion. */
  decided: 'accept' | 'reject' | null;
  /** The proposals made into live sections, and those being made. */
  created: ReadonlySet<number>;
  creating: ReadonlySet<number>;
}

/**
 * The open document's conversation (C28). The editor's page has one, so it outlives the Assistant tab: another tab, or the
 * panel closed and opened again, shows it as it was. Another document starts a new one.
 */
@Injectable()
export class AssistantStore extends Conversation<EditorTurn> {
  private readonly sectionsApi = inject(SectionsApiService);
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly live = inject(LiveSectionsStore);
  private readonly route = inject(ActivatedRoute, { optional: true });

  readonly mode = signal<PanelMode>('ask');
  /** The request being written. */
  readonly draft = signal('');

  /**
   * Web pages proposals had added as sources, by project and address: when a later step fails (the live_sections
   * limit…), trying again uses the source instead of adding the page twice.
   */
  private readonly addedPages = new Map<string, string>();
  /** A draft's run to show once the tab is shown. */
  private draftRun: string | null = null;
  /** Whether the tab has looked for a request of the person's still running on the document (after a reload). */
  private lookedForRunning = false;

  /** Follows the page's document. The same one keeps its conversation (a retry, a reconnect). */
  attach(documentId: string): void {
    if (this.documentId() === documentId) return;
    this.clear();
    this.addedPages.clear();
    this.draft.set('');
    this.mode.set('ask');
    this.documentId.set(documentId);
    this.lookedForRunning = false;
    const drafted = this.route?.snapshot.queryParamMap.get('assistantRun');
    this.draftRun = drafted && /^[0-9a-f-]{36}$/i.test(drafted) ? drafted : null;
  }

  /**
   * The tab is shown. The first time it shows the run that drafted the document (`?assistantRun=`), with its proposals, or
   * the person's request that still runs on it (the page was reloaded meanwhile).
   */
  shown(): void {
    const documentId = this.documentId();
    const { draftRun } = this;
    this.draftRun = null;
    if (!documentId || this.turns().length || (!draftRun && this.lookedForRunning)) return;
    if (!draftRun) this.lookedForRunning = true;
    this.following.add(
      (draftRun ? this.api.run(draftRun) : this.api.running(documentId)).subscribe({
        next: (run) => {
          if (run && (!draftRun || run.createdDocumentId === documentId)) this.show(run);
        },
        error: () => undefined,
      })
    );
  }

  /** Starts a request. An ask continues the last answer about the document. */
  send(mode: PanelMode, prompt: string, selection: string[]): void {
    const documentId = this.documentId();
    if (!documentId || this.running()) return;
    const previousRunId =
      mode === 'ask' ? this.lastAnswered((t) => t.mode === 'ask' || t.mode === 'check') : null;
    this.start(
      this.editorTurn(prompt, mode),
      this.api.ask(documentId, {
        mode,
        prompt,
        ...(mode === 'refine' ? { selection: { blocks: selection } } : {}),
        ...(previousRunId ? { previousRunId } : {}),
      })
    );
  }

  /** Sends a request that failed again, for what is selected now. */
  retry(turn: EditorTurn, selection: string[]): void {
    this.remove(turn.id);
    this.send(turn.mode, turn.question, selection);
  }

  /** Accepts or rejects the turn's suggestion. The message about it has Undo, and then it waits here again. */
  async decide(turn: EditorTurn, action: 'accept' | 'reject'): Promise<void> {
    const suggestion = this.live.suggestion(turn.run?.suggestionId);
    if (suggestion && (await this.live.resolve(suggestion, action)))
      this.change(turn.id, (t) => ({ ...t, decided: action }));
  }

  async createSection(turn: EditorTurn, index: number, proposal: SectionProposal): Promise<void> {
    const documentId = this.documentId();
    const projectId = this.live.document()?.projectId;
    if (!documentId || !projectId) return;
    this.change(turn.id, (t) => ({ ...t, creating: new Set([...t.creating, index]) }));
    try {
      const inputs: SectionInputRequest[] = [];
      for (const source of proposal.sources) {
        const page = `${projectId} ${source.url}`;
        const sourceId = source.sourceId ?? this.addedPages.get(page);
        if (sourceId) {
          inputs.push({ kind: 'Source', sourceId });
        } else if (source.url) {
          // A web page nobody added yet: the person's own source, through the normal API (checks and guards apply).
          const created = await firstValueFrom(
            this.sourcesApi.create(projectId, {
              connectorType: 'WebPage',
              name: sourceName(source.url),
              connectionConfig: JSON.stringify({ url: source.url }),
            })
          );
          inputs.push({ kind: 'Source', sourceId: created.id });
          this.addedPages.set(page, created.id);
        }
      }
      await firstValueFrom(
        this.sectionsApi.create(documentId, {
          title: proposal.title,
          instruction: proposal.instruction,
          mode: proposal.mode,
          inputs,
          ...(proposal.blocks.length > 0 ? { placement: { wrapBlocks: proposal.blocks } } : {}),
        })
      );
      this.change(turn.id, (t) => ({ ...t, created: new Set([...t.created, index]) }));
    } catch {
      // Shown by the error interceptor (an invalid web address, the live_sections limit…).
    } finally {
      this.change(turn.id, (t) => {
        const creating = new Set(t.creating);
        creating.delete(index);
        return { ...t, creating };
      });
    }
  }

  protected override turnOf(run: AssistantRun): EditorTurn | null {
    if (run.mode === 'workspace') return null;
    return this.editorTurn(run.prompt, run.mode === 'draft' ? 'ask' : run.mode);
  }

  protected override ended(): void {
    void this.live.loadSuggestions();
  }

  private editorTurn(question: string, mode: PanelMode): EditorTurn {
    return {
      ...this.newTurn(question),
      mode,
      decided: null,
      created: new Set(),
      creating: new Set(),
    };
  }
}

/** A name for a new web page source: its address's host. */
function sourceName(url: string): string {
  try {
    return new URL(url).host || url;
  } catch {
    return url;
  }
}
