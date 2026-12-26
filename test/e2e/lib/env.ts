// Where the stack under test is (README.md, "Environment"). The defaults are the ports the README's commands use.
import { fileURLToPath } from 'node:url';

const env = (name: string, fallback: string) => (process.env[name] ?? fallback).replace(/\/$/, '');

/** The app (the frontend's nginx). */
export const APP = env('APP', 'http://localhost:17880');
/** The stand-in for Accounts and its sign-in (compose.e2e.yaml). */
export const ACCOUNTS = env('ACCOUNTS', 'http://localhost:17882');
/** The stub model (compose.e2e.yaml, CONTRACTS C15). */
export const STUB_MODEL = env('STUB_MODEL', 'http://localhost:17884');
/** The connector stub's control API and authorize pages (compose.e2e.yaml, test/connector-stub, CONTRACTS C41). */
export const CONNECTOR_STUB = env('CONNECTOR_STUB', 'http://localhost:17886');
/** The compose project, for `docker exec` and `docker stop` on its containers. */
export const PROJECT = process.env['COMPOSE_PROJECT_NAME'] || 'arxtic-e2e';
/** Screenshots (the old scripts' E2E_OUT). */
export const OUT = (process.env['E2E_OUT'] ?? fileURLToPath(new URL('../test-results/screenshots/', import.meta.url))).replace(
  /\/?$/,
  '/'
);
/** A suffix that keeps this run's names (teams, projects) apart from earlier runs on the same stack. */
export const RUN = process.env['E2E_RUN'] ?? Date.now().toString(36).slice(-5);
