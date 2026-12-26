// The connector stub (test/connector-stub, CONTRACTS C41) and what its scenarios read back: its control API, its call
// log, source hooks (C34) and the CheckSource jobs a hook or Check now brings (C32).
import { createHmac } from 'node:crypto';
import { expect, type Page } from '@playwright/test';
import type { Api } from './api.ts';
import { APP, CONNECTOR_STUB } from './env.ts';
import { psql } from './stack.ts';

/** One request to the stub's control API (`/_…`) that must succeed; its JSON, or null for an empty answer. */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export async function stub(path: string, body?: unknown, method = 'POST'): Promise<any> {
  const res = await fetch(`${CONNECTOR_STUB}${path}`, {
    method,
    headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await res.text();
  expect(res.status, `stub ${method} ${path}: ${text.slice(0, 300)}`).toBeLessThan(300);
  return text ? JSON.parse(text) : null;
}

/** Clears one provider's state and calls (or every provider's). */
export const resetStub = (provider?: string) => stub('/_reset', provider ? { provider } : {});

/** A provider's state, as `PUT /_state/<provider>` replaces it. */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export const stubState = (provider: string): Promise<any> => stub(`/_state/${provider}`, undefined, 'GET');

/**
 * Points the GitHub stub's install page at this stack (state.app.setupUrl) and sets which installation the next
 * install names. It never resets the github provider: the backend caches each installation token for up to an hour,
 * and a reset would forget the tokens the stub issued, so a later run's checks would get 401 for them.
 */
export async function githubInstall(installationId = 42): Promise<void> {
  const state = await stubState('github');
  state.app.setupUrl = `${APP}/api/connectors/github/setup`;
  state.nextInstall = { ...state.nextInstall, installationId, setupAction: 'install', login: 'octocat' };
  await stub('/_state/github', state, 'PUT');
}

/**
 * Every URL the windows the page opens land on from now on. A connect flow runs in one, which passes through the
 * provider and the callback to `/connected?connector=…&result=…` and closes itself.
 */
export function landings(page: Page): string[] {
  const urls: string[] = [];
  page.on('popup', (popup) => {
    popup.on('framenavigated', (frame) => {
      if (frame === popup.mainFrame()) urls.push(frame.url());
    });
  });
  return urls;
}

/** Chooses files by name in Google's window (the stub's), which `open` brings up, and waits until it has closed. */
export async function chooseInDrive(page: Page, open: () => Promise<void>, ...names: string[]): Promise<void> {
  const [popup] = await Promise.all([page.waitForEvent('popup'), open()]);
  for (const name of names) await popup.getByLabel(name, { exact: true }).check();
  const closed = popup.waitForEvent('close');
  await popup.getByRole('button', { name: 'Select' }).click();
  await closed;
}

/**
 * Chooses files in Google Drive for a project without a browser: authorize (as `api`), the stub's sign-in and picker,
 * then the callback with the flow's cookie, through the app's own origin whatever App:PublicUrl says. `answer` sends the
 * callback once more.
 */
export async function pickInDrive(api: Api, projectId: string, files: string[]) {
  const authorize = await api.call<{ authorizeUrl: string }>('GET', `/connectors/google/authorize?projectId=${projectId}`);
  expect(authorize.status).toBe(200);
  const cookie = (authorize.headers.get('set-cookie') ?? '').split(';')[0] ?? '';
  expect(cookie, 'the flow cookie').toMatch(/^connect-google=/);
  const picker = new URL(authorize.json.authorizeUrl);
  const picked = new URL(picker);
  picked.searchParams.set('stub_pick', files.join(','));
  const approved = await fetch(picked, { redirect: 'manual' });
  expect(approved.status).toBe(302);
  const callback = new URL(approved.headers.get('location') ?? '');
  const answer = () => fetch(`${APP}${callback.pathname}${callback.search}`, { redirect: 'manual', headers: { Cookie: cookie } });
  const back = await answer();
  expect(back.status).toBe(302);
  return { picker, callback, back, landed: new URL(back.headers.get('location') ?? '', APP), answer };
}

/** Disconnects a project's account at a provider; the answer's status. */
export async function disconnect(api: Api, team: string, projectId: string, provider: string): Promise<number> {
  const url = `/workspaces/${team}/projects/${projectId}/credentials`;
  const account = (await api.get<ProjectCredential[]>(url)).find((c) => c.provider === provider);
  return (await api.call('DELETE', `${url}/${account!.id}`)).status;
}

/** Waits until the page has landed on a URL matching `pattern` (see `landings`). */
export async function landedOn(urls: string[], pattern: RegExp, timeout = 30_000): Promise<void> {
  await expect.poll(() => urls.find((url) => pattern.test(url)) ?? urls.at(-1) ?? '', { timeout }).toMatch(pattern);
}

export type ConnectorCall = {
  seq: number;
  provider: string;
  method: string;
  path: string;
  query: Record<string, string>;
  auth: { scheme: string; hash8: string } | null;
  status: number;
};

/** The calls the stub served for a provider, oldest first, after `since`. */
export async function connectorCalls(provider: string, since = 0): Promise<ConnectorCall[]> {
  return (await stub(`/_calls?provider=${provider}&since=${since}`, undefined, 'GET')) as ConnectorCall[];
}

/** The last call's seq for a provider (0 before any). */
export const lastConnectorSeq = async (provider: string) => (await connectorCalls(provider)).at(-1)?.seq ?? 0;

export type SourceHook = {
  mode: 'Token' | 'GitHub' | 'Jira' | 'Linear';
  enabled: boolean;
  url: string;
  urlWithToken: string | null;
  secret: string | null;
  instructions: string;
  lastReceivedAt: string | null;
  lastAcceptedAt: string | null;
  rotatedAt: string;
};

/** A hook's public ID, the last segment of its URL. */
export const hookIdOf = (hook: { url: string }) => new URL(hook.url).pathname.split('/').at(-1)!;

/** A hook URL as a sender reaches it: through the frontend's nginx, whatever App:PublicUrl says. */
export const viaApp = (url: string) => `${APP}${new URL(url).pathname}`;

/** The source's CheckSource jobs as `<Trigger>:<Status>`, oldest first. */
export function checkJobs(sourceId: string): string[] {
  if (!/^[0-9a-f-]{36}$/.test(sourceId)) throw new Error('checkJobs takes a source id');
  return psql(
    `select "Trigger" || ':' || "Status" from "UpdateJobs" where "Kind" = 'CheckSource' and "TargetId" = '${sourceId}' order by "CreatedAtUtc"`
  )
    .split('\n')
    .filter(Boolean);
}

/**
 * Waits until a hook's check of the source may start at once (C32 rule 5: Sources:Hooks:MinSecondsBetweenChecks, 10 s
 * in the e2e stack, after its last fetch), so a request that wrongly asks for a check shows as a new job right away.
 */
export async function untilCheckable(sourceId: string): Promise<void> {
  if (!/^[0-9a-f-]{36}$/.test(sourceId)) throw new Error('untilCheckable takes a source id');
  await expect
    .poll(() => psql(`select coalesce(extract(epoch from now() - "LastFetchedAtUtc") > 11, true) from "Sources" where "Id" = '${sourceId}'`), {
      timeout: 30_000,
    })
    .toBe('t');
}

/** HMAC-SHA256 of a body as lower-case hex, as GitHub, Jira and Linear sign their deliveries. */
export const hmacHex = (secret: string, body: string) => createHmac('sha256', secret).update(body).digest('hex');

export type ProjectCredential = {
  id: string;
  provider: string;
  kind: 'Token' | 'OAuth' | 'GitHubApp';
  label: string;
  account: string | null;
  status: 'Active' | 'NeedsReconnect';
  canDisconnect: boolean;
};
