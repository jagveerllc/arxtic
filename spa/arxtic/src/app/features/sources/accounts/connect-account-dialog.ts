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
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { problemCode } from '@jagveerllc/platform/http';
import { SourcesApiService } from '@/core/services/sources-api';
import { ToastService, Dialog } from '@jagveerllc/platform/ui';
import { SOURCE_PROBLEMS, type CredentialKind, type CredentialProvider } from '@/api/sources';
import { ConnectorCatalog } from '../connector-catalog';
import { SourceIconComponent } from '../source-icon';
import {
  ConfigFieldsComponent,
  type FieldErrors,
  type FieldValues,
  buildConfig,
  initialValues,
} from '../connector-forms/config-fields';
import { listOf } from '@/shared/utils/words';
import { ConnectFlow } from './connect-flow';
import { ProjectCredentialsStore } from './credentials.store';
import { PROVIDERS, SHARED_ACCOUNT_NOTE, providerLabel } from './providers';

/**
 * Connects an account to a project (CONTRACTS C33.4, C33.5, C35.2): the ways the catalog offers for the provider, as
 * the GitHub App's installation, the provider's sign-in, or a pasted token. Without a provider, it first asks which.
 * A project's accounts serve everyone who can edit it, and the dialog says so.
 */
@Component({
  selector: 'app-connect-account-dialog',
  standalone: true,
  imports: [FormsModule, Dialog, ConfigFieldsComponent, SourceIconComponent],
  template: `
    <app-dialog
      [heading]="heading()"
      [detail]="sharedNote"
      [busy]="saving()"
      testId="connect-account-dialog"
      (closed)="dismiss()"
    >
      @if (chosen(); as provider) {
        <form class="contents" (ngSubmit)="submitToken()">
          <div class="dialog-body space-y-5">
            <p i18n class="text-sm text-fg-2">
              A dedicated account that reaches only what this project needs is safest.
            </p>
            @if (replaceNote(); as note) {
              <p class="notice notice-info" data-testid="connect-replaces">{{ note }}</p>
            }
            @if (kinds().length === 0) {
              <p i18n class="notice notice-warning" data-testid="connect-not-set-up">
                {{ label() }} isn't set up on this server. An administrator can turn it on.
              </p>
            }
            @if (kinds().includes('GitHubApp')) {
              <div data-testid="connect-github-app">
                <button
                  type="button"
                  class="btn btn-primary"
                  (click)="flow.start(provider, projectId())"
                  [disabled]="flow.starting() !== null"
                  data-testid="connect-install-app"
                >
                  @if (flow.starting() === provider) {
                    <span class="spinner spinner-sm"></span>
                  }
                  <ng-container i18n>Install the GitHub App</ng-container>
                </button>
                <p i18n class="hint">
                  On GitHub you choose the repositories to share, with read-only access to their
                  contents. Pushes then bring checks through the App, with no hook to set up.
                </p>
              </div>
            }
            @if (kinds().includes('OAuth')) {
              <div data-testid="connect-oauth">
                <button
                  type="button"
                  class="btn btn-primary"
                  (click)="flow.start(provider, projectId())"
                  [disabled]="flow.starting() !== null"
                  data-testid="connect-oauth-button"
                >
                  @if (flow.starting() === provider) {
                    <span class="spinner spinner-sm"></span>
                  }
                  <ng-container i18n>Continue to {{ label() }}</ng-container>
                </button>
                <p i18n class="hint">You sign in on {{ label() }}, in a window of its own.</p>
              </div>
            }
            @if (tokenCopy(); as copy) {
              @if (kinds().includes('OAuth') || kinds().includes('GitHubApp')) {
                <p i18n class="text-xs font-medium tracking-wide text-fg-3 uppercase">
                  Or paste a token
                </p>
              }
              <div class="space-y-4" data-testid="connect-token">
                <!-- Account settings first (Jira's site), then the token for it. -->
                @if (copy.metadata.length) {
                  <app-config-fields
                    [fields]="copy.metadata"
                    idPrefix="connect-meta"
                    [(values)]="metadata"
                    [errors]="metadataErrors()"
                  />
                }
                <div>
                  <label class="label" for="connect-token">{{ copy.label }}</label>
                  <input
                    id="connect-token"
                    name="token"
                    type="password"
                    class="input font-mono"
                    autocomplete="off"
                    [placeholder]="copy.placeholder"
                    [(ngModel)]="token"
                    [attr.aria-invalid]="tokenError() ? true : null"
                    aria-describedby="connect-token-help"
                    data-testid="connect-token-input"
                  />
                  <p class="hint" id="connect-token-help">{{ copy.help }}</p>
                  @if (tokenError(); as error) {
                    <p class="field-error" data-testid="connect-token-error">{{ error }}</p>
                  }
                </div>
              </div>
            }
          </div>
          <div class="dialog-footer">
            @if (askedProvider() === null) {
              <button
                i18n
                type="button"
                class="btn btn-ghost mr-auto"
                (click)="back()"
                [disabled]="saving()"
              >
                Back
              </button>
            }
            <button
              i18n
              type="button"
              class="btn btn-ghost"
              (click)="dismiss()"
              [disabled]="saving()"
            >
              Cancel
            </button>
            @if (tokenCopy()) {
              <button
                type="submit"
                class="btn btn-primary"
                [disabled]="saving()"
                data-testid="connect-token-submit"
              >
                @if (saving()) {
                  <span class="spinner spinner-sm"></span>
                  <ng-container i18n>Connecting…</ng-container>
                } @else {
                  <ng-container i18n>Connect</ng-container>
                }
              </button>
            }
          </div>
        </form>
      } @else {
        <div class="dialog-body">
          @if (catalog.connectableProviders().length === 0) {
            <p i18n class="text-sm text-fg-3" data-testid="connect-none">
              This server has no connectors that read through an account.
            </p>
          } @else {
            <ul class="space-y-2" i18n-aria-label aria-label="Providers">
              @for (provider of catalog.connectableProviders(); track provider) {
                <li>
                  <button
                    type="button"
                    class="flex w-full items-center gap-3 rounded-lg border border-line px-3 py-2.5 text-left transition-colors hover:border-line-strong hover:bg-surface-2"
                    [attr.autofocus]="$first ? '' : null"
                    (click)="pick(provider)"
                    [attr.data-testid]="'connect-pick-' + provider"
                  >
                    <app-source-icon [type]="icon(provider)" />
                    <span class="min-w-0 flex-1">
                      <span class="block text-sm font-medium text-fg">{{ name(provider) }}</span>
                      <span class="block truncate text-xs text-fg-3">{{ pickHint(provider) }}</span>
                    </span>
                    @if (store.credential(provider); as credential) {
                      <span class="badge" [class.badge-success]="credential.status === 'Active'">
                        {{ credential.status === 'Active' ? text.connected : text.attention }}
                      </span>
                    }
                  </button>
                </li>
              }
            </ul>
          }
        </div>
        <div class="dialog-footer">
          <button i18n type="button" class="btn btn-ghost" (click)="dismiss()">Cancel</button>
        </div>
      }
    </app-dialog>
  `,
})
export class ConnectAccountDialogComponent {
  /** Words the template chooses between. */
  readonly text = {
    connected: $localize`Connected`,
    attention: $localize`Needs attention`,
  };
  readonly heading = computed(() =>
    this.chosen() ? $localize`Connect ${this.label()}:account:` : $localize`Connect an account`
  );
  private readonly api = inject(SourcesApiService);
  private readonly toast = inject(ToastService);
  readonly catalog = inject(ConnectorCatalog);
  readonly store = inject(ProjectCredentialsStore);
  readonly flow = inject(ConnectFlow);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  readonly projectId = input.required<string>();
  /** The provider to connect; without one, the dialog lists those this server can connect. */
  readonly provider = input<CredentialProvider | null>(null);
  readonly closed = output<void>();

