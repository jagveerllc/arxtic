// Sharing in the web app (CONTRACTS C16, C21, C23): the share dialog with a guest, Shared with me and the guest shell;
// a guest's comment reaching the owner's inbox; /l/:token through sign-in, and a link that's off; an invitation by email; removing a guest
// closing their open editor; the public page from a faked render, and its lifecycle with the leak test
// (a canary in a pending insertion, a comment, an instruction and an API source's URL, the author's email
// and name, the workspace and the document's ID, in none of the JSON, the page's DOM or its requests).
//
// Users: una (the owner), vic (a guest at Comment), wes (a guest who opens the link). The comment step uses the API;
// the Comments tab is in editor-comments.spec.ts.
//
// Two assertions that once failed and should stay: the share dialog's search field has the focus once it has
// loaded, and a View guest who opened the link reads the document ("Ships in May.") through the reader document.
//
// Screenshots: each scenario writes sharing-ui-<name>-1280.png and -390.png to E2E_OUT (share dialog, Shared with
// me, guest shell, notifications, link not found, public page), and checks there's no sideways scroll at 390 px.
import { expect, test, type Browser, type Page } from '@playwright/test';
import { accounts } from '../../lib/accounts.ts';
import { Api } from '../../lib/api.ts';
import { connectorCalls, lastConnectorSeq } from '../../lib/connectors.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { pendingSuggestion, sections } from '../../lib/live.ts';
import { signIn, signInOnForm, TOAST_PROBE } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Sharing = {
  canManage: boolean;
  link: { url: string | null } | null;
  publicPage: { url: string | null } | null;
  shares: { id: string; user: { id: string; name: string }; access: string; source: string }[];
};

const una = new Api('una');
const vic = new Api('vic');
const wes = new Api('wes');
let team = '';
let projectId = '';
let docId = '';
const title = `Roadmap ${RUN}`;
const sharing = () => una.get<Sharing>(`/workspaces/${team}/documents/${docId}/sharing`);

test.beforeAll(async () => {
  await Promise.all([una, vic, wes].map((person) => person.provision()));
  team = (await una.createTeam(`Sharing UI ${RUN}`)).slug;
  projectId = (await una.project(team, 'Sharing UI E2E')).id;
  docId = (await una.createDocument(team, projectId, title, '# Roadmap\n\nShips in May.\n')).id;
});

/** Phone and desktop screenshots of what the page shows now. */
async function shots(page: Page, name: string): Promise<void> {
  for (const [width, height] of [[1280, 900], [390, 844]] as const) {
    await page.setViewportSize({ width, height });
    await page.screenshot({ path: `${OUT}sharing-ui-${name}-${width}.png`, fullPage: true });
    // Never sideways scrolling on a phone.
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), `${name} at ${width}`).toBe(true);
  }
  await page.setViewportSize({ width: 1280, height: 900 });
}

