import {
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  input,
  linkedSignal,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { asProblem } from '@jagveerllc/platform/http';
import { APP_CONFIG } from '@/core/config';
import { Dialog, TabDirective, TabListDirective, ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { SOURCE_PROBLEMS } from '@/api/sources';
import type { ConnectorType, SecretsProblem, Source, SourceHookSummary } from '@/api/types';
import { ConnectorCatalog } from './connector-catalog';
import { ConnectorFormHostComponent } from './connector-forms/connector-form-host';
import { HookPanelComponent } from './hooks/hook-panel';
import { InboundAddressComponent } from './inbound/inbound-address';
import { connectorLabel, sourceTarget } from './source-display';
import { SourcesApiService } from '@/core/services/sources-api';
import { listOf } from '@/shared/utils/words';

export type SourceSettingsTab = 'settings' | 'hook';

/** Notes and uploads change only when someone edits them; an inbound email source's address is its hook. */
const NO_HOOK: readonly ConnectorType[] = ['Manual', 'StaticDoc', 'InboundEmail'];

/**
 * A source's settings, for editors: its name and the connector's own form (`connector-forms`), an inbound email
 * source's address, and its hook. Saving
 * keeps secrets the API left out, unless the settings now point elsewhere: then 400 `secret-required` names the
 * secrets to enter again, and the form asks for them. Settings the server refuses (400 `invalid-config`) keep the
 * dialog open with the reason next to them.
 */
@Component({
  selector: 'app-source-settings-dialog',
  standalone: true,
  imports: [
    FormsModule,
    Dialog,
    ConnectorFormHostComponent,
    HookPanelComponent,
    InboundAddressComponent,
    TabDirective,
    TabListDirective,
  ],
  template: `
    <app-dialog
      [heading]="source().name"
      [detail]="detail()"
      panelClass="max-w-2xl"
      [busy]="saving()"
      testId="source-settings"
      (closed)="dismiss()"
    >
      @if (hookAvailable()) {
        <div class="px-5 pt-3">
          <div class="tabs" appTabList i18n-aria-label aria-label="Source settings">
            @for (t of tabs; track t.id) {
              <button
                class="tab"
                [class.tab-active]="tab() === t.id"
                [id]="'source-tab-' + t.id"
                [appTab]="tab() === t.id"
                [controls]="'source-panel-' + t.id"
                (click)="tab.set(t.id)"
                [attr.data-testid]="'source-tab-' + t.id"
              >
                {{ t.label }}
              </button>
            }
          </div>
        </div>
      }

      @if (tab() === 'settings') {
        <form class="contents" (ngSubmit)="save()">
          <div
            class="dialog-body space-y-5"
            role="tabpanel"
            id="source-panel-settings"
            [attr.aria-labelledby]="
              hookAvailable() ? 'source-tab-settings' : 'source-settings-title'
            "
          >
            @if (problem(); as problem) {
              <p class="notice notice-danger" role="alert" data-testid="source-settings-problem">
                {{ problem }}
              </p>
            }
            <div>
              <label i18n class="label" for="edit-source-name">Name</label>
              <input
                id="edit-source-name"
                name="name"
                type="text"
                class="input"
                maxlength="200"
                [ngModel]="name()"
                (ngModelChange)="name.set($event)"
                data-testid="source-settings-name"
              />
            </div>
            @if (source().connectorType === 'InboundEmail') {
              <app-inbound-address
                [projectId]="projectId()"
                [source]="source()"
                (rotated)="inboundAddressChanged.emit($event)"
              />
            }
            @if (descriptor(); as descriptor) {
              <app-connector-form-host
                [descriptor]="descriptor"
                [projectId]="projectId()"
                [source]="source()"
              />
            }
          </div>
          <div class="dialog-footer">
            <button
              i18n
              type="button"
              class="btn btn-ghost"
              (click)="dismiss()"
              [disabled]="saving()"
            >
              Cancel
            </button>
            <button
              type="submit"
              class="btn btn-primary"
              [disabled]="saving() || !name().trim()"
              data-testid="source-settings-save"
            >
              @if (saving()) {
                <span class="spinner spinner-sm"></span>
                <ng-container i18n>Saving…</ng-container>
              } @else {
                <ng-container i18n>Save</ng-container>
              }
            </button>
          </div>
        </form>
      } @else {
        <div
          class="dialog-body"
          role="tabpanel"
          id="source-panel-hook"
          aria-labelledby="source-tab-hook"
        >
          @if (descriptor(); as descriptor) {
            <app-hook-panel
              [projectId]="projectId()"
              [source]="source()"
              [descriptor]="descriptor"
              (changed)="hookChanged.emit($event)"
            />
          }
        </div>
        <div class="dialog-footer">
          <button
            i18n
            type="button"
            class="btn btn-primary"
            (click)="dismiss()"
            data-testid="source-settings-done"
          >
            Done
          </button>
        </div>
      }
    </app-dialog>
  `,
})
export class SourceSettingsDialogComponent {
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly toast = inject(ToastService);
  private readonly catalog = inject(ConnectorCatalog);
  private readonly workspaces = inject(WorkspaceService);
  private readonly hooksOn = inject(APP_CONFIG).settings.hooks;
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  readonly projectId = input.required<string>();
  readonly source = input.required<Source>();
  readonly initialTab = input<SourceSettingsTab>('settings');
  readonly saved = output<Source>();
  readonly hookChanged = output<SourceHookSummary | null>();
  /** An inbound email source's address after Rotate. */
  readonly inboundAddressChanged = output<string>();
  readonly closed = output<void>();

  private readonly formHost = viewChild(ConnectorFormHostComponent);

  readonly tabs: { id: SourceSettingsTab; label: string }[] = [
    { id: 'settings', label: $localize`Settings` },
    { id: 'hook', label: $localize`Hook` },
  ];

  readonly descriptor = computed(() => this.catalog.descriptor(this.source().connectorType));
  /** What kind of source, and what it reads. */
  readonly detail = computed(() =>
    [connectorLabel(this.source().connectorType), sourceTarget(this.source())]
      .filter(Boolean)
      .join(' · ')
  );
  /** Hooks are on here, the person can edit, and the connector can have one. */
  readonly hookAvailable = computed(
    () =>
      this.hooksOn && this.workspaces.canEdit() && !NO_HOOK.includes(this.source().connectorType)
  );
  readonly tab = linkedSignal<SourceSettingsTab>(() =>
    this.initialTab() === 'hook' && this.hookAvailable() ? 'hook' : 'settings'
  );
  readonly name = linkedSignal(() => this.source().name);
  readonly saving = signal(false);
  readonly problem = signal<string | null>(null);

  constructor() {
    this.catalog.load();
  }

  save(): void {
    const form = this.formHost();
    const name = this.name().trim();
    if (!form || !name || this.saving()) return;
    const value = form.value();
    if (value.kind === 'invalid') {
      this.focus('[aria-invalid="true"]');
      return;
    }
    const source = this.source();
    this.problem.set(null);
    this.saving.set(true);
    this.sourcesApi
      .update(this.projectId(), source.id, {
        name,
        connectionConfig: value.kind === 'config' ? value.config : source.connectionConfig,
      })
      .subscribe({
        next: (updated) => {
          this.saving.set(false);
          this.toast.success($localize`${updated.name}:name: saved.`);
          this.saved.emit(updated);
        },
        // The error interceptor shows the server's message; here the form says where.
        error: (error: unknown) => {
          this.saving.set(false);
          this.onRefused(asProblem(error));
        },
      });
  }

  dismiss(): void {
    if (!this.saving()) this.closed.emit();
  }

  private onRefused(problem: SecretsProblem | null): void {
    if (problem?.type === SOURCE_PROBLEMS.secretRequired) {
      const keys = problem.keys ?? [];
      const asked = keys.length > 0 && this.formHost()?.requireSecrets(keys);
      if (!asked) {
        this.problem.set(
          keys.length
            ? $localize`The source now points somewhere else. Enter this again, or leave it empty to remove it: ${listOf(keys)}:settings:.`
            : $localize`The source now points somewhere else, so its saved secrets must be entered again.`
        );
      }
    } else if (problem?.type === SOURCE_PROBLEMS.invalidConfig) {
      this.problem.set(
        problem.detail
          ? $localize`These settings were refused: ${problem.detail}:detail:`
          : $localize`These settings were refused.`
      );
    }
  }

  private focus(selector: string): void {
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus(), {
      injector: this.injector,
    });
  }
}
