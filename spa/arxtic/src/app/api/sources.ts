/**
 * Connectors, connected accounts and hooks (CONTRACTS C31.4, C32, C33.4, C34.2): the catalog at `GET /api/connectors`,
 * a project's credentials, a source's hook and its "check now". Sources themselves are in `types.ts`. Dates are ISO
 * strings; enums are PascalCase strings.
 */
import type { UserRef } from './documents';
import type { CheckInterval, ConnectorType, HookMode } from './types';

export type { HookMode } from './types';

/** How the catalog groups connectors in the add-source picker. */
export type ConnectorGroup = 'Web' | 'Code' | 'Files' | 'Docs' | 'Chat' | 'Issues' | 'Email';

/** Whether a connector reads through the project's connected account for its provider. */
export type CredentialNeed = 'None' | 'Optional' | 'Required';

/** How an account can be connected: a pasted token, the provider's OAuth sign-in, or GitHub's App installation. */
export type CredentialKind = 'Token' | 'OAuth' | 'GitHubApp';

/** The provider slugs of routes and credentials (C31.1). Inbound email has none. */
export type CredentialProvider =
  'github' | 'google' | 'notion' | 'slack' | 'jira' | 'linear' | 'confluence';

/** What kind of input a connector setting takes (C31.2). */
export type ConfigFieldKind =
  'Text' | 'Url' | 'Textarea' | 'Number' | 'Select' | 'Boolean' | 'StringList' | 'Json';

/** One setting of a connector's `connectionConfig`, as the generic form renders it. */
export interface ConfigField {
  key: string;
  label: string;
  kind: ConfigFieldKind;
  required: boolean;
  help?: string | null;
  placeholder?: string | null;
  /** A Select's choices. */
  options?: string[] | null;
  maxLength?: number | null;
  min?: number | null;
  max?: number | null;
  /** `"mode=database"`: shown, and sent, only while the field `mode` has the value `database`. */
  showWhen?: string | null;
}

/** A connector, as this server has it set up (C31.2). */
export interface ConnectorDescriptor {
  type: ConnectorType;
  /** "Google Drive". */
  label: string;
  group: ConnectorGroup;
  /** The provider whose connected account it reads through, or null when it needs none. */
  credentialProvider: CredentialProvider | null;
  credential: CredentialNeed;
  credentialKinds: CredentialKind[];
  fields: ConfigField[];
  /** The hook modes a source of this kind may use besides Token (C34.3). */
  hookModes: HookMode[];
  /** The provider's own app delivers its events (the GitHub App, the Slack app), so no per-source hook is needed. */
  appHook: boolean;
  /** It lists items, for Add new items. */
  listsItems: boolean;
  defaultInterval: CheckInterval;
  /** False when a server setting it needs is missing: shown, but "not set up on this server". */
  available: boolean;
}

export type CredentialStatus = 'Active' | 'NeedsReconnect';

/** A project's connected account for one provider (C33.4). It never holds the token. */
export interface ProjectCredential {
  id: string;
  provider: CredentialProvider;
  kind: CredentialKind;
  /** From the provider's display name ("Google (Ada Lovelace)"), never an email address. */
  label: string;
  /** A team, a Jira site's host, a GitHub login. */
  account: string | null;
  status: CredentialStatus;
  connectedBy: UserRef | null;
  connectedAt: string;
  /** The caller connected it, or is an Owner or Admin. */
  canDisconnect: boolean;
  /** Google: the files people chose for this project with this account, the newest first. For who can edit. */
  files?: PickedFile[] | null;
}

/** A file someone chose in Google Drive for a project (C36.2). */
export interface PickedFile {
  id: string;
  name: string;
  mimeType: string;
  pickedAt: string;
}

/** `PUT credentials/{provider}`: a pasted token, checked by the server first (422 `credential-rejected`). */
export interface PutCredentialRequest {
  token: string;
  /** Jira: `{site, flavor, email?}`. Never secret. */
  metadata?: Record<string, string>;
}

/** What the person pastes into the sender: a header, or a provider's own signature (C34.2). */
export type HookInstructions = 'header' | 'github' | 'jira' | 'linear';

/** A source's hook with its URL and secret (`GET …/hook`, Edit). */
export interface SourceHook {
  mode: HookMode;
  enabled: boolean;
  /** `{public URL}/api/hooks/s/{hookId}`. */
  url: string;
  /** The URL with the secret in its path, Token mode only, for senders that can only set a URL. */
  urlWithToken: string | null;
  /** Arxtic's secret; null in Linear mode, where Linear's own signing secret is used. */
  secret: string | null;
  instructions: HookInstructions;
  lastReceivedAt: string | null;
  lastAcceptedAt: string | null;
  rotatedAt: string;
}

/** `PUT …/hook`. `providerSecret` is Linear's signing secret, required in Linear mode only. */
export interface PutSourceHookRequest {
  mode: HookMode;
  enabled: boolean;
  providerSecret?: string;
}

/** What asking for a check did (C32). */
export type CheckRequestOutcome = 'Queued' | 'Merged' | 'AfterRunning' | 'NotRead' | 'BackingOff';

/** `POST …/sources/{id}/check` (202). */
export interface CheckRequestResult {
  outcome: CheckRequestOutcome;
  jobId: string | null;
}

/**
 * Why a connect round trip failed: the fixed list the callback redirects with (C33.5), never the provider's own text.
 */
export type ConnectFailureReason =
  | 'invalid_state'
  | 'forbidden'
  | 'denied'
  | 'token_exchange_failed'
  | 'not_configured'
  | 'pending_approval';

/** Problem types the connector, credential and hook routes answer (C33.7, C34.2) and the source edit's two 400s. */
export const SOURCE_PROBLEMS = {
  connectorNotConfigured: 'connector-not-configured',
  credentialRejected: 'credential-rejected',
  credentialKindNotAllowed: 'credential-kind-not-allowed',
  connectAgain: 'connect-again',
  hookModeNotAllowed: 'hook-mode-not-allowed',
  featureNotIncluded: 'feature-not-included',
  invalidConfig: 'invalid-config',
  secretRequired: 'secret-required',
} as const;
