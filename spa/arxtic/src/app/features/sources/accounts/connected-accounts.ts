import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { SourcesApiService } from '@/core/services/sources-api';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { CredentialProvider, ProjectCredential } from '@/api/sources';
import { ConnectorCatalog } from '../connector-catalog';
import { SourceIconComponent } from '../source-icon';
import { ConnectAccountDialogComponent } from './connect-account-dialog';
import { ConnectFlow } from './connect-flow';
import { ProjectCredentialsStore } from './credentials.store';
import { PROVIDERS, providerLabel } from './providers';
import { counted, listOf } from '@/shared/utils/words';

/**
 * A project's connected accounts (CONTRACTS C33.4), on its Sources tab: who connected each and when, Reconnect when
 * the provider stopped accepting it, Disconnect for the person who connected it or an Owner or Admin. Shown when the
 * project has accounts, or this server can connect one.
 */
@Component({
  selector: 'app-connected-accounts',
  standalone: true,
  imports: [
    ConfirmDialogComponent,
    ConnectAccountDialogComponent,
    RelativeTimePipe,
    SourceIconComponent,
  ],
  template: `
    @if (shown()) {
      <section class="mb-8" aria-labelledby="accounts-title" data-testid="connected-accounts">
        <div class="section-header">
          <h2 i18n id="accounts-title" class="section-title">
            Connected accounts <span class="font-normal text-fg-3">{{ credentials().length }}</span>
          </h2>
          @if (workspaces.canEdit() && catalog.connectableProviders().length > 0) {
            <button
              i18n
              type="button"
              class="btn btn-secondary"
              (click)="connecting.set({ provider: null })"
              data-testid="connect-account"
            >
              Connect an account
            </button>
          }
        </div>

        @switch (store.status()) {
          @case ('loading') {
            <div class="card-flush" aria-busy="true">
              <div class="list-row">
                <div class="skeleton size-9 rounded-lg"></div>
                <div class="flex-1"><div class="skeleton h-4 w-40"></div></div>
              </div>
            </div>
          }
          @case ('error') {
            <p class="notice notice-danger" data-testid="accounts-error">
              <ng-container i18n>The connected accounts couldn't be loaded.</ng-container>&ngsp;
              <button i18n type="button" class="link" (click)="reload()">Try again</button>
            </p>
          }
          @default {
            @if (credentials().length === 0) {
              <p i18n class="text-sm text-fg-3" data-testid="accounts-empty">
                Sources from {{ connectableNames() }} read through an account connected here.
              </p>
            } @else {
              <div class="card-flush" data-testid="accounts">
                @for (credential of credentials(); track credential.id) {
                  <div class="list-row flex-wrap gap-y-3" data-testid="account-row">
                    <div class="flex min-w-0 flex-1 basis-64 items-center gap-4">
                      <app-source-icon [type]="icon(credential.provider)" />
                      <div class="min-w-0">
                        <p class="flex flex-wrap items-center gap-2">
                          <span
                            class="truncate text-sm font-medium text-fg"
                            data-testid="account-label"
                            >{{ credential.label }}</span
                          >
                          @if (credential.status === 'NeedsReconnect') {
                            <span i18n class="badge badge-warning" data-testid="account-status"
                              >Needs reconnecting</span
                            >
                          }
                        </p>
                        <p class="mt-0.5 flex flex-wrap items-center gap-x-2 text-xs text-fg-3">
                          <span>{{ kindLabel(credential) }}</span>
                          @if (credential.account) {
                            <span class="text-fg-4" aria-hidden="true">&middot;</span>
                            <span class="truncate">{{ credential.account }}</span>
                          }
                          @if (credential.files?.length; as count) {
                            <span class="text-fg-4" aria-hidden="true">&middot;</span>
                            <span data-testid="account-files">{{ counted.files(count) }}</span>
                          }
                          <span class="text-fg-4" aria-hidden="true">&middot;</span>
                          <span data-testid="account-connected-by">
                            <ng-container i18n>Connected</ng-container>
                            @if (credential.connectedBy) {
                              &ngsp;<ng-container i18n
                                >by {{ credential.connectedBy.name }}</ng-container
                              >
                            }
                            {{ credential.connectedAt | relativeTime }}
                          </span>
                        </p>
                        @if (credential.status === 'NeedsReconnect') {
                          <p i18n class="mt-1 text-xs text-warning-fg">
                            {{ name(credential.provider) }} stopped accepting this connection. Its
                            sources fail their checks until it's connected again.
                          </p>
                        }
                      </div>
                    </div>
                    @if (workspaces.canEdit()) {
                      <div class="ml-auto flex items-center gap-2">
                        @if (credential.status !== 'Active') {
                          <button
                            i18n
                            type="button"
                            class="btn btn-secondary btn-sm"
                            (click)="reconnect(credential)"
                            [disabled]="flow.starting() !== null"
                            [attr.aria-label]="text.reconnect(credential.label)"
                            data-testid="account-reconnect"
                          >
                            Reconnect
                          </button>
                        }
                        @if (credential.canDisconnect) {
                          <button
                            type="button"
                            class="btn btn-danger-subtle btn-sm"
                            (click)="pendingDisconnect.set(credential)"
                            [disabled]="disconnecting() === credential.id"
                            [attr.aria-label]="text.disconnect(credential.label)"
                            data-testid="account-disconnect"
                          >
                            @if (disconnecting() === credential.id) {
                              <span class="spinner spinner-sm"></span>
                            }
                            <ng-container i18n>Disconnect</ng-container>
                          </button>
                        }
                      </div>
                    }
                  </div>
                }
              </div>
            }
          }
        }
      </section>
    }

    @if (connecting(); as request) {
      <app-connect-account-dialog
        [projectId]="projectId()"
        [provider]="request.provider"
        (closed)="connecting.set(null)"
      />
    }

    @if (pendingDisconnect(); as credential) {
      <app-confirm-dialog
        i18n-title
        title="Disconnect {{ credential.label }}?"
        [message]="disconnectMessage(credential)"
        i18n-confirmLabel
        confirmLabel="Disconnect"
        [busy]="disconnecting() !== null"
        (confirmed)="disconnect(credential)"
        (cancelled)="pendingDisconnect.set(null)"
      />
    }
  `,
})
export class ConnectedAccountsComponent {
  readonly text = {
    reconnect: (account: string) => $localize`Reconnect ${account}:account:`,
    disconnect: (account: string) => $localize`Disconnect ${account}:account:`,
  };
  readonly counted = counted;
  private readonly api = inject(SourcesApiService);
  private readonly toast = inject(ToastService);
  readonly workspaces = inject(WorkspaceService);
  readonly catalog = inject(ConnectorCatalog);
  readonly store = inject(ProjectCredentialsStore);
  readonly flow = inject(ConnectFlow);

