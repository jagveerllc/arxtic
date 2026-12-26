// Connected accounts (CONTRACTS C33.4–C33.6, C41): Google's OAuth flow through the connector stub, a refresh, a refused
// refresh, disconnecting, and the same connection from the Sources tab. compose.e2e.yaml points Sources:Google at the
// stub (client stub-google-client) and it sets App__SigningSecret, which credentials are encrypted with.
// The backend's ConnectorApiTests, CredentialRefreshTests and PostgresCredentialsTests cover the same rules.
//
// Users: cara (Owner of a new team), dov (a Member there), eli (a Viewer there).
//
//   1. Choosing a file in Google Drive by hand (authorize, the stub's picker, the callback with the flow's cookie) stores
//      the account and sends the browser to /connected. No answer holds a token; a Viewer can't start.
//   2. A token that expires within 5 minutes is refreshed before a check uses it: one token call, then Drive.
//   3. A refused refresh (invalid_grant) makes the account NeedsReconnect and the check fails saying so.
//   4. Reconnect on the Sources tab opens the picker again, in a window that closes itself, and the source reads again.
//   5. Only the person who connected it (or an Owner or Admin) disconnects it, and the grant is revoked at the stub.
import { expect, test } from '@playwright/test';
import { Api, type UserRef } from '../../lib/api.ts';
import { chooseInDrive, connectorCalls, disconnect, lastConnectorSeq, pickInDrive, resetStub, stub, type ProjectCredential } from '../../lib/connectors.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

type Credential = ProjectCredential & { connectedBy: UserRef | null; files?: { id: string; name: string }[] | null };

const DOC = 'doc0123456789abcdef';

const cara = new Api('cara');
const dov = new Api('dov');
const eli = new Api('eli');
let team = '';
let projectId = '';
let sourceId = '';
const credentials = (api: Api) => api.get<Credential[]>(`/workspaces/${team}/projects/${projectId}/credentials`);
const check = () => dov.post(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}/check`);
const health = async () =>
  (await dov.get<{ healthStatus: string }>(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}`)).healthStatus;
const latestSnapshot = () =>
  psql(`select status || ':' || coalesce(error, '') from source_snapshots where source_id = '${sourceId}' order by fetched_at desc limit 1`);

test.beforeAll(async () => {
  await cara.provision();
  await dov.provision();
  await eli.provision();
  team = (await cara.createTeam(`Accounts ${RUN}`)).slug;
  await cara.setMember(team, dov, 'member');
  await cara.setMember(team, eli, 'viewer');
  projectId = (await cara.project(team, 'Accounts E2E')).id;
  await resetStub('google');
  // One Google Doc for the source (C36.6's state), and an account no other scenario's project has: disconnecting gives
  // a grant back only when nothing else uses it.
  await stub(
    '/_state/google',
    { about: { user: { displayName: 'Ada Stub', permissionId: `credentials-${RUN}` } }, files: [{ id: DOC, name: 'Policy', mimeType: 'application/vnd.google-apps.document', version: '1', content: '# Policy\n\nv1' }] },
    'PUT'
  );
});

test.afterAll(async () => {
  // The next scenario's tokens last as long as Google's do.
  await stub('/_oauth', { provider: 'google', expiresIn: 3600, revokeRefresh: false });
});

