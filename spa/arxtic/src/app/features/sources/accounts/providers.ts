import type { ConfigField, ConnectFailureReason, CredentialProvider } from '@/api/sources';
import type { ConnectorType } from '@/api/types';

/** How a provider's token is pasted (`PUT credentials/{provider}`): what it is called, where it comes from. */
export interface TokenCopy {
  /** The token field's label. */
  label: string;
  placeholder: string;
  /** Where to make one, and what it may reach. */
  help: string;
  /**
   * Settings stored with the account, never secret (Jira's `site`, `flavor` and `email`, C39.1). Rendered like
   * connector settings; `showWhen` works the same way.
   */
  metadata: ConfigField[];
}

export interface ProviderInfo {
  label: string;
  /** The connector whose icon stands for the provider. */
  icon: ConnectorType;
  /** For providers whose accounts can be pasted as a token. */
  token?: TokenCopy;
}

/** Jira and Confluence take the same tokens, for a site each. */
function atlassianToken(product: string): TokenCopy {
  return {
    label: $localize`API token`,
    placeholder: $localize`Paste the token`,
    help: $localize`${product}:product: Cloud: an API token from your Atlassian account, with the email address it belongs to. Data Center: a personal access token. It is only sent to this site.`,
    metadata: [
      {
        key: 'site',
        label: $localize`Site`,
        kind: 'Url',
        required: true,
        placeholder: 'https://your-team.atlassian.net',
        help: $localize`The address of your ${product}:product: site.`,
        maxLength: 500,
      },
      {
        key: 'flavor',
        label: $localize`Kind of site`,
        kind: 'Select',
        required: true,
        options: ['cloud', 'datacenter'],
      },
      {
        key: 'email',
        label: $localize`Email address of the token`,
        kind: 'Text',
        required: true,
        placeholder: 'you@example.org',
        help: $localize`Used only to sign ${product}:product: Cloud's requests. It isn't shown to anyone.`,
        maxLength: 320,
        showWhen: 'flavor=cloud',
      },
    ],
  };
}

/**
 * The providers of connected accounts (CONTRACTS C31.1), as the Sources tab shows them. Which ways to connect are
 * offered comes from the catalog (`credentialKinds`); this only holds the copy. A new provider adds one entry.
 */
export const PROVIDERS: Record<CredentialProvider, ProviderInfo> = {
  github: { label: 'GitHub', icon: 'GitHub' },
  google: { label: 'Google', icon: 'GoogleDrive' },
  notion: {
    label: 'Notion',
    icon: 'Notion',
    token: {
      label: $localize`Internal integration secret`,
      placeholder: 'ntn_…',
      help: $localize`Make an internal integration in Notion's integration settings, copy its secret, then share each page or database the sources read with the integration.`,
      metadata: [],
    },
  },
  slack: {
    label: 'Slack',
    icon: 'Slack',
    token: {
      label: $localize`Bot token`,
      placeholder: 'xoxb-…',
      help: $localize`Your Slack app's bot token (it starts with xoxb-), with the channels:history, channels:read, groups:history, groups:read and users:read scopes. Invite the bot to each channel a source reads.`,
      metadata: [],
    },
  },
  jira: { label: 'Jira', icon: 'Jira', token: atlassianToken('Jira') },
  confluence: { label: 'Confluence', icon: 'Confluence', token: atlassianToken('Confluence') },
  linear: {
    label: 'Linear',
    icon: 'Linear',
    token: {
      label: $localize`API key`,
      placeholder: 'lin_api_…',
      help: $localize`A personal API key from your Linear settings. Sources read what its owner can read.`,
      metadata: [],
    },
  },
};

/** Labels for Select options that are codes. */
export const OPTION_LABELS: Record<string, string> = {
  cloud: $localize`Cloud`,
  datacenter: $localize`Data Center`,
  me: $localize`The account's owner`,
};

export function providerLabel(provider: string | null | undefined): string {
  return (provider && PROVIDERS[provider as CredentialProvider]?.label) || $localize`the account`;
}

export function isProvider(value: string | null): value is CredentialProvider {
  return value !== null && value in PROVIDERS;
}

/** The sentence every connect dialog says (owner decision: a project's accounts serve the whole project). */
export const SHARED_ACCOUNT_NOTE = $localize`Everyone who can edit this project can add sources from this account.`;

/** A toast after the connect round trip, from `?connector=&result=&reason=` (C33.4). Never the raw reason. */
export interface ConnectResultMessage {
  level: 'success' | 'warning' | 'error';
  text: string;
}

/**
 * What the Sources tab says when the browser comes back from a provider. The reason is one of C33.5's fixed codes;
 * anything else (a hand-edited URL) gets the generic message.
 */
export function connectResultMessage(
  provider: string | null,
  result: string | null,
  reason: string | null
): ConnectResultMessage | null {
  if (result !== 'connected' && result !== 'error') {
    return null;
  }
  const name = isProvider(provider) ? PROVIDERS[provider].label : null;
  if (result === 'connected') {
    return {
      level: 'success',
      text: name ? $localize`${name}:name: connected.` : $localize`Account connected.`,
    };
  }
  const who = name ?? $localize`The account`;
  const messages: Record<ConnectFailureReason, ConnectResultMessage> = {
    invalid_state: {
      level: 'error',
      text: $localize`That sign-in expired, or was started in another browser. Try connecting again.`,
    },
    forbidden:
      provider === 'github'
        ? {
            level: 'error',
            text: $localize`That GitHub installation couldn't be connected: it isn't one you can reach, or you can't edit this project.`,
          }
        : { level: 'error', text: $localize`You can't connect accounts in this project.` },
    denied: {
      level: 'warning',
      text: $localize`${who}:account: didn't give access, so nothing was connected.`,
    },
    token_exchange_failed: {
      level: 'error',
      text: $localize`${who}:who: didn't finish the sign-in. Try connecting again.`,
    },
    not_configured: {
      level: 'error',
      text: $localize`${who}:account: isn't set up on this server.`,
    },
    pending_approval: {
      level: 'warning',
      text: $localize`The GitHub App is waiting for an organization owner to approve it. Connect again once it is approved.`,
    },
  };
  return (
    (reason && messages[reason as ConnectFailureReason]) || {
      level: 'error',
      text: name
        ? $localize`${name}:name: couldn't be connected.`
        : $localize`The account couldn't be connected.`,
    }
  );
}