test('shares with a guest at Comment from the dialog; the guest finds it in Shared with me and opens it', async ({ browser }) => {
  const owner = await signIn(browser, 'una');
  await openEditor(owner.page, team, docId);
  const share = owner.page.getByTestId('share-button');
  await share.click();
  const dialog = owner.page.getByRole('dialog', { name: `Share “${title}”` });
  await expect(dialog).toBeVisible();
  await expect(dialog).toContainText('Not shared with anyone yet.');
  // Keyboard: the search field has the focus, Tab stays in the dialog.
  const search = dialog.getByRole('combobox', { name: 'Name or email' });
  await expect(search).toBeFocused();
  for (let i = 0; i < 25; i++) await owner.page.keyboard.press('Tab');
  expect(await dialog.evaluate((el) => el.contains(document.activeElement))).toBe(true);

  await dialog.getByLabel('Access for the person you add').selectOption('Comment');
  await search.fill('vic@example.com');
  const option = dialog.getByRole('option', { name: /Vic/ });
  await expect(option).toBeVisible();
  await expect(option).toContainText('Guest');
  await search.press('ArrowDown');
  await search.press('Enter');
  const row = dialog.getByTestId('share-entry').filter({ hasText: 'Vic' });
  await expect(row).toContainText('Guest');
  await expect(row.getByLabel('Access for Vic E2e')).toHaveValue('Comment');
  await expect(dialog).toContainText('1 guest in this workspace');
  await shots(owner.page, 'share-dialog');
  // No email anywhere in the dialog.
  expect(await dialog.textContent()).not.toContain('@example.com');

  // Escape closes it, and the focus goes back to Share.
  await owner.page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  await expect(share).toBeFocused();

  const guest = await signIn(browser, 'vic');
  await guest.page.getByTestId('nav-shared').click();
  await expect(guest.page).toHaveURL(/\/shared$/);
  const item = guest.page.getByTestId('shared-document').filter({ hasText: title });
  await expect(item).toContainText(`Sharing UI ${RUN}`);
  await expect(item).toContainText('Can comment');
  await shots(guest.page, 'shared-with-me');
  await item.getByTestId('shared-open').click();
  await expect(guest.page).toHaveURL(new RegExp(`/shared/d/${docId}$`));
  await expect(guest.page.getByTestId('editor')).toContainText('Ships in May.');
  await expect(guest.page.getByTestId('crumb-shared')).toBeVisible();
  // A guest doesn't manage sharing, and has no History.
  await expect(guest.page.getByTestId('share-button')).toHaveCount(0);
  await guest.page.getByTestId('toggle-panel').click();
  await expect(guest.page.getByTestId('panel-tab-history')).toHaveCount(0);
  await shots(guest.page, 'guest-shell');
  // Every request the guest's page made for the document or the owner's team stayed off the workspace routes (their
  // own home's lists, starred and recent, are their own workspace's).
  const workspaceCalls = await guest.page.evaluate(
    ([id, slug]) =>
      performance
        .getEntriesByType('resource')
        .map((e) => e.name)
        .filter((u) => u.includes('/api/workspaces/') && (u.includes(id!) || u.includes(`/api/workspaces/${slug}/`))),
    [docId, team]
  );
  expect(workspaceCalls).toEqual([]);
  await owner.context.close();
  await guest.context.close();
});

test('the guest comments, and the owner hears about it in the inbox', async ({ browser }) => {
  const thread = await vic.call('POST', `/shared/documents/${docId}/comments`, { anchor: null, body: `A question from Vic ${RUN}` });
  expect(thread.status).toBe(201);
  const owner = await signIn(browser, 'una');
  await owner.page.getByTestId('nav-notifications').click();
  await expect(owner.page).toHaveURL(/\/notifications$/);
  const entry = owner.page.getByTestId('notification').filter({ hasText: 'Vic E2e commented on' }).first();
  await expect(entry).toBeVisible({ timeout: 30_000 });
  await expect(entry).toContainText(`Sharing UI ${RUN}`);
  await shots(owner.page, 'notifications');
  await entry.getByRole('link').click();
  await expect(owner.page).toHaveURL(new RegExp(`/w/${team}/d/${docId}\\?panel=comments&thread=`));
  await owner.context.close();
});

test('a device shows what concerns its person, until they sign out on it', async ({ browser }) => {
  const owner = await signIn(browser, 'una');
  // A browser under test has no push service and may refuse every notification: this is what a real one answers.
  await owner.context.addInitScript(() => {
    Object.defineProperty(Notification, 'permission', { get: () => 'granted' });
    Notification.requestPermission = async () => 'granted';
    const endpoint = 'http://connector-stub:8080/push/una';
    let current: PushSubscription | null = null;
    PushManager.prototype.getSubscription = async () => current;
    PushManager.prototype.subscribe = async (options) => {
      const pair = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
      const url64 = (bytes: ArrayBuffer | Uint8Array<ArrayBuffer>) =>
        btoa(String.fromCharCode(...new Uint8Array(bytes))).replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '');
      const keys = {
        p256dh: url64(await crypto.subtle.exportKey('raw', pair.publicKey)),
        auth: url64(crypto.getRandomValues(new Uint8Array(16))),
      };
      const unsubscribe = async () => ((current = null), true);
      current = { endpoint, options, toJSON: () => ({ endpoint, keys }), unsubscribe } as unknown as PushSubscription;
      return current;
    };
  });
  const answer = (method: string) =>
    owner.page.waitForResponse((r) => r.url() === `${APP}/api/push` && r.request().method() === method).then((r) => r.status());
  await owner.page.goto(`${APP}/settings/notifications`);
  const stored = answer('PUT');
  await owner.page.getByRole('button', { name: 'Notify me on this device' }).click();
  expect(await stored).toBe(204);
  await shots(owner.page, 'notifications-device');

  const since = await lastConnectorSeq('push');
  expect((await vic.call('POST', `/shared/documents/${docId}/comments`, { anchor: null, body: `Another from Vic ${RUN}` })).status).toBe(201);
  await expect.poll(() => connectorCalls('push', since), { timeout: 30_000 }).toMatchObject([{ path: '/push/una', status: 201 }]);

  const removed = answer('DELETE');
  await owner.page.getByTestId('user-menu').click();
  await owner.page.getByRole('menuitem', { name: 'Sign out' }).click();
  expect(await removed).toBe(204);
  await owner.context.close();
});

