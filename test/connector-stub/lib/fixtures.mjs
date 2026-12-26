// @ts-check
// Reads a provider's fixtures (CONTRACTS C41.4), the same files the backend tests link in.
import { readFileSync } from 'node:fs';

/**
 * A fixture's JSON, from `fixtures/<provider>/<name>`.
 * @param {string} provider
 * @param {string} name
 */
export function fixture(provider, name) {
  return JSON.parse(readFileSync(new URL(`../fixtures/${provider}/${name}`, import.meta.url), 'utf8'));
}
