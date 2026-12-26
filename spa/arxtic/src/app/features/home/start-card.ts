import { Component, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { switchMap } from 'rxjs';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ProjectsStore } from '@/features/projects/projects.store';
import { templateTimeZone } from '@/features/editor/live-sections/section-state';
import type { DocumentDetail } from '@/api/documents';
import { readStartLink, type StartLink } from './start-link';

/**
 * Home's one question while a workspace has no documents of its own: what should stay up to date? A link makes the
 * project (unless there is one), the document and its first live sections; the sample needs no link.
 */
@Component({
  selector: 'app-start-card',
  standalone: true,
  imports: [FormsModule],
  host: { class: 'section block', role: 'region', 'aria-labelledby': 'start-title' },
  template: `
    <div class="panel p-6 sm:p-8" data-testid="start-card">
      <h2 id="start-title" class="text-xl font-semibold text-fg" i18n>
        What should stay up to date?
      </h2>
      <p class="mt-1.5 max-w-2xl text-sm text-fg-3" i18n>
        Paste a link to a web page, a feed or a GitHub repository. You get a document written from
        it, and a suggested edit with its source each time the facts change.
      </p>
      <form class="mt-5 flex max-w-2xl flex-col gap-2 sm:flex-row" (ngSubmit)="submit()">
        <input
          type="text"
          inputmode="url"
          name="link"
          class="input flex-1"
          autocomplete="url"
          aria-labelledby="start-title"
          placeholder="https://example.com/pricing"
          [(ngModel)]="link"
          (ngModelChange)="problem.set(false)"
          [attr.aria-invalid]="problem()"
          [attr.aria-describedby]="problem() ? 'start-problem' : null"
          data-testid="start-link"
        />
        <button
          type="submit"
          class="btn btn-primary"
          [disabled]="busy() || !link.trim()"
          data-testid="start-submit"
        >
          @if (busy()) {
            <span class="spinner spinner-sm" aria-hidden="true"></span>
          }
          <ng-container i18n="button: create a document from the link"
            >Create document</ng-container
          >
        </button>
      </form>
      @if (problem()) {
        <p id="start-problem" class="field-error" role="alert" data-testid="start-problem" i18n>
          That isn't a web address. Try one like https://example.com/pricing.
        </p>
      }
      @if (offerSample()) {
        <p class="mt-4 text-sm text-fg-3">
          <ng-container i18n>No link at hand?</ng-container>
          <button
            type="button"
            class="link ml-1"
            [disabled]="busy()"
            (click)="sample()"
            data-testid="start-sample"
            i18n
          >
            Show me a sample
          </button>
        </p>
      }
    </div>
  `,
})
export class StartCardComponent {
  private readonly documents = inject(DocumentsApiService);
  private readonly projects = inject(ProjectsStore);

  /** Whether to offer the sample: not to a workspace that has it. */
  readonly offerSample = input(true);
  readonly created = output<DocumentDetail>();

  readonly busy = signal(false);
  readonly problem = signal(false);
  link = '';

  submit(): void {
    const start = readStartLink(this.link);
    this.problem.set(!start);
    if (start) this.create(start);
  }

  sample(): void {
    this.create({
      templateKey: 'sample:battlecard',
      title: $localize`Sample: sales battlecard`,
    });
  }

  private create({ templateKey, title, inputs }: StartLink): void {
    if (this.busy()) return;
    this.busy.set(true);
    const zone = templateTimeZone();
    this.projects
      .firstOrNew()
      .pipe(
        switchMap(({ id }) =>
          this.documents.create({
            projectId: id,
            title,
            content: { templateKey, inputs, ...(zone ? { timezone: zone } : {}) },
          })
        )
      )
      .subscribe({
        next: (document) => this.created.emit(document),
        // The error interceptor says why. A project made here is there for the next try.
        error: () => this.busy.set(false),
      });
  }
}