test('opens the link after signing in on the way, and lands on the document', async ({ browser }) => {
  // The link: off until turned on, then View with no expiry.
  expect((await sharing()).link).toBeNull();
  const owner = await signIn(browser, 'una');
  await openEditor(owner.page, team, docId);
  await owner.page.getByTestId('share-button').click();
  const dialog = owner.page.getByRole('dialog');
  await dialog.getByRole('button', { name: 'Turn on link' }).click();
  await expect(dialog.getByLabel('Access with the link')).toHaveValue('View');
  await expect(dialog.getByLabel('When the link ends')).toHaveValue('never');
  const url = await dialog.getByTestId('link-value').inputValue();
  expect(url).toMatch(/\/l\/[A-Za-z0-9_-]{43}$/);
  await owner.context.close();

  // Signed out: the link page sends wes to sign in, and back to the link.
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await context.addInitScript(TOAST_PROBE);
  const page = await context.newPage();
  await page.goto(url);
  await expect(page).toHaveURL(/\/signin\?returnUrl=%2Fl%2F/);
  await signInOnForm(page, 'wes');
  await expect(page).toHaveURL(new RegExp(`/shared/d/${docId}$`), { timeout: 30_000 });
  // A View guest reads the reader document (CONTRACTS C18).
  await expect(page.getByTestId('editor')).toContainText('Ships in May.', { timeout: 20_000 });
  // The link replaced itself in the history: Back doesn't open it again.
  await page.goBack();
  await expect(page).not.toHaveURL(/\/l\//);
  expect((await sharing()).shares.some((s) => s.user.name === 'Wes E2e' && s.source === 'Link')).toBe(true);
  expect(await page.evaluate(() => (window as unknown as { __toasts: string[] }).__toasts)).toEqual([]);
  await context.close();
});

test('a link that is off says so in place', async ({ browser }) => {
  const guest = await signIn(browser, 'wes', { path: '/l/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA' });
  await expect(guest.page.getByTestId('link-page')).toHaveAttribute('data-phase', 'not-found');
  await expect(guest.page.getByRole('heading', { name: "This link doesn't work" })).toBeVisible();
  expect(await guest.page.evaluate(() => (window as unknown as { __toasts: string[] }).__toasts)).toEqual([]);
  await shots(guest.page, 'link-not-found');
  await guest.context.close();
});

test('invites someone new by email, who opens the document with that address; nobody else can', async ({ browser }) => {
  const newcomer = `yve-${RUN}`.toLowerCase();
  const address = `${newcomer}@example.test`;
  const owner = await signIn(browser, 'una');
  await openEditor(owner.page, team, docId);
  await owner.page.getByTestId('share-button').click();
  const dialog = owner.page.getByRole('dialog');
  const search = dialog.getByRole('combobox', { name: 'Name or email' });
  const invite = async () => {
    await search.fill(address);
    await dialog.getByRole('option', { name: /Invite by email/ }).click();
  };
  await dialog.getByLabel('Access for the person you add').selectOption('Comment');
  await invite();
  await expect(dialog).toContainText(`Invitation sent to ${address}.`);
  const row = dialog.getByTestId('share-entry').filter({ hasText: address });
  await expect(row).toContainText('Invited, until');
  await shots(owner.page, 'invitation');

  type Email = { kind: string; address?: string; title?: string; url?: string };
  const sent = (await accounts<Email[]>('GET', '/emails')).filter((email) => JSON.stringify(email).includes(address));
  expect(sent).toHaveLength(1);
  const url = `${APP}/invited/${docId}`;
  expect(JSON.stringify(sent[0])).toContain(url);

  // Without an email, the sender gets the link.
  await accounts('PUT', '/outage', {});
  await invite();
  await expect(dialog.getByTestId('pass-on-value')).toHaveValue(url);
  await accounts('DELETE', '/outage');

  // The link alone opens nothing.
  const other = await signIn(browser, 'wes2', { path: `/invited/${docId}` });
  await expect(other.page.getByRole('heading', { name: "This invitation can't be opened" })).toBeVisible();
  await expect(other.page.getByTestId('link-page')).toContainText("You're signed in as wes2@example.test.");
  await shots(other.page, 'invitation-not-found');
  await other.context.close();

  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  const page = await context.newPage();
  await page.goto(url);
  await signInOnForm(page, newcomer);
  await expect(page).toHaveURL(new RegExp(`/shared/d/${docId}$`), { timeout: 30_000 });
  await expect(page.getByTestId('editor')).toContainText('Ships in May.', { timeout: 20_000 });
  await context.close();
  // The share has a name, and the address is gone.
  const { shares, invitations } = await una.get<Sharing & { invitations: unknown[] }>(`/workspaces/${team}/documents/${docId}/sharing`);
  expect(invitations).toEqual([]);
  expect(shares.some((s) => s.access === 'Comment' && s.source === 'Direct' && s.user.name.toLowerCase().includes('yve'))).toBe(true);
  await owner.context.close();
});

test('removing a guest closes their open editor within 2 s, and the editor says access was refused', async ({ browser }) => {
  const guest = await signIn(browser, 'vic', { path: `/shared/d/${docId}` });
  await expect(guest.page.getByTestId('editor')).toContainText('Ships in May.');
  const owner = await signIn(browser, 'una');
  await openEditor(owner.page, team, docId);
  await owner.page.getByTestId('share-button').click();
  const dialog = owner.page.getByRole('dialog');
  await dialog.getByRole('button', { name: 'Remove Vic E2e' }).click();
  // After the close (4205) the editor asks for a new token, which is refused.
  const tokens: number[] = [];
  guest.page.on('response', (r) => {
    if (r.url().includes(`/shared/documents/${docId}/collab-token`)) tokens.push(Date.now());
  });
  await owner.page.getByRole('alertdialog').getByTestId('confirm').click();
  await expect(dialog.getByTestId('share-entry').filter({ hasText: 'Vic' })).toHaveCount(0);
  const removed = Date.now();
  await expect.poll(() => tokens.length, { timeout: 2_000, message: 'the guest was disconnected within 2 s' }).toBeGreaterThan(0);
  // A 404 from the token route after the close is final: the editor says so at once, with no retry.
  await expect(guest.page.getByTestId('access-removed')).toBeVisible({ timeout: 2_000 });
  expect(Date.now() - removed).toBeLessThan(2_500);
  expect((await vic.call('GET', `/shared/documents/${docId}`)).status).toBe(404);
  await owner.context.close();
  await guest.context.close();
});

/** The document's first top-level block with text, from its first version (the template's title heading). */
async function firstTextBlock(api: Api, slug: string, documentId: string): Promise<{ id: string; text: string }> {
  type Node = { type: string; text?: string; attrs?: { id?: string }; content?: Node[] };
  const [version] = await api.get<{ id: string }[]>(`/workspaces/${slug}/documents/${documentId}/versions`);
  const { content } = await api.get<{ content: Node }>(`/workspaces/${slug}/documents/${documentId}/versions/${version!.id}`);
  const textOf = (n: Node): string => n.text ?? (n.content ?? []).map(textOf).join('');
  const block = (content.content ?? []).find((b) => b.type !== 'liveSection' && textOf(b).length >= 4)!;
  return { id: block.attrs!.id!, text: textOf(block) };
}

/** Every request a page makes, to check it never leaves this site. */
function requests(page: Page): string[] {
  const urls: string[] = [];
  page.on('request', (r) => urls.push(r.url()));
  return urls;
}

/** A context with no saved session: an anonymous reader. */
async function anonymous(browser: Browser) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  return { context, page: await context.newPage() };
}