test('choosing a file in Google Drive stores the account, and says so on the way back', async () => {
  await stub('/_oauth', { provider: 'google', expiresIn: 5, revokeRefresh: false });

  const { picker, callback, back, landed, answer } = await pickInDrive(dov, projectId, [DOC]);

  expect(Object.fromEntries(['code_challenge_method', 'access_type'].map((k) => [k, picker.searchParams.get(k)]))).toEqual({
    code_challenge_method: 'S256',
    access_type: 'offline',
  });
  expect(callback.pathname).toBe('/api/connectors/google/callback');
  expect(await back.text(), 'no body').toBe('');
  // The cookie goes with the answer. Sent again all the same, the service refuses the code it has already taken.
  expect(back.headers.get('set-cookie')).toMatch(/^connect-google=;/);
  expect(new URL((await answer()).headers.get('location') ?? '', APP).searchParams.get('result')).toBe('error');

  expect(landed.pathname).toBe('/connected');
  expect(Object.fromEntries(landed.searchParams)).toEqual({ connector: 'google', result: 'connected' });
  const [google] = await credentials(eli);
  expect(google).toMatchObject({ provider: 'google', kind: 'OAuth', status: 'Active', canDisconnect: false });
  expect(google?.files, 'a Viewer sees no files').toBeFalsy();
  expect((await credentials(cara))[0]?.files).toEqual([expect.objectContaining({ id: DOC, name: 'Policy' })]);
  expect(google?.label).toMatch(/^Google \(/);
  expect(google?.connectedBy?.name).toMatch(/^Dov\b/);
  const listing = JSON.stringify(await credentials(cara));
  expect(listing, 'no token or envelope in any answer').not.toMatch(/stub-google-(access|refresh)|v1\./);

  // A Viewer can't start a flow.
  expect((await eli.call('GET', `/connectors/google/authorize?projectId=${projectId}`)).status).toBe(403);
});

test('a token that expires is refreshed once, before the check uses it', async () => {
  sourceId = (
    await dov.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'GoogleDrive',
      name: 'Policy doc',
      connectionConfig: JSON.stringify({ file: DOC }),
      checkInterval: 'Manual',
    })
  ).id;
  const before = await lastConnectorSeq('google');
  await new Promise((resolve) => setTimeout(resolve, 6_000));

  await check();

  await expect.poll(async () => (await connectorCalls('google', before)).some((c) => c.path.startsWith(`/google/api/drive/v3/files/${DOC}`)), { timeout: 30_000 }).toBe(true);
  await expect.poll(latestSnapshot, { timeout: 30_000 }).toBe('Succeeded:');
  const calls = await connectorCalls('google', before);
  expect(calls.filter((c) => c.path === '/google/oauth/token'), 'one refresh').toHaveLength(1);
  expect(calls.findIndex((c) => c.path === '/google/oauth/token'), 'refreshed before Drive was read').toBeLessThan(
    calls.findIndex((c) => c.path.startsWith('/google/api/drive/'))
  );
  expect((await credentials(cara))[0]?.status).toBe('Active');
});

test('a refused refresh shows Reconnect, and the check fails saying so', async () => {
  await stub('/_oauth', { provider: 'google', revokeRefresh: true });
  await new Promise((resolve) => setTimeout(resolve, 6_000));

  await check();

  await expect.poll(async () => (await credentials(cara))[0]?.status, { timeout: 30_000 }).toBe('NeedsReconnect');
  await expect.poll(latestSnapshot, { timeout: 30_000 }).toMatch(/^Failed:Google \(.*\) isn't connected any more\. Connect it again\.$/);
  expect(await health()).toBe('Unhealthy');
});

test('Reconnect on the Sources tab opens the picker in a window of its own', async ({ browser }) => {
  await stub('/_oauth', { provider: 'google', expiresIn: 3600, revokeRefresh: false });
  const { page } = await signIn(browser, 'dov', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  const row = page.getByTestId('account-row').filter({ hasText: 'Google (' });
  await expect(row.getByTestId('account-status')).toBeVisible();
  await chooseInDrive(page, () => row.getByTestId('account-reconnect').click(), 'Policy');
  await expect(row.getByTestId('account-status')).toHaveCount(0);
  await expect(row).toContainText('Connected by Dov');
  await expect(row.getByTestId('account-files')).toHaveText('1 file');
  await check();
  await expect.poll(health, { timeout: 30_000 }).toBe('Healthy');
});

test('only who connected it, an Owner or an Admin disconnects it, and the grant is revoked', async () => {
  // A Viewer is refused; the person who connected it is not.
  expect(await disconnect(eli, team, projectId, 'google')).toBe(403);
  const before = await lastConnectorSeq('google');

  expect(await disconnect(dov, team, projectId, 'google')).toBe(204);
  await expect.poll(async () => (await connectorCalls('google', before)).some((c) => c.path === '/google/oauth/revoke')).toBe(true);
  expect(await credentials(cara)).toEqual([]);
});
