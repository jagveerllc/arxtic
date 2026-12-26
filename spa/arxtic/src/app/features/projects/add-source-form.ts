import {
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  booleanAttribute,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import {
  CHECK_INTERVALS,
  defaultInterval,
  hasCheckInterval,
  intervalAllowed,
  intervalLabel,
} from '@/features/sources/source-display';
import { ConnectorCatalog } from '@/features/sources/connector-catalog';
import { ConnectorFormHostComponent } from '@/features/sources/connector-forms/connector-form-host';
import { ProjectCredentialsStore } from '@/features/sources/accounts/credentials.store';
import { ConnectAccountDialogComponent } from '@/features/sources/accounts/connect-account-dialog';
import { providerLabel } from '@/features/sources/accounts/providers';
import type { ConnectorDescriptor } from '@/api/sources';
import type { CheckInterval, ConnectorType, Source } from '@/api/types';
import { SourcesApiService } from '@/core/services/sources-api';
import { inSentence } from '@/shared/utils/words';

/**
 * Adds a source to a project: the connectors from the catalog (CONTRACTS C31.4), a name, the connector's own form
 * (`features/sources/connector-forms`) and how often to check. A connector that reads through an account the project
 * hasn't connected asks for it first.
 */
@Component({
  selector: 'app-add-source-form',
  standalone: true,
  host: { class: 'contents' },
  imports: [FormsModule, ConnectorFormHostComponent, ConnectAccountDialogComponent],
  template: `
    <div [class]="inDialog() ? 'contents' : 'card'">
      @if (!inDialog()) {
        <h3 i18n class="section-title mb-5">Add source</h3>
      }

      <div class="space-y-5" [class.dialog-body]="inDialog()">
        <div>
          <span i18n class="label" id="source-type-label">Type</span>
          @if (catalog.status() === 'loading' && descriptors().length === 0) {
            <div class="grid grid-cols-3 gap-2 sm:grid-cols-6" aria-busy="true">
              @for (i of [1, 2, 3, 4, 5, 6]; track i) {
                <div class="skeleton h-10 rounded-lg"></div>
              }
            </div>
          } @else {
            <div
              class="grid grid-cols-3 gap-2 sm:grid-cols-6"
              role="group"
              aria-labelledby="source-type-label"
            >
              @for (d of descriptors(); track d.type) {
                <button
                  type="button"
                  (click)="selectType(d.type)"
                  class="flex min-h-10 flex-col items-center justify-center rounded-lg border px-2 py-2 text-center text-xs font-medium transition-colors disabled:cursor-not-allowed disabled:opacity-55"
                  [attr.data-testid]="'connector-' + d.type"
                  [attr.aria-pressed]="selectedType() === d.type"
                  [disabled]="!d.available"
                  [class]="
                    selectedType() === d.type
                      ? 'border-accent-line bg-accent-soft text-fg'
                      : 'border-line text-fg-2 enabled:hover:border-line-strong enabled:hover:text-fg'
                  "
                >
                  {{ d.label }}
                  @if (!d.available) {
                    <span i18n class="mt-0.5 text-[10px] font-normal text-fg-3"
                      >Not set up on this server</span
                    >
                  }
                </button>
              }
            </div>
            @if (catalog.status() === 'fallback') {
              <p i18n class="hint" data-testid="catalog-fallback">
                Only the built-in connectors are shown: the server's list of connectors couldn't be
                read.
              </p>
            }
          }
        </div>

        <div>
          <label i18n class="label" for="source-field-1">Name</label>
          <input
            id="source-field-1"
            type="text"
            [(ngModel)]="sourceName"
            i18n-placeholder
            placeholder="Acme pricing"
            class="input"
            maxlength="200"
          />
        </div>

        @if (selected(); as descriptor) {
          @if (needsAccount()) {
            <div
              class="rounded-lg border border-line bg-surface-2 p-4"
              data-testid="source-needs-account"
            >
              <p i18n class="text-sm font-medium text-fg">Connect {{ provider() }} first</p>
              <p i18n class="mt-1 text-xs text-fg-3">
                {{ descriptor.label }} sources read through the project's connected
                {{ provider() }} account.
              </p>
              @if (workspaces.canEdit()) {
                <button
                  i18n
                  type="button"
                  class="btn btn-secondary btn-sm mt-3"
                  (click)="connecting.set(true)"
                  data-testid="source-connect-account"
                >
                  Connect {{ provider() }}
                </button>
              }
            </div>
          } @else {
            <!-- Keyed by the type, so switching connectors starts its form afresh. -->
            @for (d of [descriptor]; track d.type) {
              <app-connector-form-host [descriptor]="d" [projectId]="projectId()" />
            }
          }
        }

        @if (hasCheckInterval(selectedType())) {
          <div>
            <label i18n class="label" for="source-interval">Check for changes</label>
            <select
              id="source-interval"
              class="select sm:max-w-xs"
              [(ngModel)]="checkInterval"
              data-testid="source-interval"
            >
              @for (option of intervals; track option.value) {
                <option [value]="option.value" [disabled]="!allowed(option.value)">
                  {{ option.label }}
                </option>
              }
            </select>
            <p class="hint">
              <ng-container i18n
                >Live sections that use this source update after a check finds a
                change.</ng-container
              >
              @if (floor() !== null) {
                &ngsp;<ng-container i18n
                  >This workspace's plan checks at most
                  {{ inSentence(shortestLabel()) }}.</ng-container
                >
              }
            </p>
          </div>
        }
      </div>

      <div
        [class]="
          inDialog()
            ? 'dialog-footer'
            : 'mt-6 flex items-center justify-end gap-3 border-t border-line pt-5'
        "
      >
        <button i18n type="button" (click)="cancel.emit()" class="btn btn-ghost">Cancel</button>
        <button
          type="button"
          (click)="submit()"
          [disabled]="submitting() || !sourceName().trim() || !selected() || needsAccount()"
          class="btn btn-primary"
          data-testid="add-source-submit"
        >
          @if (submitting()) {
            <span class="spinner spinner-sm"></span>
            <ng-container i18n>Adding…</ng-container>
          } @else {
            <ng-container i18n>Add source</ng-container>
          }
        </button>
      </div>
    </div>

    @if (connecting() && selected()?.credentialProvider; as provider) {
      <app-connect-account-dialog
        [projectId]="projectId()"
        [provider]="provider"
        (closed)="connecting.set(false)"
      />
    }
  `,
})
export class AddSourceFormComponent {
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly toast = inject(ToastService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);
  readonly workspaces = inject(WorkspaceService);
  readonly catalog = inject(ConnectorCatalog);
  private readonly credentials = inject(ProjectCredentialsStore);

  readonly projectId = input.required<string>();
  /** The dialog has the heading, and what opened it shows the new source. */
  readonly inDialog = input(false, { transform: booleanAttribute });
  readonly created = output<Source>();
  readonly cancel = output<void>();

  private readonly formHost = viewChild(ConnectorFormHostComponent);

  readonly submitting = signal(false);
  readonly connecting = signal(false);
  readonly selectedType = signal<ConnectorType>('WebPage');
  readonly sourceName = signal('');
  readonly checkInterval = signal<CheckInterval>('Daily');

  readonly intervals = CHECK_INTERVALS;
  readonly hasCheckInterval = hasCheckInterval;
  /**
   * The plan's shortest check interval in minutes (`min_check_interval`), or null. Shorter options are disabled; the
   * server's own floor isn't in `/api/config`, so it can still refuse one (422 `check-interval-too-short`, which the
   * error interceptor shows).
   */
  readonly floor = computed(() => this.workspaces.limit('min_check_interval'));
  readonly inSentence = inSentence;
  readonly shortestLabel = computed(() =>
    intervalLabel(
      CHECK_INTERVALS.find((i) => intervalAllowed(i.value, this.floor()))?.value ?? 'Manual'
    )
  );

  readonly descriptors = this.catalog.descriptors;
  readonly selected = computed<ConnectorDescriptor | undefined>(() =>
    this.descriptors().find((d) => d.type === this.selectedType())
  );
  readonly provider = computed(() => providerLabel(this.selected()?.credentialProvider));
  /** The connector needs the project's account for its provider, and there's none that works. */
  readonly needsAccount = computed(() => {
    const descriptor = this.selected();
    return (
      !!descriptor?.credentialProvider &&
      descriptor.credential === 'Required' &&
      this.credentials.status() === 'ready' &&
      !this.credentials.activeProviders().has(descriptor.credentialProvider)
    );
  });

  constructor() {
    this.catalog.load();
    effect(() => {
      const projectId = this.projectId();
      untracked(() => this.credentials.load(projectId));
    });
    // Until the catalog answers, and if it drops the selected type, pick the first connector that's set up.
    effect(() => {
      const descriptors = this.descriptors();
      untracked(() => {
        if (
          descriptors.length &&
          !descriptors.some((d) => d.type === this.selectedType() && d.available)
        ) {
          const first = descriptors.find((d) => d.available);
          if (first) this.selectType(first.type);
        }
      });
    });
    this.checkInterval.set(this.intervalFor('WebPage'));
  }

  allowed(interval: CheckInterval): boolean {
    return intervalAllowed(interval, this.floor());
  }

  selectType(type: ConnectorType): void {
    this.selectedType.set(type);
    this.checkInterval.set(this.intervalFor(type));
  }

  submit(): void {
    const name = this.sourceName().trim();
    const descriptor = this.selected();
    const form = this.formHost();
    if (!name || !descriptor || !form || this.submitting()) return;

    const value = form.value();
    if (value.kind === 'invalid') {
      this.focusInvalid();
      return;
    }

    this.submitting.set(true);
    const request =
      value.kind === 'upload'
        ? this.sourcesApi.upload(this.projectId(), value.file, name)
        : this.sourcesApi.create(this.projectId(), {
            connectorType: descriptor.type,
            name,
            connectionConfig: value.config,
            ...(hasCheckInterval(descriptor.type) ? { checkInterval: this.checkInterval() } : {}),
          });
    request.subscribe({
      next: (source) => {
        this.submitting.set(false);
        if (!this.inDialog())
          this.toast.success(
            value.kind === 'upload' ? $localize`Document uploaded.` : $localize`Source added.`
          );
        this.created.emit(source);
      },
      // The error interceptor says why; the form keeps what was typed.
      error: () => this.submitting.set(false),
    });
  }

  /** The connector's own default, or the shortest the plan allows when that's too short. */
  private intervalFor(type: ConnectorType): CheckInterval {
    const preferred = this.catalog.descriptor(type)?.defaultInterval;
    return preferred && preferred !== 'Manual' && this.allowed(preferred)
      ? preferred
      : defaultInterval(this.floor());
  }

  private focusInvalid(): void {
    afterNextRender(
      () => this.host.nativeElement.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
      {
        injector: this.injector,
      }
    );
  }
}