  readonly projectId = input.required<string>();

  readonly connecting = signal<{ provider: CredentialProvider | null } | null>(null);
  readonly pendingDisconnect = signal<ProjectCredential | null>(null);
  readonly disconnecting = signal<string | null>(null);

  readonly credentials = computed(() =>
    this.store.projectId() === this.projectId() ? this.store.credentials() : []
  );
  /** Shown with accounts, when this server can connect one, and when they couldn't be loaded. */
  readonly shown = computed(
    () =>
      this.credentials().length > 0 ||
      this.catalog.connectableProviders().length > 0 ||
      this.store.status() === 'error'
  );
  readonly connectableNames = computed(() =>
    listOf(
      this.catalog
        .descriptors()
        .filter((d) => d.credentialProvider && d.available && d.credentialKinds.length > 0)
        .map((d) => d.label)
    )
  );

  constructor() {
    this.catalog.load();
    effect(() => {
      const projectId = this.projectId();
      untracked(() => this.store.load(projectId, { force: true }));
    });
  }

  name(provider: CredentialProvider): string {
    return providerLabel(provider);
  }

  icon(provider: CredentialProvider) {
    return PROVIDERS[provider]?.icon ?? 'Api';
  }

  kindLabel(credential: ProjectCredential): string {
    switch (credential.kind) {
      case 'GitHubApp':
        return 'GitHub App';
      case 'OAuth':
        return $localize`Signed in`;
      default:
        return $localize`Token`;
    }
  }

  disconnectMessage(credential: ProjectCredential): string {
    const what =
      credential.kind === 'GitHubApp'
        ? $localize`The App stays installed on GitHub; uninstall it there to remove its access.`
        : $localize`${this.name(credential.provider)}:name: is asked to revoke it too, where it can.`;
    const next =
      credential.provider === 'google'
        ? $localize`Sources that read through it fail their next check until their files are chosen again.`
        : $localize`Sources that read through it fail their next check until an account is connected again.`;
    return `${next} ${what}`;
  }

  reload(): void {
    this.store.load(this.projectId(), { force: true });
  }

  /** The way it was connected: the provider's window or the App again, else a new token. */
  reconnect(credential: ProjectCredential): void {
    if (credential.kind === 'Token') {
      this.connecting.set({ provider: credential.provider });
    } else {
      this.flow.start(credential.provider, this.projectId());
    }
  }

  disconnect(credential: ProjectCredential): void {
    const projectId = this.projectId();
    this.disconnecting.set(credential.id);
    this.api.disconnect(projectId, credential.id).subscribe({
      next: () => {
        this.disconnecting.set(null);
        this.pendingDisconnect.set(null);
        this.store.remove(projectId, credential.id);
        this.toast.success($localize`${credential.label}:label: disconnected.`);
      },
      error: () => {
        this.disconnecting.set(null);
        this.pendingDisconnect.set(null);
      },
    });
  }
}
