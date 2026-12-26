import {
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  input,
  linkedSignal,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { ConnectFlow } from '../accounts/connect-flow';
import { ProjectCredentialsStore } from '../accounts/credentials.store';
import {
  type ConnectorForm,
  type ConnectorFormValue,
  omit,
  parseConfig,
  text,
} from './connector-form';

type GitHubMode = 'file' | 'repo' | 'commits' | 'tree' | 'releases';

const MODES: { value: GitHubMode; label: string; description: string }[] = [
  {
    value: 'repo',
    label: $localize`Full repo`,
    description: $localize`Reads the text files in the repository.`,
  },
  {
    value: 'file',
    label: $localize`Single file`,
    description: $localize`Reads one file. Without a path, the README.`,
  },
  {
    value: 'commits',
    label: $localize`Commits`,
    description: $localize`Reads recent commit messages and authors.`,
  },
  {
    value: 'tree',
    label: $localize`File tree`,
    description: $localize`Reads the files and folders, without their content.`,
  },
  {
    value: 'releases',
    label: $localize`Releases`,
    description: $localize`Reads the latest releases; each new release is a new item.`,
  },
];

/**
 * A GitHub repository (CONTRACTS C35.3). It reads with, first match wins: the source's own fine-grained token, the
 * project's GitHub App installation, or nothing (public repositories). Installing the App is offered when the server
 * has one; a token always works.
 */
@Component({
  selector: 'app-github-form',
  standalone: true,
  imports: [FormsModule],
  template: `
    <div class="space-y-4" data-testid="github-form">
      @if (installation(); as installation) {
        @if (installation.status === 'Active') {
          <p i18n class="notice notice-success" data-testid="github-app-installed">
            Reads through the GitHub App installed on
            {{ installation.account || installation.label }}. A token below is used first, for a
            repository the App can't see.
          </p>
        } @else {
          <p i18n class="notice notice-warning" data-testid="github-app-broken">
            The GitHub App installation on {{ installation.account || installation.label }} was
            removed or suspended. Install it again under Connected accounts, or use a token below.
          </p>
        }
      } @else if (appAvailable && canEdit()) {
        <div class="rounded-lg border border-line bg-surface-2 p-4" data-testid="github-install">
          <p i18n class="text-sm font-medium text-fg">
            Private repositories: install the GitHub App, or use a token
          </p>
          <p i18n class="mt-1 text-xs text-fg-3">
            On GitHub you pick the repositories to share, and pushes bring checks at once. Public
            repositories need neither.
          </p>
          <button
            type="button"
            class="btn btn-secondary btn-sm mt-3"
            (click)="install()"
            [disabled]="connect.starting() !== null"
            data-testid="github-install-app"
          >
            @if (connect.starting() === 'github') {
              <span class="spinner spinner-sm"></span>
            }
            <ng-container i18n>Install the GitHub App</ng-container>
          </button>
        </div>
      } @else {
        <p i18n class="text-xs text-fg-2" data-testid="github-token-note">
          Public repositories need no token. For a private repository, add a fine-grained personal
          access token below.
        </p>
      }

      <fieldset>
        <legend i18n class="label">Mode</legend>
        <div class="grid grid-cols-2 gap-2 sm:grid-cols-5">
          @for (m of modes; track m.value) {
            <button
              type="button"
              (click)="mode.set(m.value)"
              class="rounded-lg border px-3 py-2 text-center text-xs font-medium transition-colors"
              [attr.aria-pressed]="mode() === m.value"
              [attr.data-testid]="'github-mode-' + m.value"
              [class]="
                mode() === m.value
                  ? 'border-accent-line bg-accent-soft text-fg'
                  : 'border-line text-fg-2 hover:border-line-strong hover:text-fg'
              "
            >
              {{ m.label }}
            </button>
          }
        </div>
        <p class="hint">{{ modeDescription() }}</p>
      </fieldset>
      <div class="grid gap-4 sm:grid-cols-2">
        <div>
          <label i18n class="label" [for]="idp() + 'source-field-3'">Owner</label>
          <input
            [id]="idp() + 'source-field-3'"
            type="text"
            [(ngModel)]="owner"
            placeholder="octocat"
            class="input"
            autocomplete="off"
            data-testid="github-owner"
          />
        </div>
        <div>
          <label i18n class="label" [for]="idp() + 'source-field-4'">Repository</label>
          <input
            [id]="idp() + 'source-field-4'"
            type="text"
            [(ngModel)]="repo"
            placeholder="hello-world"
            class="input"
            autocomplete="off"
            data-testid="github-repo"
          />
        </div>
      </div>
      @if (repoError(); as error) {
        <p class="field-error -mt-2" data-testid="github-repo-error">{{ error }}</p>
      }
      @if (mode() !== 'commits' && mode() !== 'releases') {
        <div>
          <label i18n class="label" [for]="idp() + 'source-field-5'">
            {{ mode() === 'file' ? text.filePath : text.pathFilter }}
            <span class="font-normal text-fg-3 normal-case">(optional)</span>
          </label>
          <input
            [id]="idp() + 'source-field-5'"
            type="text"
            [(ngModel)]="path"
            [placeholder]="mode() === 'file' ? 'README.md' : 'src/'"
            class="input"
            autocomplete="off"
          />
        </div>
      }
      <div>
        <label i18n class="label" [for]="idp() + 'source-field-6'">
          Branch <span class="font-normal text-fg-3 normal-case">(optional)</span>
        </label>
        <input
          [id]="idp() + 'source-field-6'"
          type="text"
          [(ngModel)]="branch"
          placeholder="main"
          class="input"
          autocomplete="off"
        />
      </div>
      <div>
        <label i18n [for]="idp() + 'github-token'" class="label">
          Fine-grained token <span class="font-normal text-fg-3 normal-case">(optional)</span>
        </label>
        <input
          [id]="idp() + 'github-token'"
          type="password"
          [(ngModel)]="token"
          [placeholder]="source()?.hasToken ? text.saved : 'github_pat_…'"
          autocomplete="off"
          class="input w-full font-mono"
          [attr.aria-invalid]="tokenNeeded() ? true : null"
          [attr.aria-describedby]="idp() + 'github-token-help'"
          data-testid="github-token"
        />
        <p i18n class="hint" [id]="idp() + 'github-token-help'">
          A fine-grained personal access token for this repository only, with read-only access to
          its contents. It's stored with this source and never shown again.
        </p>
        @if (tokenNeeded()) {
          <p i18n class="field-error" data-testid="github-token-needed">
            The source now reads another repository, so enter its token again, or remove the saved
            one.
          </p>
        }
        @if (source()?.hasToken) {
          <label class="mt-2 flex items-center gap-2 text-sm text-fg-2">
            <input
              type="checkbox"
              class="checkbox"
              [(ngModel)]="removeToken"
              data-testid="github-token-remove"
            />
            <ng-container i18n>Remove the saved token</ng-container>
          </label>
        }
      </div>
    </div>
  `,
})
export class GitHubFormComponent implements ConnectorForm {
  /** Words the template chooses between. */
  readonly text = {
    filePath: $localize`File path`,
    pathFilter: $localize`Path filter`,
    saved: $localize`Saved. Leave empty to keep it.`,
  };
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);
  private readonly credentials = inject(ProjectCredentialsStore);
  private readonly workspaces = inject(WorkspaceService);
  readonly connect = inject(ConnectFlow);

  /** The server has a GitHub App, so projects can install it (`features.connectors.githubApp`). */
  readonly appAvailable = inject(APP_CONFIG).settings.connectors.githubApp;
  readonly canEdit = this.workspaces.canEdit;
  readonly modes = MODES;

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));
  readonly mode = linkedSignal<GitHubMode>(() => {
    const stored = text(this.stored(), 'mode') as GitHubMode;
    return MODES.some((m) => m.value === stored) ? stored : this.source() ? 'file' : 'repo';
  });
  readonly owner = linkedSignal(() => text(this.stored(), 'owner'));
  readonly repo = linkedSignal(() => text(this.stored(), 'repo'));
  readonly path = linkedSignal(() => text(this.stored(), 'path'));
  readonly branch = linkedSignal(() => text(this.stored(), 'branch'));
  readonly token = signal('');
  readonly removeToken = signal(false);
  readonly tokenNeeded = signal(false);
  readonly repoError = signal<string | null>(null);

  readonly modeDescription = computed(
    () => MODES.find((m) => m.value === this.mode())?.description ?? ''
  );

  /** The project's App installation, if any. */
  readonly installation = computed(() => this.credentials.credential('github') ?? null);

  constructor() {
    afterNextRender(() => this.credentials.load(this.projectId()));
  }

  install(): void {
    this.connect.start('github', this.projectId());
  }

  value(): ConnectorFormValue {
    const owner = this.owner().trim();
    const repo = this.repo().trim();
    if (!owner || !repo) {
      const error = $localize`Enter the repository owner and name.`;
      this.repoError.set(error);
      return { kind: 'invalid', error };
    }
    this.repoError.set(null);
    const token = this.token().trim();
    if (this.tokenNeeded() && !token && !this.removeToken()) {
      return { kind: 'invalid', error: $localize`Enter the token again, or remove the saved one.` };
    }
    const mode = this.mode();
    const config: Record<string, unknown> = {
      ...omit(this.stored(), 'owner', 'repo', 'mode', 'path', 'branch'),
      owner,
      repo,
      mode,
    };
    // Commits and releases read the whole repository; a path typed in another mode is left out.
    if (this.path().trim() && mode !== 'commits' && mode !== 'releases') {
      config['path'] = this.path().trim();
    }
    if (this.branch().trim()) config['branch'] = this.branch().trim();
    // A token typed wins. Editing, "remove" sends it empty; left out, the saved one is kept (same repository only).
    if (token) {
      config['token'] = token;
    } else if (this.removeToken()) {
      config['token'] = '';
    }
    return { kind: 'config', config: JSON.stringify(config) };
  }

  requireSecrets(keys: readonly string[]): void {
    if (!keys.some((key) => key.toLowerCase() === 'token')) return;
    this.tokenNeeded.set(true);
    afterNextRender(
      () =>
        this.host.nativeElement.querySelector<HTMLElement>('[data-testid="github-token"]')?.focus(),
      {
        injector: this.injector,
      }
    );
  }
}
