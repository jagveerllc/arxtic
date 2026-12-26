import { Component, computed, input, linkedSignal, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { AccountLineComponent } from './account-line';
import {
  ConfigFieldsComponent,
  type FieldErrors,
  buildConfig,
  initialValues,
} from './config-fields';
import {
  type ConnectorForm,
  type ConnectorFormValue,
  omit,
  parseConfig,
  text,
} from './connector-form';

const CHANNEL_ID = /^[CG][A-Z0-9]{6,20}$/;
const CHANNEL_NAME = /^[a-z0-9][a-z0-9._-]{0,79}$/;
const MAX_CHANNEL = 300;

/**
 * What's wrong with a Slack channel as the server reads it (`SlackSourceSettings`): an ID (C0123ABCD), an https link
 * with `/archives/<ID>`, or `#name` in lower case, which a check resolves. Null when it's fine.
 */
export function slackChannelProblem(channel: string): string | null {
  const value = channel.trim();
  if (!value) return $localize`Enter the channel: its ID, its link, or #name.`;
  if (value.length > MAX_CHANNEL)
    return $localize`The channel is at most ${MAX_CHANNEL}:max: characters.`;
  if (value.startsWith('#')) {
    const name = value.slice(1);
    if (CHANNEL_NAME.test(name)) return null;
    return CHANNEL_NAME.test(name.toLowerCase())
      ? $localize`Slack channel names are lower case: #${name.toLowerCase()}:name:.`
      : $localize`That isn’t a Slack channel name.`;
  }
  let url: URL | null = null;
  try {
    url = new URL(value);
  } catch {
    // Not a link.
  }
  if (url) {
    const segments = url.pathname.split('/').filter(Boolean);
    const at = segments.indexOf('archives');
    return url.protocol === 'https:' && at >= 0 && CHANNEL_ID.test(segments[at + 1] ?? '')
      ? null
      : $localize`That link isn’t to a Slack channel. Use Copy link on the channel, or its ID.`;
  }
  if (CHANNEL_ID.test(value)) return null;
  return CHANNEL_NAME.test(value)
    ? $localize`Start a channel's name with #: #${value}:value:.`
    : $localize`Enter the channel’s ID (C0123ABCD), its link, or #name.`;
}

/**
 * A Slack source (CONTRACTS C38.2): a channel by ID, link or `#name`, read through the project's Slack account, with
 * the window and limits the catalog describes. The channel is checked as the server checks it; a `#name` is found at
 * the first check.
 */
@Component({
  selector: 'app-slack-form',
  standalone: true,
  imports: [FormsModule, AccountLineComponent, ConfigFieldsComponent],
  template: `
    <div class="space-y-4" data-testid="slack-form">
      <app-account-line provider="slack" i18n-note note="invite its bot to the channel first" />
      <div>
        <label i18n class="label" [for]="idp() + 'source-slack-channel'">Channel</label>
        <input
          [id]="idp() + 'source-slack-channel'"
          type="text"
          class="input"
          [maxlength]="maxChannel"
          i18n-placeholder
          placeholder="C0123ABCD or #general"
          autocomplete="off"
          [ngModel]="channel()"
          (ngModelChange)="channel.set($event); error.set(null)"
          [attr.aria-invalid]="error() ? true : null"
          [attr.aria-describedby]="idp() + 'source-slack-channel-help'"
          data-testid="slack-channel"
        />
        <p i18n class="hint" [id]="idp() + 'source-slack-channel-help'">
          Its ID (at the bottom of the channel's details), its link (Copy link), or #name, found at
          the first check.
        </p>
        @if (error(); as error) {
          <p class="field-error" data-testid="slack-channel-error">{{ error }}</p>
        }
      </div>
      <app-config-fields
        [fields]="fields()"
        [idPrefix]="idp() + 'source-slack'"
        [(values)]="values"
        [errors]="errors()"
      />
    </div>
  `,
})
export class SlackFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  readonly maxChannel = MAX_CHANNEL;
  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));
  /** The catalog's settings besides the channel: the window, the most messages, threads and bots. */
  readonly fields = computed(() => this.descriptor().fields.filter((f) => f.key !== 'channel'));
  readonly channel = linkedSignal(() => text(this.stored(), 'channel'));
  readonly values = linkedSignal(() => initialValues(this.fields(), this.stored()));
  readonly error = signal<string | null>(null);
  readonly errors = signal<FieldErrors>({});

  value(): ConnectorFormValue {
    const channel = this.channel().trim();
    this.error.set(slackChannelProblem(channel));
    const result = buildConfig(this.fields(), this.values(), omit(this.stored(), 'channel'));
    this.errors.set(result.ok ? {} : result.errors);
    const error = this.error() ?? (result.ok ? null : Object.values(result.errors)[0]);
    if (error || !result.ok)
      return { kind: 'invalid', error: error ?? $localize`Check the settings.` };
    return { kind: 'config', config: JSON.stringify({ channel, ...result.config }) };
  }
}