test('a public page renders anonymously from the API, loading nothing from elsewhere (faked render)', async ({ browser }) => {
  // The page itself against a faked GET /api/public/{token} (no collab render needed): signed out, no session, no
  // web fonts, images only from the page's own route, links without a referrer, and noindex.
  const { context, page } = await anonymous(browser);
  const urls = requests(page);
  const token = 'fake_public_token_for_the_e2e_render_check0';
  const file = '0f8fad5b-d9cb-469f-a165-70867728950e';
  await page.route(`**/api/public/${token}`, (route) =>
    route.fulfill({
      status: 200,
      headers: { 'Content-Type': 'application/json', ETag: '"h.1"', 'Cache-Control': 'no-cache', 'X-Robots-Tag': 'noindex, nofollow' },
      body: JSON.stringify({
        title: 'Faked public page',
        updatedAt: new Date().toISOString(),
        content: {
          type: 'doc',
          content: [
            { type: 'heading', attrs: { id: crypto.randomUUID(), level: 1 }, content: [{ type: 'text', text: 'Prices' }] },
            {
              type: 'paragraph',
              attrs: { id: crypto.randomUUID() },
              content: [
                { type: 'text', text: 'See ' },
                { type: 'text', text: 'acme', marks: [{ type: 'link', attrs: { href: 'https://acme.example/' } }] },
              ],
            },
            { type: 'image', attrs: { id: crypto.randomUUID(), fileId: 'https://tracker.example/pixel.png' } },
            { type: 'image', attrs: { id: crypto.randomUUID(), fileId: `/api/public/${token}/files/${file}` } },
            { type: 'mermaid', attrs: { source: 'graph TD; A-->B' } },
          ],
        },
        sections: [],
        citations: [{ name: 'Acme pricing', url: 'https://acme.example/pricing', fetchedAt: null }],
        pollSeconds: 30,
      }),
    })
  );
  await page.route(`**/api/public/${token}/files/${file}`, (route) => route.fulfill({ status: 404 }));
  await page.goto(`${APP}/p/${token}`);
  await expect(page.getByTestId('public-title')).toHaveText('Faked public page');
  await expect(page.locator('figure.public-mermaid svg')).toBeVisible();
  await expect(page.locator('meta[name="robots"]')).toHaveAttribute('content', 'noindex, nofollow');
  await expect(page.locator('a[href="https://acme.example/"]').first()).toHaveAttribute('rel', 'nofollow ugc noopener noreferrer');
  await expect(page.locator('img[src*="tracker.example"]')).toHaveCount(0);
  await shots(page, 'public-page');
  const elsewhere = urls.filter((u) => !u.startsWith(APP) && !u.startsWith('data:'));
  expect(elsewhere, 'requests that left the site').toEqual([]);
  // No sign-in: neither the identity provider nor a session was asked for.
  expect(urls.some((u) => u.includes('/protocol/openid-connect/'))).toBe(false);
  await context.close();
});