  readonly sharedNote = SHARED_ACCOUNT_NOTE;
  readonly askedProvider = this.provider;
  readonly picked = linkedSignal<CredentialProvider | null>(() => this.provider());
  readonly chosen = this.picked.asReadonly();

  readonly label = computed(() => providerLabel(this.chosen()));
  readonly existing = computed(() => {
    const provider = this.chosen();
    return provider ? this.store.credential(provider) : undefined;
  });
  /**
   * What connecting does to the account connected now. A working GitHub App connection isn't replaced by installing
   * the App again: that only refreshes the repositories it may read, and another installation needs this one
   * disconnected first (by whoever connected it, an Owner or an Admin).
   */
  readonly replaceNote = computed(() => {
    const existing = this.existing();
    if (!existing) return null;
    if (existing.kind === 'GitHubApp' && existing.status === 'Active') {
      const next = existing.canDisconnect
        ? $localize`To use another installation, disconnect it first.`
        : $localize`To use another installation, it must be disconnected first, by whoever connected it, an Owner or an Admin.`;
      return $localize`${existing.label}:account: is connected through the GitHub App. Installing it again refreshes which repositories it may read. ${next}:next:`;
    }
    return $localize`${existing.label}:label: is connected now. Connecting another account replaces it.`;
  });
  /** The ways to connect the catalog offers for the provider, from connectors that are set up. */
  readonly kinds = computed<CredentialKind[]>(() => {
    const provider = this.chosen();
    if (!provider) return [];
    const kinds = new Set<CredentialKind>();
    for (const d of this.catalog.forProvider(provider)) {
      if (d.available) d.credentialKinds.forEach((kind) => kinds.add(kind));
    }
    return [...kinds];
  });
  readonly tokenCopy = computed(() => {
    const provider = this.chosen();
    return provider && this.kinds().includes('Token') ? (PROVIDERS[provider].token ?? null) : null;
  });

