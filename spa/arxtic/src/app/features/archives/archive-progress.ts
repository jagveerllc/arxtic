import {
  Component,
  DestroyRef,
  computed,
  inject,
  input,
  output,
  signal,
  OnInit,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { Subscription, timer } from 'rxjs';
import { ArchivesApiService } from '@/core/services/archives-api';
import { JobStreams } from '@/core/services/job-streams';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { isFinished, type ArchiveView } from '@/api/archives';
import { formatDate } from '@jagveerllc/platform/i18n';
import { counted } from '@/shared/utils/words';

/** How often the archive is read again when its job's stream can't be followed. */
const POLL_MS = 3000;

/**
 * One export or import as it runs (CONTRACTS C48.5): its job's progress from the stream (C11), then what it did: an
 * export's Download, an import's new documents, and every entry left out with the reason.
 */
@Component({
  selector: 'app-archive-progress',
  standalone: true,
  imports: [RouterLink],
  template: `
    @let current = view();
    @if (!isDone()) {
      <div data-testid="archive-running">
        <p class="text-sm text-fg-2" role="status">{{ stage() }}</p>
        <div
          class="mt-3 h-2 overflow-hidden rounded-full bg-surface-3"
          role="progressbar"
          [attr.aria-label]="current.kind === 'Export' ? text.exporting : text.importing"
          aria-valuemin="0"
          [attr.aria-valuemax]="total() || null"
          [attr.aria-valuenow]="total() ? done() : null"
        >
          <div
            class="h-full rounded-full bg-accent transition-[width] motion-reduce:transition-none"
            [class.animate-pulse]="!total()"
            [style.width.%]="total() ? (done() / total()) * 100 : 15"
          ></div>
        </div>
        @if (total()) {
          <p i18n class="mt-2 text-xs text-fg-3">{{ done() }} of {{ total() }} documents</p>
        }
        @if (lost()) {
          <p i18n class="mt-2 text-xs text-fg-3">
            Checking again every few seconds. You can close this; it keeps running.
          </p>
        }
      </div>
    } @else if (current.status === 'Failed') {
      <p class="notice notice-danger" role="alert" data-testid="archive-failed">
        {{ current.kind === 'Export' ? text.exportFailed : text.importFailed }}:
        {{ current.error || text.wrong }}
      </p>
    } @else {
      <div data-testid="archive-done" role="status">
        <p class="text-sm text-fg">{{ summary() }}</p>
      </div>
      @if (current.kind === 'Export') {
        @if (current.downloadUrl; as href) {
          <a
            [href]="href"
            [attr.download]="current.fileName"
            class="btn btn-primary mt-4"
            data-testid="archive-download"
          >
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.6"
              aria-hidden="true"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M3 16.5v2.25A2.25 2.25 0 005.25 21h13.5A2.25 2.25 0 0021 18.75V16.5M16.5 12L12 16.5m0 0L7.5 12m4.5 4.5V3"
              />
            </svg>
            <ng-container i18n>Download {{ current.fileName }}</ng-container>
          </a>
          <p i18n class="mt-2 text-xs text-fg-3">Kept until {{ dateTime(current.expiresAt) }}.</p>
        }
      } @else if (current.report?.created?.length) {
        <ul class="mt-3 max-h-48 space-y-1 overflow-y-auto text-sm" data-testid="archive-created">
          @for (created of current.report!.created.slice(0, 50); track created.documentId) {
            <li>
              <a class="link" [routerLink]="['/w', slug(), 'd', created.documentId]">{{
                created.title || text.untitled
              }}</a>
            </li>
          }
        </ul>
      }
      @if (current.report?.skippedCount; as skipped) {
        <details class="mt-4 text-sm" data-testid="archive-skipped">
          <summary class="cursor-pointer text-fg-2">
            {{ leftOut(skipped) }}
          </summary>
          <ul class="mt-2 max-h-56 space-y-2 overflow-y-auto">
            @for (skip of current.report!.skipped; track $index) {
              <li>
                <span class="font-medium break-all text-fg">{{ skip.path }}</span>
                <span class="block text-fg-3">{{ skip.reason }}</span>
              </li>
            }
          </ul>
        </details>
      }
    }
  `,
})
export class ArchiveProgressComponent implements OnInit {
  /** Words the template chooses between. */
  readonly text = {
    exporting: $localize`Export progress`,
    importing: $localize`Import progress`,
    exportFailed: $localize`The export failed`,
    importFailed: $localize`The import failed`,
    wrong: $localize`something went wrong.`,
    untitled: $localize`Untitled`,
  };
  private readonly api = inject(ArchivesApiService);
  private readonly jobs = inject(JobStreams);
  private readonly workspaces = inject(WorkspaceService);
  private readonly destroyRef = inject(DestroyRef);

  /** The archive as it was created or last read. */
  readonly archive = input.required<ArchiveView>();

  /** Emitted once, with the finished archive. */
  readonly finished = output<ArchiveView>();

  private readonly latest = signal<ArchiveView | null>(null);
  readonly view = computed(() => this.latest() ?? this.archive());
  readonly isDone = computed(() => isFinished(this.view()));
  readonly done = signal(0);
  readonly total = signal(0);
  readonly phase = signal<string>('queued');
  /** The stream couldn't be followed: polling instead. */
  readonly lost = signal(false);
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  readonly stage = computed(() => {
    const exporting = this.view().kind === 'Export';
    if (this.phase() === 'queued') {
      return $localize`Waiting to start…`;
    }
    return exporting ? $localize`Exporting…` : $localize`Importing…`;
  });

  private readonly subscriptions = new Subscription();

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => this.subscriptions.unsubscribe());
    const archive = this.archive();
    this.done.set(archive.itemsDone);
    this.total.set(archive.itemsTotal);
    if (archive.status === 'Running') {
      this.phase.set('running');
    }
    if (isFinished(archive)) {
      return;
    }
    if (!archive.jobId) {
      this.poll();
      return;
    }
    this.subscriptions.add(
      this.jobs.follow(archive.jobId).subscribe({
        next: ({ event, data }) => {
          this.phase.set(event);
          if (data.progress) {
            this.done.set(data.progress.done);
            this.total.set(data.progress.total);
          }
        },
        complete: () => this.refresh(),
        error: () => {
          this.lost.set(true);
          this.poll();
        },
      })
    );
  }
  leftOut(n: number): string {
    return n === 1 ? $localize`1 item left out` : $localize`${n}:count: items left out`;
  }
  dateTime(date: string): string {
    return formatDate(date, 'dateTime');
  }

  /** "Ready: 3 documents, 2 files." or "Imported 3 documents, 2 images, 1 live section." */
  readonly summary = computed(() => {
    const archive = this.view();
    const report = archive.report;
    if (!report) {
      return archive.kind === 'Export' ? $localize`Ready.` : $localize`Imported.`;
    }
    const parts = [
      counted.documents(report.documents),
      archive.kind === 'Export' ? counted.files(report.files) : counted.images(report.files),
      ...(report.liveSections ? [counted.liveSections(report.liveSections)] : []),
      ...(report.sources ? [counted.sources(report.sources)] : []),
    ].join(', ');
    return archive.kind === 'Export'
      ? $localize`Ready: ${parts}:counts:.`
      : $localize`Imported ${parts}:counts:.`;
  });

  /** Reads the archive once its job's stream has ended; keeps polling if it isn't finished yet. */
  private refresh(): void {
    if (this.destroyRef.destroyed) return;
    this.subscriptions.add(
      this.api.get(this.archive().id).subscribe({
        next: (archive) => this.update(archive),
        error: () => {
          this.lost.set(true);
          this.poll();
        },
      })
    );
  }

  private poll(): void {
    if (this.destroyRef.destroyed) return;
    this.subscriptions.add(timer(POLL_MS).subscribe(() => this.refresh()));
  }

  private update(archive: ArchiveView): void {
    if (this.destroyRef.destroyed) return;
    this.latest.set(archive);
    if (archive.itemsTotal > 0) {
      this.done.set(archive.itemsDone);
      this.total.set(archive.itemsTotal);
    }
    if (isFinished(archive)) {
      this.finished.emit(archive);
    } else {
      this.poll();
    }
  }
}
