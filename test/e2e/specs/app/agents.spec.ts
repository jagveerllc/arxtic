// Workspace API keys (C27): test both transports with Mia (Owner) and Noa (Viewer).
// Never include the one-time value in screenshots.
// Screenshots: agents-<name>-1280.png and -390.png in E2E_OUT, with no sideways scroll at 390 px.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const mia = new Api('mia');
const noa = new Api('noa');
let team = '';
let docId = '';
const title = `Agent brief ${RUN}`;

test.beforeAll(async () => {
  await Promise.all([mia, noa].map((person) => person.provision()));
  team = (await mia.createTeam(`Agents ${RUN}`)).slug;
  await mia.setMember(team, noa, 'viewer');
  const projectId = (await mia.project(team, 'Agents E2E')).id;
  docId = (await mia.createDocument(team, projectId, title, '# Brief\n\nThe agent reads this.\n')).id;
});

/** A JSON-RPC answer, loosely typed for the checks below. */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
type RpcBody = any;

/** One JSON-RPC message to /mcp; the answer is JSON or one SSE event. */
async function mcp(token: string, message: object): Promise<{ status: number; body: RpcBody; headers: Headers }> {
  const res = await fetch(`${APP}/mcp`, {
    method: 'POST',
    headers: {
      Authorization: `Bearer ${token}`,
      'Content-Type': 'application/json',
      Accept: 'application/json, text/event-stream',
      'MCP-Protocol-Version': '2025-06-18',
    },
    body: JSON.stringify(message),
  });
  const text = await res.text();
  const json = res.headers.get('content-type')?.startsWith('text/event-stream')
    ? text.split('\n').filter((l) => l.startsWith('data:')).map((l) => l.slice(5).trim()).join('')
    : text;
  let body: RpcBody;
  try {
    body = JSON.parse(json);
  } catch {
    body = text;
  }
  return { status: res.status, body, headers: res.headers };
}

const initialize = {
  jsonrpc: '2.0',
  id: 1,
  method: 'initialize',
  params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'e2e', version: '1.0' } },
};

async function shots(page: Page, name: string): Promise<void> {
  for (const [width, height] of [[1280, 900], [390, 844]] as const) {
    await page.setViewportSize({ width, height });
    await page.screenshot({ mask: [page.getByTestId('api-key-value')], path: `${OUT}agents-${name}-${width}.png`, fullPage: true });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), `${name} at ${width}`).toBe(true);
  }
  await page.setViewportSize({ width: 1280, height: 900 });
}

test('creates a key, uses it on MCP and HTTP and revokes it', async ({ browser }) => {
  const owner = await signIn(browser, 'mia', { path: `/w/${team}` });
  const page = owner.page;
  await page.getByTestId('user-menu').click();
  await page.getByTestId('user-menu-settings').click();
  await page.getByTestId('settings-nav').getByRole('link', { name: 'API keys' }).click();
  await expect(page).toHaveURL(/\/settings\/api-keys$/);
  await expect(page.getByRole('heading', { name: 'API keys', exact: true })).toBeVisible();
  await expect(page.getByTestId('api-key-workspace')).toHaveValue(team);
  await page.getByTestId('new-api-key').click();
  await expect(page.getByTestId('api-key-permission-read')).toBeChecked();
  for (const scope of ['comment', 'suggest', 'apply', 'manage'])
    await expect(page.getByTestId(`api-key-permission-${scope}`)).not.toBeChecked();
  await expect(page.getByTestId('api-key-expiry')).toHaveValue('90');
  await page.getByTestId('api-key-name').fill(`E2E agent ${RUN}`);
  await page.getByTestId('api-key-expiry').selectOption('30');
  await page.getByTestId('create-api-key').click();

  const field = page.getByTestId('api-key-value');
  await expect(field).toBeVisible();
  const token = await field.inputValue();
  expect(token).toMatch(/^arxtic_key_[A-Za-z0-9_-]{43}$/);
  await shots(page, 'key-created');
  const row = page.getByTestId('api-key-row').filter({ hasText: `E2E agent ${RUN}` });
  await expect(row).toContainText(token.slice(0, 17));
  await expect(row).toContainText('Never used');

  // A real MCP session with it.
  const init = await mcp(token, initialize);
  expect(init.status).toBe(200);
  expect(init.body.result.serverInfo.name).toBe('arxtic');
  const list = await mcp(token, { jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} });
  expect(list.body.result.tools.map((t: { name: string }) => t.name)).toContain('read_document');
  const read = await mcp(token, { jsonrpc: '2.0', id: 3, method: 'tools/call', params: { name: 'read_document', arguments: { documentId: docId } } });
  expect(read.body.result.isError ?? false).toBe(false);
  expect(read.body.result.content[0].text).toContain('The agent reads this.');
  const headers = { Authorization: `Bearer ${token}` };
  const documents = `${APP}/api/workspaces/${team}/documents`;
  const text = await fetch(`${documents}/${docId}/export?format=md`, { headers });
  expect(text.status).toBe(200);
  expect(await text.text()).toContain('The agent reads this.');
  expect((await fetch(documents, { method: 'POST', headers })).status).toBe(403);
  // Account-level routes stay interactive only.
  expect((await fetch(`${APP}/api/workspaces`, { headers: { Authorization: `Bearer ${token}` } })).status).toBe(403);

  // Done forgets it; a reload never shows it again.
  await page.getByTestId('done-api-key').click();
  await expect(page.getByTestId('api-key-value')).toHaveCount(0);
  await page.reload();
  await expect(row).toBeVisible();
  expect(await page.content()).not.toContain(token.slice(17));
  await expect(row).not.toContainText('Never used');
  await shots(page, 'list');

  await row.getByTestId('revoke-api-key').click();
  await page.getByTestId('confirm').click();
  await expect(row).toHaveCount(0);
  expect((await fetch(documents, { headers })).status).toBe(401);
  const after = await mcp(token, initialize);
  expect(after.status).toBe(401);
  expect(after.headers.get('www-authenticate')).toContain('Bearer');
  await owner.context.close();
});

test("a Viewer's agent can only read", async ({ browser }) => {
  const viewer = await signIn(browser, 'noa', { path: `/w/${team}` });
  const page = viewer.page;
  await page.getByTestId('user-menu').click();
  await page.getByTestId('user-menu-settings').click();
  await page.getByTestId('settings-nav').getByRole('link', { name: 'API keys' }).click();
  await page.getByTestId('new-api-key').click();
  await page.getByTestId('api-key-name').fill('Viewer');
  await expect(page.getByTestId('api-key-permission-read')).toBeChecked();
  for (const scope of ['comment', 'suggest', 'apply', 'manage']) await expect(page.getByTestId(`api-key-permission-${scope}`)).toBeDisabled();
  await page.getByTestId('create-api-key').click();
  const token = await page.getByTestId('api-key-value').inputValue();
  expect((await mcp(token, initialize)).status).toBe(200);
  // Asking the API for more than the role allows is refused.
  const refused = await noa.call('POST', `/workspaces/${team}/api-keys`, { name: 'More', scopes: ['read', 'suggest'] });
  expect(refused.status).toBe(422);
  expect((refused.json as { type: string }).type).toBe('scope-not-allowed');
  await shots(page, 'viewer');
  await viewer.context.close();
});