  readonly token = signal('');
  readonly tokenError = signal<string | null>(null);
  readonly metadata = linkedSignal<FieldValues>(() =>
    initialValues(this.tokenCopy()?.metadata ?? [], {})
  );
  readonly metadataErrors = signal<FieldErrors>({});
  readonly saving = signal(false);

  constructor() {
    this.catalog.load();
    this.flow.connected.pipe(takeUntilDestroyed()).subscribe((provider) => {
      if (provider === this.chosen()) this.closed.emit();
    });
  }

  name(provider: CredentialProvider): string {
    return PROVIDERS[provider].label;
  }

  icon(provider: CredentialProvider) {
    return PROVIDERS[provider].icon;
  }

  /** "Google Drive · Sign in": what reads through the account, when that isn't just the provider, and how to connect. */
  pickHint(provider: CredentialProvider): string {
    const available = this.catalog.forProvider(provider).filter((d) => d.available);
    const connectors = available
      .map((d) => d.label)
      .filter((label) => label !== PROVIDERS[provider].label);
    const kinds = new Set(available.flatMap((d) => d.credentialKinds));
    const ways = [
      kinds.has('GitHubApp') ? 'GitHub App' : null,
      kinds.has('OAuth') ? $localize`Sign in` : null,
      kinds.has('Token') ? $localize`Token` : null,
    ].filter((way) => way !== null);
    return [connectors.join(', '), listOf(ways, 'disjunction')].filter(Boolean).join(' · ');
  }

  pick(provider: CredentialProvider): void {
    this.picked.set(provider);
    this.focusFirst();
  }

  back(): void {
    this.picked.set(null);
    this.token.set('');
    this.tokenError.set(null);
    this.focusFirst();
  }

  /** The content changed under the focus: the first field, else the first button of the dialog's body. */
  private focusFirst(): void {
    afterNextRender(
      () => {
        const body = this.host.nativeElement.querySelector('.dialog-body');
        body
          ?.querySelector<HTMLElement>(
            'input:not([disabled]), select:not([disabled]), button:not([disabled])'
          )
          ?.focus();
      },
      { injector: this.injector }
    );
  }

  submitToken(): void {
    const provider = this.chosen();
    const copy = this.tokenCopy();
    const token = this.token().trim();
    if (!provider || !copy || this.saving()) return;
    // The button stays enabled, so Enter right after a paste always submits; an empty field says so instead.
    if (!token) {
      this.tokenError.set($localize`Paste the token.`);
      return;
    }
    const metadata = buildConfig(copy.metadata, this.metadata());
    if (!metadata.ok) {
      this.metadataErrors.set(metadata.errors);
      return;
    }
    this.metadataErrors.set({});
    this.tokenError.set(null);
    this.saving.set(true);
    const projectId = this.projectId();
    const body = Object.keys(metadata.config).length
      ? { token, metadata: metadata.config as Record<string, string> }
      : { token };
    this.api.putToken(projectId, provider, body).subscribe({
      next: (credential) => {
        this.saving.set(false);
        this.store.upsert(projectId, credential);
        this.toast.success($localize`${PROVIDERS[provider].label}:label: connected.`);
        this.closed.emit();
      },
      error: (error: unknown) => {
        this.saving.set(false);
        // The error interceptor shows the server's message; the field says which one it's about.
        if (problemCode(error) === SOURCE_PROBLEMS.credentialRejected) {
          this.tokenError.set(
            $localize`${PROVIDERS[provider].label}:label: didn't accept this token.`
          );
        }
      },
    });
  }

  dismiss(): void {
    if (!this.saving()) this.closed.emit();
  }
}
