import {
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import { filter, repeat, take } from 'rxjs';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { Dialog } from '@jagveerllc/platform/ui';
import { ProjectsStore } from '@/features/projects/projects.store';
import type { Source } from '@/api/types';
import {
  AssistantApiService,
  MAX_PROMPT,
  type AssistantRun,
  type AssistantStepEntry,
} from './assistant-api';
import { SourcesApiService } from '@/core/services/sources-api';
import { AiModelChoice, modelLabel } from '@jagveerllc/platform/shell';

/** The most sources a draft may start from (C28.5). */
const MAX_SOURCES = 5;

/** How often a draft is asked for when its live progress broke off. */
const POLL_MS = 1000;

/**
 * "Draft with the assistant" (C28.4): a prompt, a project and up to five of its sources. The assistant creates the
 * document as the person, writes it as one suggestion waiting for review, and proposes live sections; when it's done
 * the editor opens on it at that suggestion (the Changes panel), and its Assistant tab shows the run's proposals.
 */
@Component({
  selector: 'app-assistant-draft-dialog',
  standalone: true,
  imports: [FormsModule, Dialog],
  template: `
    <app-dialog
      i18n-heading
      heading="Draft with the assistant"
      [detail]="intro"
      [busy]="busy()"
      testId="assistant-draft-dialog"
      (closed)="dismiss()"
    >
      <form class="contents" (ngSubmit)="submit()">
        <div class="dialog-body">
          @if (!projectId()) {
            <div class="field">
              <label i18n class="label" for="draft-project">Project</label>
              <select
                id="draft-project"
                name="project"
                class="select"
                [ngModel]="project()"
                (ngModelChange)="selectedProject.set($event)"
                [disabled]="busy()"
                data-testid="draft-project"
              >
                @for (project of projects.active(); track project.id) {
                  <option [value]="project.id">{{ project.name }}</option>
                }
              </select>
            </div>
          }
          <div class="field">
            <label i18n class="label" for="draft-prompt">What should it write?</label>
            <textarea
              id="draft-prompt"
              name="prompt"
              class="textarea min-h-28"
              [maxlength]="maxPrompt"
              [ngModel]="prompt()"
              (ngModelChange)="prompt.set($event)"
              [disabled]="busy()"
              i18n-placeholder
              placeholder="A one-page brief on Acme's pricing and plans"
              data-testid="draft-prompt"
            ></textarea>
          </div>
          @if (models.models.length > 1) {
            <div class="field">
              <label class="label" for="draft-model" i18n="the AI model a request uses"
                >Model</label
              >
              <select
                id="draft-model"
                class="select"
                [disabled]="busy()"
                (change)="models.choose($any($event.target).value)"
                data-testid="draft-model"
              >
                @for (model of models.models; track model.id) {
                  <option [value]="model.id" [selected]="model.id === models.selected()">
                    {{ modelLabel(model) }}
                  </option>
                }
              </select>
            </div>
          }
          @if (sources().length > 0) {
            <fieldset class="field">
              <legend i18n class="label">Sources to start from (up to {{ maxSources }})</legend>
              @for (source of sources(); track source.id) {
                <label class="flex items-center gap-2 text-sm">
                  <input
                    type="checkbox"
                    [checked]="chosen().has(source.id)"
                    [disabled]="busy() || (!chosen().has(source.id) && chosen().size >= maxSources)"
                    (change)="toggle(source.id)"
                    data-testid="draft-source"
                  />
                  {{ source.name }}
                </label>
              }
            </fieldset>
          }
          @if (steps().length > 0 || busy()) {
            <ul class="text-sm text-fg-3" aria-live="polite" data-testid="draft-steps">
              @for (step of steps(); track $index) {
                <li>{{ step.label }}</li>
              }
              @if (busy()) {
                <li i18n>Writing…</li>
              }
            </ul>
          }
          @if (failed(); as message) {
            <p class="field-error" role="alert" data-testid="draft-error">{{ message }}</p>
          }
        </div>
        <div class="dialog-footer">
          @if (busy()) {
            <button
              i18n
              type="button"
              class="btn btn-secondary"
              (click)="stop()"
              data-testid="draft-stop"
            >
              Stop
            </button>
          } @else {
            <button i18n type="button" class="btn btn-secondary" (click)="dismiss()">Cancel</button>
            @if (leftDocument(); as documentId) {
              <button
                i18n
                type="button"
                class="btn btn-secondary"
                (click)="openDocument(documentId)"
              >
                Open the new document
              </button>
            }
            <button
              i18n
              type="submit"
              class="btn btn-primary"
              [disabled]="!canSubmit()"
              data-testid="draft-submit"
            >
              Draft
            </button>
          }
        </div>
      </form>
    </app-dialog>
  `,
})
export class AssistantDraftDialogComponent {
  readonly intro = $localize`It writes a new document as a suggestion you review, and proposes parts to keep current.`;
  private readonly api = inject(AssistantApiService);
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly router = inject(Router);
  private readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  /** The person's model (C51), shared with the assistant and Ask your workspace. */
  readonly models = inject(AiModelChoice);
  protected readonly modelLabel = modelLabel;

  /** A fixed project (the project page); otherwise the person picks one. */
  readonly projectId = input<string | null>(null);
  readonly close = output<void>();

  readonly maxPrompt = MAX_PROMPT;
  readonly maxSources = MAX_SOURCES;
  readonly prompt = signal('');
  readonly selectedProject = signal<string | null>(null);
  readonly sources = signal<Source[]>([]);
  readonly chosen = signal<ReadonlySet<string>>(new Set());
  readonly steps = signal<AssistantStepEntry[]>([]);
  readonly busy = signal(false);
  readonly failed = signal<string | null>(null);
  /** A document a failed draft left behind (it was created first). */
  readonly leftDocument = signal<string | null>(null);
  private runId: string | null = null;
  private readonly destroyRef = inject(DestroyRef);

  readonly project = computed(
    () => this.projectId() ?? this.selectedProject() ?? this.projects.active()[0]?.id ?? null
  );
  readonly canSubmit = computed(
    () => !this.busy() && !!this.project() && this.prompt().trim().length > 0
  );

  constructor() {
    effect(() => {
      const project = this.project();
      untracked(() => {
        this.sources.set([]);
        this.chosen.set(new Set());
        if (!project) return;
        this.sourcesApi
          .list(project)
          .subscribe({ next: (sources) => this.sources.set(sources), error: () => undefined });
      });
    });
  }

  toggle(id: string): void {
    const next = new Set(this.chosen());
    if (next.has(id)) next.delete(id);
    else if (next.size < MAX_SOURCES) next.add(id);
    this.chosen.set(next);
  }

  submit(): void {
    const projectId = this.project();
    if (!this.canSubmit() || !projectId) return;
    this.busy.set(true);
    this.failed.set(null);
    this.steps.set([]);
    this.leftDocument.set(null);
    this.api
      .draft({
        mode: 'draft',
        prompt: this.prompt().trim(),
        projectId,
        sourceIds: [...this.chosen()],
      })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: ({ runId }) => {
          this.runId = runId;
          this.api
            .stream(runId)
            .pipe(takeUntilDestroyed(this.destroyRef))
            .subscribe({
              next: (event) => {
                if (event.event === 'step') this.steps.update((steps) => [...steps, event.data]);
                if (event.event === 'done') this.finish(runId);
              },
              error: () => this.finish(runId),
            });
        },
        // The error interceptor says why (402, 429, 503…).
        error: () => this.busy.set(false),
      });
  }

  stop(): void {
    if (this.runId) this.api.cancel(this.runId).subscribe({ error: () => undefined });
  }

  dismiss(): void {
    if (!this.busy()) this.close.emit();
  }

  /** The editor on the new document, its Changes panel at the draft, and the run for its Assistant tab (the proposals). */
  openDocument(documentId: string, run?: AssistantRun): void {
    const slug = this.workspaces.current()?.slug;
    if (!slug) return;
    this.close.emit();
    const queryParams = run?.suggestionId
      ? { panel: 'changes', suggestion: run.suggestionId, assistantRun: run.id }
      : {};
    void this.router.navigate(['/w', slug, 'd', documentId], { queryParams });
  }

  /** Shows how the draft ended. Leaving the page ends the wait: a draft never pulls anybody back. */
  private finish(runId: string): void {
    const ended = this.api.run(runId).pipe(
      repeat({ delay: POLL_MS }),
      filter((run) => run.status !== 'Running'),
      take(1),
      takeUntilDestroyed(this.destroyRef)
    );
    ended.subscribe({
      next: (run) => {
        this.busy.set(false);
        if (run.status === 'Succeeded' && run.createdDocumentId) {
          this.openDocument(run.createdDocumentId, run);
          return;
        }
        this.failed.set(
          run.status === 'Cancelled'
            ? $localize`Stopped.`
            : (run.error ?? $localize`The assistant couldn’t write the draft. Try again.`)
        );
        this.leftDocument.set(run.createdDocumentId);
      },
      error: () => this.busy.set(false),
    });
  }
}

/**
 * The "Draft with the assistant" button and its dialog, for the home page and a project's documents: shown to people
 * who can edit content when AI and the assistant are on and the workspace's plan has `ai`.
 */
@Component({
  selector: 'app-assistant-draft-button',
  standalone: true,
  imports: [AssistantDraftDialogComponent],
  template: `
    @if (available()) {
      <button
        i18n
        type="button"
        class="btn btn-secondary"
        (click)="open.set(true)"
        data-testid="assistant-draft"
      >
        Draft with the assistant
      </button>
      @if (open()) {
        <app-assistant-draft-dialog [projectId]="projectId()" (close)="open.set(false)" />
      }
    }
  `,
})
export class AssistantDraftButtonComponent {
  private readonly workspaces = inject(WorkspaceService);
  private readonly settings = inject(APP_CONFIG).settings;

  readonly projectId = input<string | null>(null);
  readonly open = signal(false);
  readonly available = computed(
    () => this.settings.assistant && this.workspaces.aiAvailable() && this.workspaces.canEdit()
  );
}
