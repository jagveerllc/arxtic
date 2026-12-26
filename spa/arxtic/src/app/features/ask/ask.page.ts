import {
  Component,
  afterNextRender,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Assistant, TurnDetails } from '@jagveerllc/platform/assistant';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { MAX_PROMPT } from '@/features/assistant/assistant-api';
import { ProjectsStore } from '@/features/projects/projects.store';
import { AskStore } from './ask.store';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * Ask your workspace (`/w/:slug/ask`, C49.7): a question answered from the documents of the workspace (or one project)
 * that the person can open. Each source opens its document at the quoted block.
 *
 * The URL: `?q=` fills the box (with `&ask=1`, from the palette or the search page, it is asked at once), `?project=`
 * limits it, and once a question starts the URL becomes `?run=<id>`, so a reload or Back shows that conversation
 * without asking again.
 *
 * Members only: Viewers see why they can't ask, and so does a plan without `ai` or a server with it off.
 */
@Component({
  selector: 'app-ask-page',
  imports: [Assistant, RelativeTimePipe, RouterLink, TurnDetails],
  providers: [AskStore],
  host: { class: 'mx-auto flex h-full w-full max-w-3xl flex-col' },
  template: `
    <header class="px-4 pt-6 pb-2 sm:pt-10">
      <h1 i18n class="page-title">Ask your workspace</h1>
      <p i18n class="page-subtitle">
        Answers from the documents in {{ workspaces.current()?.name }} that you can open, with
        quotes you can check.
      </p>
    </header>

    @if (unavailable(); as reason) {
      <div class="panel empty-state m-4" data-testid="ask-unavailable">
        <h2 i18n class="empty-title">Ask your workspace isn’t available</h2>
        <p class="empty-text">{{ reason }}</p>
        <a i18n [routerLink]="['/w', slug(), 'search']" class="btn btn-secondary mt-4"
          >Search documents instead</a
        >
      </div>
    } @else {
      <app-assistant
        class="min-h-0 flex-1"
        [turns]="store.turns()"
        [maxLength]="maxPrompt"
        [(draft)]="draft"
        [placeholder]="store.turns().length > 0 ? text.followUp : text.question"
        (ask)="send($event)"
        (stop)="store.stop()"
        (retry)="retry($event.id)"
        (restart)="newConversation()"
      >
        <div assistantIntro>
          @if (recentShown().length > 0) {
            <div data-testid="ask-recent">
              <h2 i18n class="eyebrow mb-2">Your recent questions</h2>
              <ul class="card-flush">
                @for (question of recentShown(); track question.runId) {
                  <li class="list-row relative transition-colors has-[a:hover]:bg-surface-2/60">
                    <a
                      [routerLink]="[]"
                      [queryParams]="{ run: question.runId }"
                      class="min-w-0 flex-1 truncate text-fg after:absolute after:inset-0 after:content-['']"
                      data-testid="ask-recent-question"
                      >{{ question.question }}</a
                    >
                    <span class="shrink-0 text-xs text-fg-3">{{
                      question.createdAt | relativeTime
                    }}</span>
                  </li>
                }
              </ul>
            </div>
          } @else {
            <div class="empty-state" data-testid="ask-idle">
              <h2 i18n class="empty-title">What do you want to know?</h2>
              <p i18n class="empty-text">
                Ask in your own words: “What did we decide about pricing?”, “Who owns the deploy
                runbook?” The answer says where it found each part.
              </p>
            </div>
          }
        </div>
        <ng-template [appTurnDetails]="store.turns()" let-turn>
          @if (turn.projectId && projects.nameOf(turn.projectId); as project) {
            <p i18n class="text-xs text-fg-3">Asked in {{ project }}</p>
          }
        </ng-template>
        <select
          assistantTools
          class="select h-9 w-auto max-w-[60%]"
          i18n-aria-label
          aria-label="Documents to ask"
          (change)="scope.set($any($event.target).value)"
          data-testid="ask-project"
        >
          <option i18n value="" [selected]="!scope()">All projects</option>
          @for (p of projects.active(); track p.id) {
            <option [value]="p.id" [selected]="p.id === scope()">{{ p.name }}</option>
          }
        </select>
      </app-assistant>
    }
  `,
})
export class AskPageComponent {
  /** Words the template chooses between. */
  readonly text = {
    followUp: $localize`Ask a follow-up question`,
    question: $localize`Ask a question about your documents`,
  };
  readonly store = inject(AskStore);
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  private readonly settings = inject(APP_CONFIG).settings;
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly assistant = viewChild(Assistant);

