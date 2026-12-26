import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';

/**
 * What a connector's form gives back: settings for `connectionConfig` (create and update), a file to upload (a
 * document), or what's missing, which the form also shows next to the field.
 */
export type ConnectorFormValue =
  | { kind: 'config'; config: string | undefined }
  | { kind: 'upload'; file: File }
  | { kind: 'invalid'; error: string };

/**
 * A connector's settings form. Each one is a standalone component with these inputs, set by the host:
 * - `descriptor`: the connector's catalog entry (its `fields` drive the generic form)
 * - `projectId`
 * - `source`: when editing, the source as the API gave it. Its settings have secrets left out (`hasToken` says one
 *   is stored): a secret key left out of the settings keeps its stored value, and one sent empty removes it.
 *
 * Register a form with one line in `index.ts`. A connector without one gets the generic form.
 */
export interface ConnectorForm {
  value(): ConnectorFormValue;
  /**
   * The server refused an edit with 400 `secret-required`: the settings now point elsewhere, so these secret keys
   * (a token, header names) must be sent again, or sent empty to remove them. The form asks for them and focuses the
   * first. Forms without secrets leave it out.
   */
  requireSecrets?(keys: readonly string[]): void;
}

/** The inputs the host sets on every form. */
export type ConnectorFormInputs = {
  descriptor: ConnectorDescriptor;
  projectId: string;
  source: Source | null;
};

/** A source's stored settings as an object; `{}` for none, plain text or anything that isn't a JSON object. */
export function parseConfig(source: Source | null): Record<string, unknown> {
  const raw = source?.connectionConfig;
  if (!raw || !raw.trim().startsWith('{')) {
    return {};
  }
  try {
    const value = JSON.parse(raw) as unknown;
    return value && typeof value === 'object' && !Array.isArray(value)
      ? (value as Record<string, unknown>)
      : {};
  } catch {
    return {};
  }
}

export function text(config: Record<string, unknown>, key: string): string {
  const value = config[key];
  return typeof value === 'string' ? value : typeof value === 'number' ? String(value) : '';
}

/** `https:` or `http:` and nothing else. */
export function isWebUrl(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === 'https:' || url.protocol === 'http:';
  } catch {
    return false;
  }
}

/** The stored settings without the keys a form edits: what it keeps as it was. */
export function omit(config: Record<string, unknown>, ...keys: string[]): Record<string, unknown> {
  const rest = { ...config };
  for (const key of keys) {
    delete rest[key];
  }
  return rest;
}
