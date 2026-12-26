import {
  Component,
  computed,
  effect,
  inject,
  input,
  linkedSignal,
  output,
  signal,
  untracked,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { SourcesApiService } from '@/core/services/sources-api';
import { ConfirmDialogComponent, CopyField, ToastService } from '@jagveerllc/platform/ui';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { checkMessage } from '../source-display';
import type {
  ConnectorDescriptor,
  HookMode,
  PutSourceHookRequest,
  SourceHook,
} from '@/api/sources';
import type { Source, SourceHookSummary } from '@/api/types';
import { ProjectCredentialsStore } from '../accounts/credentials.store';
import { providerLabel } from '../accounts/providers';

const MODE_LABELS: Record<HookMode, string> = {
  Token: $localize`Secret token: any sender`,
  GitHub: $localize`GitHub signature`,
  Jira: $localize`Jira signature`,
  Linear: $localize`Linear signature`,
};

type HookState = 'loading' | 'none' | 'ready' | 'error';

/**
 * A source's hook (CONTRACTS C34.2): a URL another service posts to when something changes, so Arxtic checks the
 * source then rather than at its next scheduled check. On or off, how requests prove who sent them (the mode), the URL
 * and secret to paste into the sender, when one last arrived, and Rotate. "Check now" asks for a check by hand.
 * For editors, and only when this server has hooks on.
 */
@Component({
  selector: 'app-hook-panel',
  standalone: true,
  imports: [FormsModule, NgTemplateOutlet, ConfirmDialogComponent, CopyField, RelativeTimePipe],
  host: { class: 'block' },
  template: `
    <section class="space-y-5" aria-labelledby="hook-title" data-testid="hook-panel">
      <div class="flex flex-wrap items-start justify-between gap-3">
        <div class="min-w-0 flex-1 basis-56">
          <h3 i18n id="hook-title" class="text-sm font-medium text-fg">
            Check when something changes
          </h3>
          <p i18n class="mt-1 text-xs text-fg-3">
            Another service can ask for a check of this source as soon as something changes, instead
            of waiting for the next scheduled one.
          </p>
        </div>
        <button
          type="button"
          class="btn btn-secondary btn-sm shrink-0"
          (click)="checkNow()"
          [disabled]="checking()"
          data-testid="check-now"
        >
          @if (checking()) {
            <span class="spinner spinner-sm"></span>
          }
          <ng-container i18n>Check now</ng-container>
        </button>
      </div>

      @if (appHookNote(); as note) {
        <p class="notice notice-info" data-testid="hook-app-note">{{ note }}</p>
      }

      @switch (state()) {
        @case ('loading') {
          <div class="space-y-2" aria-busy="true">
            <div class="skeleton h-4 w-48"></div>
            <div class="skeleton h-9 w-full"></div>
          </div>
        }
        @case ('error') {
          <p class="notice notice-danger" data-testid="hook-error">
            <ng-container i18n>The hook couldn't be loaded.</ng-container>&ngsp;
            <button i18n type="button" class="link" (click)="load()">Try again</button>
          </p>
        }
        @case ('none') {
          <div class="space-y-4" data-testid="hook-off">
            <ng-container *ngTemplateOutlet="modeFields" />
            <button
              type="button"
              class="btn btn-primary"
              (click)="create()"
              [disabled]="busy()"
              data-testid="hook-create"
            >
              @if (busy()) {
                <span class="spinner spinner-sm"></span>
              }
              <ng-container i18n>Turn on a hook</ng-container>
            </button>
          </div>
        }
        @case ('ready') {
          @if (hook(); as hook) {
            <div class="space-y-5" data-testid="hook-on">
              <label class="flex items-center gap-2.5 text-sm text-fg" for="hook-enabled">
                <input
                  id="hook-enabled"
                  type="checkbox"
                  role="switch"
                  class="switch"
                  [checked]="hook.enabled"
                  [attr.aria-checked]="hook.enabled"
                  (change)="setEnabled($any($event.target).checked)"
                  [disabled]="busy()"
                  aria-describedby="hook-enabled-help"
                  data-testid="hook-enabled"
                />
                <span i18n class="font-medium">Accept requests</span>
              </label>
              <p class="hint -mt-4" id="hook-enabled-help">
                @if (hook.enabled) {
                  <ng-container i18n
                    >On: a request with the right secret asks for a check.</ng-container
                  >
                } @else {
                  <ng-container i18n
                    >Off: requests are refused, and the URL and secret stay as they
                    are.</ng-container
                  >
                }
              </p>

              <ng-container *ngTemplateOutlet="modeFields" />
              @if (mode() !== hook.mode || (mode() === 'Linear' && providerSecret().trim())) {
                <button
                  type="button"
                  class="btn btn-secondary btn-sm"
                  (click)="saveMode()"
                  [disabled]="busy()"
                  data-testid="hook-save-mode"
                >
                  {{ mode() === hook.mode ? text.newSecret : text.newCheck }}
                </button>
              }

              <app-copy-field i18n-label label="Hook URL" testId="hook-url" [text]="hook.url" />
              @if (hook.secret) {
                <app-copy-field
                  i18n-label
                  label="Secret"
                  testId="hook-secret"
                  [text]="hook.secret"
                  secret
                />
              }
              @if (hook.urlWithToken) {
                <app-copy-field
                  i18n-label
                  label="URL with the secret"
                  testId="hook-url-token"
                  [text]="hook.urlWithToken"
                  secret
                  i18n-hint
                  hint="For senders that can only set a URL. It holds the secret, so keep it as private as the secret."
                />
              }

              <div
                class="rounded-lg border border-line bg-surface-2 p-4 text-sm text-fg-2"
                data-testid="hook-instructions"
              >
                @switch (hook.instructions) {
                  @case ('github') {
                    <ng-container i18n
                      >In the repository's
                      <strong class="text-fg">Settings → Webhooks → Add webhook</strong>: paste the
                      hook URL as the payload URL, choose
                      <code class="code">application/json</code>, paste the secret, and send just
                      the push event (releases, for a releases source).</ng-container
                    >
                  }
                  @case ('jira') {
                    <ng-container i18n
                      >In Jira's
                      <strong class="text-fg">System → WebHooks → Create a WebHook</strong>: paste
                      the hook URL and the secret, and set the webhook's JQL to the issues this
                      source reads.</ng-container
                    >
                  }
                  @case ('linear') {
                    <ng-container i18n
                      >In Linear's <strong class="text-fg">Settings → API → Webhooks</strong>: paste
                      the hook URL, choose the events, then paste Linear's signing secret here
                      (under Linear signature), which its signatures are checked with.</ng-container
                    >
                  }
                  @default {
                    <ng-container i18n
                      >Send a <code class="code">POST</code> to the hook URL with the header
                      <code class="code">Authorization: Bearer &lt;secret&gt;</code> (or
                      <code class="code">X-Arxtic-Hook-Token: &lt;secret&gt;</code>). The body is
                      ignored.</ng-container
                    >
                  }
                }
              </div>

              <dl
                class="grid gap-x-6 gap-y-1 text-xs text-fg-3 sm:grid-cols-2"
                data-testid="hook-activity"
              >
                <div class="flex gap-1.5">
                  <dt i18n>Last request:</dt>
                  <dd class="text-fg-2" data-testid="hook-last-received">
                    {{ hook.lastReceivedAt ? (hook.lastReceivedAt | relativeTime) : text.noneYet }}
                  </dd>
                </div>
                <div class="flex gap-1.5">
                  <dt i18n>Last accepted:</dt>
                  <dd class="text-fg-2">
                    {{ hook.lastAcceptedAt ? (hook.lastAcceptedAt | relativeTime) : text.noneYet }}
                  </dd>
                </div>
                <div class="flex gap-1.5">
                  <dt i18n>Secret made:</dt>
                  <dd class="text-fg-2">{{ hook.rotatedAt | relativeTime }}</dd>
                </div>
              </dl>

              <div class="flex flex-wrap gap-2 border-t border-line pt-4">
                <button
                  i18n
                  type="button"
                  class="btn btn-secondary btn-sm"
                  (click)="confirming.set('rotate')"
                  [disabled]="busy()"
                  data-testid="hook-rotate"
                >
                  Rotate URL and secret
                </button>
                <button
                  i18n
                  type="button"
                  class="btn btn-danger-subtle btn-sm"
                  (click)="confirming.set('delete')"
                  [disabled]="busy()"
                  data-testid="hook-delete"
                >
                  Remove the hook
                </button>
              </div>
            </div>
          }
        }
      }
    </section>

    <ng-template #modeFields>
      @if (modes().length > 1) {
        <div>
          <label i18n class="label" for="hook-mode">How requests prove who sent them</label>
          <select
            id="hook-mode"
            class="select sm:max-w-xs"
            [ngModel]="mode()"
            (ngModelChange)="mode.set($event)"
            data-testid="hook-mode"
          >
            @for (m of modes(); track m) {
              <option [value]="m">{{ modeLabel(m) }}</option>
            }
          </select>
        </div>
      }
      @if (mode() === 'Linear') {
        <div>
          <label i18n class="label" for="hook-provider-secret">Linear's signing secret</label>
          <input
            id="hook-provider-secret"
            type="password"
            class="input font-mono"
            autocomplete="off"
            [placeholder]="hook()?.mode === 'Linear' ? text.saved : ''"
            [ngModel]="providerSecret()"
            (ngModelChange)="providerSecret.set($event); secretError.set(null)"
            [attr.aria-invalid]="secretError() ? true : null"
            aria-describedby="hook-provider-secret-help"
            data-testid="hook-provider-secret"
          />
          <p i18n class="hint" id="hook-provider-secret-help">
            Linear shows it when you create the webhook. It is stored encrypted and never shown
            again.
          </p>
          @if (secretError(); as error) {
            <p class="field-error">{{ error }}</p>
          }
        </div>
      }
    </ng-template>

    @if (confirming() === 'rotate') {
      <app-confirm-dialog
        i18n-title
        title="Rotate the hook's URL and secret?"
        i18n-message
        message="The current URL and secret stop working at once. Paste the new ones into the sender afterwards."
        i18n-confirmLabel
        confirmLabel="Rotate"
        [busy]="busy()"
        (confirmed)="rotate()"
        (cancelled)="confirming.set(null)"
      />
    } @else if (confirming() === 'delete') {
      <app-confirm-dialog
        i18n-title
        title="Remove the hook?"
        i18n-message
        message="Requests to its URL stop working at once. The source is still checked on its schedule."
        i18n-confirmLabel
        confirmLabel="Remove"
        [busy]="busy()"
        (confirmed)="remove()"
        (cancelled)="confirming.set(null)"
      />
    }
  `,
})
export class HookPanelComponent {
  /** Words the template chooses between. */
  readonly text = {
    newSecret: $localize`Save the new secret`,
    newCheck: $localize`Use this check`,
    noneYet: $localize`none yet`,
    saved: $localize`Saved. Paste a new one to replace it.`,
  };
  private readonly api = inject(SourcesApiService);
  private readonly toast = inject(ToastService);
  private readonly credentials = inject(ProjectCredentialsStore);

  readonly projectId = input.required<string>();
  readonly source = input.required<Source>();
  readonly descriptor = input.required<ConnectorDescriptor>();
  /** The hook's summary as the source list shows it, after any change here (null once it's removed). */
  readonly changed = output<SourceHookSummary | null>();

  readonly state = signal<HookState>('loading');
  readonly hook = signal<SourceHook | null>(null);
  readonly busy = signal(false);
  readonly checking = signal(false);
  readonly confirming = signal<'rotate' | 'delete' | null>(null);
  readonly secretError = signal<string | null>(null);
  readonly providerSecret = signal('');

  /** Token always, then the modes the connector allows. */
  readonly modes = computed<HookMode[]>(() => [
    'Token',
    ...this.descriptor().hookModes.filter((m) => m !== 'Token'),
  ]);
  readonly mode = linkedSignal<HookMode>(
    () => this.hook()?.mode ?? (this.modes().includes('GitHub') ? 'GitHub' : 'Token')
  );

  /**
   * The provider's app may already deliver this source's events (the catalog's `appHook` is server-wide). Whether it
   * does depends on things the page can't see: the repositories the App can reach, the Slack app a token came from, a
   * `#name` channel found by a check. So the note says when it applies, and that a hook of the source's own still works.
   */
  readonly appHookNote = computed(() => {
    const descriptor = this.descriptor();
    const provider = descriptor.credentialProvider;
    if (!descriptor.appHook || !provider) return null;
    const credential = this.credentials.credential(provider);
    if (
      credential?.status !== 'Active' ||
      (provider === 'github' && credential.kind !== 'GitHubApp')
    )
      return null;
    if (provider === 'github') {
      return $localize`Pushes to the repositories the GitHub App on ${credential.account || credential.label}:account: can see already bring checks through the App. For a repository it can’t see, use a hook of the source’s own.`;
    }
    if (provider === 'slack') {
      return $localize`When this project’s Slack token comes from this server’s Slack app, new messages already bring checks through the app (a #name channel once a check has found it). A token from another Slack app gets no events: use a Token hook instead.`;
    }
    return $localize`${providerLabel(provider)}:providerLabel: may already report changes through this server’s app. If it doesn’t for this source, use a hook of its own.`;
  });

  constructor() {
    effect(() => {
      const sourceId = this.source().id;
      untracked(() => this.load(sourceId));
    });
  }

  modeLabel(mode: HookMode): string {
    return MODE_LABELS[mode];
  }

  load(sourceId = this.source().id): void {
    this.state.set('loading');
    this.api.hook(this.projectId(), sourceId).subscribe({
      next: (hook) => {
        if (sourceId !== this.source().id) return;
        this.hook.set(hook);
        this.state.set('ready');
      },
      error: (error: unknown) => {
        if (sourceId !== this.source().id) return;
        this.hook.set(null);
        this.state.set(
          error instanceof HttpErrorResponse && error.status === 404 ? 'none' : 'error'
        );
      },
    });
  }

  create(): void {
    this.put(
      { mode: this.mode(), enabled: true },
      $localize`Hook turned on. Paste its URL and secret into the sender.`
    );
  }

  setEnabled(enabled: boolean): void {
    const hook = this.hook();
    if (!hook) return;
    this.put(
      { mode: hook.mode, enabled },
      enabled ? $localize`The hook accepts requests again.` : $localize`The hook is off.`
    );
  }

  saveMode(): void {
    const hook = this.hook();
    if (!hook) return;
    this.put(
      { mode: this.mode(), enabled: hook.enabled },
      $localize`The hook now checks requests this way: ${MODE_LABELS[this.mode()]}:check:.`
    );
  }

  rotate(): void {
    this.run(
      this.api.rotateHook(this.projectId(), this.source().id),
      $localize`New URL and secret made. The old ones no longer work.`
    );
  }

  remove(): void {
    this.busy.set(true);
    this.api.deleteHook(this.projectId(), this.source().id).subscribe({
      next: () => {
        this.busy.set(false);
        this.confirming.set(null);
        this.hook.set(null);
        this.state.set('none');
        this.changed.emit(null);
        this.toast.success($localize`Hook removed.`);
      },
      error: () => {
        this.busy.set(false);
        this.confirming.set(null);
      },
    });
  }

  checkNow(): void {
    if (this.checking()) return;
    this.checking.set(true);
    this.api.requestCheck(this.projectId(), this.source().id).subscribe({
      next: (result) => {
        this.checking.set(false);
        this.toast.info(checkMessage(result.outcome));
      },
      error: () => this.checking.set(false),
    });
  }

  private put(request: PutSourceHookRequest, message: string): void {
    if (request.mode === 'Linear') {
      const secret = this.providerSecret().trim();
      // Linear's secret is needed to turn the mode on; afterwards it's stored and needn't be typed again.
      if (!secret && this.hook()?.mode !== 'Linear') {
        this.secretError.set($localize`Paste Linear's signing secret.`);
        return;
      }
      if (secret) request = { ...request, providerSecret: secret };
    }
    this.secretError.set(null);
    this.run(this.api.putHook(this.projectId(), this.source().id, request), message);
  }

  private run(call: ReturnType<SourcesApiService['putHook']>, message: string): void {
    this.busy.set(true);
    call.subscribe({
      next: (hook) => {
        this.busy.set(false);
        this.confirming.set(null);
        this.providerSecret.set('');
        this.hook.set(hook);
        this.state.set('ready');
        this.changed.emit({
          enabled: hook.enabled,
          mode: hook.mode,
          lastReceivedAt: hook.lastReceivedAt,
        });
        this.toast.success(message);
      },
      // The error interceptor says why (a mode the connector doesn't allow, the plan, the server's key).
      error: () => {
        this.busy.set(false);
        this.confirming.set(null);
      },
    });
  }
}