  /** `?q=`: the question to fill in. */
  readonly q = input<string | undefined>();
  /** `?ask=1`: ask `q` at once (an explicit request from the palette or the search page). */
  readonly ask = input<string | undefined>();
  /** `?project=`: the project to limit the question to. */
  readonly project = input<string | undefined>();
  /** `?run=`: a question already asked, to show again. */
  readonly run = input<string | undefined>();

  readonly maxPrompt = MAX_PROMPT;
  readonly draft = signal('');
  readonly scope = signal('');
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');
  readonly recentShown = computed(() => (this.store.recent() ?? []).slice(0, 8));

  /** Why the person can't ask here, or null. */
  readonly unavailable = computed<string | null>(() => {
    const noAi = this.workspaces.aiUnavailable();
    if (noAi) return noAi;
    if (!this.settings.answers) return $localize`Ask your workspace is turned off on this server.`;
    if (!this.workspaces.canEdit())
      return $localize`You’re a Viewer here, and Ask your workspace uses AI, which Viewers can’t use. An Owner or Admin can make you a Member.`;
    return null;
  });

  /** The workspace the page last set up for: the switcher keeps this page, and a new workspace starts over. */
  private loadedFor: string | null = null;
  /** The URL the page last acted on, so a question in it is asked once, whatever else changes. */
  private handledUrl: string | null = null;

  constructor() {
    afterNextRender(() => this.assistant()?.focus());
    effect(() => {
      const slug = this.slug();
      const ready = this.unavailable() === null;
      if (!slug) return;
      untracked(() => {
        this.projects.ensureLoaded();
        if (slug !== this.loadedFor && ready) {
          this.loadedFor = slug;
          this.store.clear();
          this.store.loadRecent();
        }
      });
    });
    // The URL: a question to show again, or one to fill in (and ask, when asked to).
    effect(() => {
      const run = this.run();
      const q = this.q();
      const ask = this.ask() === '1';
      const project = this.project();
      if (!this.slug() || this.unavailable() !== null) return;
      const url = JSON.stringify([this.slug(), run, q, ask, project]);
      if (url === this.handledUrl) return;
      this.handledUrl = url;
      untracked(() => {
        this.scope.set(project && UUID.test(project) ? project : this.scope());
        if (run && UUID.test(run)) {
          if (!this.store.has(run)) this.store.open(run, () => this.updateUrl({ run: null }));
          return;
        }
        if (q === undefined) return;
        if (!ask || !q.trim()) {
          this.draft.set(q);
          return;
        }
        // Asked: a reload or Back mustn't ask again, even if it never starts (the run's ID replaces it when it does).
        this.updateUrl({ ask: null });
        this.send(q.trim());
      });
    });
  }

  protected send(question: string): void {
    this.store.ask(question, this.scope() || null, this.asked);
  }

  protected retry(id: string | number): void {
    const turn = this.store.turns().find((t) => t.id === id);
    if (turn) this.store.retry(turn, this.asked);
  }

  protected newConversation(): void {
    this.store.clear();
    this.store.loadRecent();
    void this.router.navigate([], { relativeTo: this.route, queryParams: {} });
  }

  /** A question started: from now on the URL opens it. */
  private readonly asked = (runId: string) =>
    this.updateUrl({ run: runId, q: null, ask: null, project: null });

  private updateUrl(params: Record<string, string | null>): void {
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: params,
      queryParamsHandling: 'merge',
      replaceUrl: true,
    });
  }
}