test('the public page lifecycle: published, current, leak-free, noindex, then gone', async ({ browser }) => {
  // A document with a live section filled by the stub model: its first fill waits as a pending suggestion. The other
  // section reads an API source whose URL holds a canary (a host that never resolves).
  const canary = `PUBCANARY${RUN}`;
  const sourceId = (
    await una.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.',
    })
  ).id;
  const apiSourceId = (
    await una.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Api',
      name: 'Acme releases API',
      connectionConfig: JSON.stringify({ url: `https://api.acme.invalid/releases?key=${canary}A`, method: 'GET' }),
    })
  ).id;
  const doc = await una.post<{ id: string }>(`/workspaces/${team}/documents`, {
    projectId,
    title: `Public ${RUN}`,
    content: { templateKey: 'battlecard', inputs: { pricingPage: { sourceId }, changelogFeed: { sourceId: apiSourceId } } },
  });
  const pricing = (await sections(una, team, doc.id)).find((s) => s.title === 'Pricing')!;
  const pending = await pendingSuggestion(una, team, doc.id, pricing.id);
  // Comments with canaries: one on the whole document, one anchored on the first words it has.
  await una.post(`/workspaces/${team}/documents/${doc.id}/comments`, { anchor: null, body: `Not for readers ${canary}C` });
  const first = await firstTextBlock(una, team, doc.id);
  const anchored = await una.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/comments`, {
    anchor: { start: { block: first.id, offset: 0 }, end: { block: first.id, offset: 4 }, quote: first.text.slice(0, 4) },
    body: `Anchored ${canary}D`,
  });

  const published = await una.call<{ url: string }>('PUT', `/workspaces/${team}/documents/${doc.id}/public-page`, { showCitations: true });
  expect(published.status).toBe(200);
  const url = published.json.url;
  const token = url.split('/p/')[1]!;
  const api = await fetch(`${APP}/api/public/${token}`);
  expect(api.headers.get('x-robots-tag')).toBe('noindex, nofollow');
  expect(api.headers.get('cache-control')).toBe('no-cache');
  // The citations footer names both sources; an API source never gets a URL.
  const view = (await api.json()) as { citations: { name: string; url: string | null }[] | null };
  expect(view.citations).toEqual(
    expect.arrayContaining([
      expect.objectContaining({ name: 'Acme pricing', url: null }),
      expect.objectContaining({ name: 'Acme releases API', url: null }),
    ])
  );

  const { context, page } = await anonymous(browser);
  const urls = requests(page);
  const response = await page.goto(url);
  // nginx sends the same headers for the page itself.
  expect(response!.headers()['x-robots-tag']).toBe('noindex, nofollow');
  expect(response!.headers()['referrer-policy']).toBe('no-referrer');
  await expect(page.getByTestId('public-title')).toHaveText(`Public ${RUN}`);
  await expect(page.getByTestId('public-live').first()).toContainText('Live');
  const pendingText = 'Updated by the stub model';
  const instruction = (pricing as unknown as { instruction: string }).instruction.slice(0, 40);
  expect(instruction.length).toBeGreaterThan(10);
  const leaks = [pendingText, canary, instruction, 'una@example.com', 'Una E2e', team, doc.id, anchored.id];
  const check = async () => {
    const html = await page.content();
    const json = await (await fetch(`${APP}/api/public/${token}`)).text();
    for (const leak of leaks) {
      expect(html, `page holds ${leak}`).not.toContain(leak);
      expect(json, `JSON holds ${leak}`).not.toContain(leak);
      expect(urls.filter((u) => u.includes(leak)), `a request carries ${leak}`).toEqual([]);
    }
    // No comment marks, and no suggestion marks or attributes.
    expect(json).not.toMatch(/"type":\s*"(comment|suggestionInsert|suggestionDelete)"/);
    expect(json).not.toMatch(/"suggestion":\s*\{/);
  };
  await check();

  // Accepted, the change reaches the open page within 40 s (a 30 s poll, plus the save debounce).
  await una.post(`/workspaces/${team}/suggestions/${pending.id}/accept`, {});
  await expect(page.getByTestId('public-content')).toContainText(pendingText, { timeout: 40_000 });
  expect(urls.filter((u) => !u.startsWith(APP) && !u.startsWith('data:'))).toEqual([]);
  leaks.shift();
  await check();

  // Unpublished, the open page turns into "not available" at its next check, and a fresh visit gets it at once.
  expect((await una.call('DELETE', `/workspaces/${team}/documents/${doc.id}/public-page`)).status).toBe(204);
  await expect(page.getByTestId('public-missing')).toBeVisible({ timeout: 40_000 });
  await page.goto(url);
  await expect(page.getByTestId('public-missing')).toBeVisible();
  await context.close();
});
