// The collab connection's lifetime (CONTRACTS C6, C7): with compose.lifetime.yaml the collab service closes every
// connection after 15 seconds with 4206. The editor reconnects with a fresh token on the same Y.Doc, never shows the
// page offline, and nothing typed across the reconnects is lost, for the writer, the other person and the server.
import { expect, test, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { Api } from '../../lib/api.ts';
import { command, editorText, openEditor } from '../../lib/editor.ts';
import { PROJECT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

const LIFETIME_MS = 15_000;
const kim = new Api('kim');
const lee = new Api('lee');
let team = '';
let projectId = '';

/** The collab container's Collab__MaxConnectionMinutes ('' when unset: the 60-minute default). */
const configuredMinutes = () =>
  execFileSync('docker', ['inspect', '-f', '{{range .Config.Env}}{{println .}}{{end}}', `${PROJECT}-collab-1`], { encoding: 'utf8' })
    .split('\n')
    .find((line) => line.startsWith('Collab__MaxConnectionMinutes='))
    ?.split('=')[1] ?? '';

/** Every save state the page showed (`data-state` of the save status), recorded in the page as it changes. */
const SAVE_STATE_PROBE = () => {
  const seen: string[] = [];
  (window as unknown as { __saveStates: string[] }).__saveStates = seen;
  const record = () => {
    const state = document.querySelector('[data-testid="save-status"]')?.getAttribute('data-state');
    if (state && seen[seen.length - 1] !== state) seen.push(state);
  };
  new MutationObserver(record).observe(document, { subtree: true, childList: true, attributes: true, attributeFilter: ['data-state'] });
};
const saveStates = (page: Page) => page.evaluate(() => (window as unknown as { __saveStates: string[] }).__saveStates);

/** Counts the page's `/collab` WebSockets and the collab tokens it fetched. */
function watch(page: Page) {
  const seen = { sockets: 0, tokens: [] as string[] };
  page.on('websocket', (socket) => {
    if (new URL(socket.url()).pathname === '/collab') seen.sockets++;
  });
  page.on('response', async (response) => {
    if (response.url().endsWith('/collab-token') && response.ok()) seen.tokens.push(((await response.json()) as { token: string }).token);
  });
  return seen;
}

test.beforeAll(async () => {
  const minutes = configuredMinutes();
  if (!(Number(minutes) > 0 && Number(minutes) * 60_000 === LIFETIME_MS)) {
    throw new Error(
      `The collab service's Collab__MaxConnectionMinutes is '${minutes || 'unset'}', not 0.25: recreate it with ` +
        'test/e2e/compose.lifetime.yaml first (README.md, step 4).'
    );
  }
  await kim.provision();
  await lee.provision();
  team = (await kim.createTeam(`Lifetime ${RUN}`)).slug;
  await kim.setMember(team, lee, 'member');
  projectId = (await kim.project(team, 'Lifetime E2E')).id;
});

test('connections reach their lifetime: both editors reconnect with fresh tokens, never offline, and keep every word', async ({ browser }) => {
  test.setTimeout(150_000);
  const doc = await kim.createDocument(team, projectId, 'Long session', 'Start.');
  const { context: ka, page: a } = await signIn(browser, 'kim');
  const { context: kb, page: b } = await signIn(browser, 'lee');
  await ka.addInitScript(SAVE_STATE_PROBE);
  await kb.addInitScript(SAVE_STATE_PROBE);
  const seenA = watch(a);
  const seenB = watch(b);
  await openEditor(a, team, doc.id);
  await openEditor(b, team, doc.id);
  await expect(a.getByTestId('save-status')).toHaveText('Saved');
  await expect(b.getByTestId('save-status')).toHaveText('Saved');
  const firstSockets = seenA.sockets;

  // Type a word every two seconds for more than two lifetimes, from both sides, so some land while a connection is
  // closing or reconnecting.
  const words: string[] = [];
  await command(a, 'focus', 'end');
  const until = Date.now() + 2 * LIFETIME_MS + 6_000;
  for (let i = 0; Date.now() < until; i++) {
    const [page, word] = i % 2 === 0 ? [a, ` a${i}`] : [b, ` b${i}`];
    await command(page, 'focus', 'end');
    await page.keyboard.type(word);
    words.push(word.trim());
    await page.waitForTimeout(2_000);
  }

  // Each page reconnected at least twice, every connect with its own token.
  expect(seenA.sockets - firstSockets, 'kim reconnected after each lifetime').toBeGreaterThanOrEqual(2);
  expect(seenB.sockets, 'lee reconnected after each lifetime').toBeGreaterThanOrEqual(3);
  for (const seen of [seenA, seenB]) {
    expect(seen.tokens.length).toBeGreaterThanOrEqual(seen.sockets);
    expect(new Set(seen.tokens).size, 'no token is reused').toBe(seen.tokens.length);
  }

  // Nothing was lost: both editors and the stored projection hold every word, in the same order.
  await expect(a.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(b.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  const text = await editorText(a);
  for (const word of words) expect(text).toContain(word);
  await expect.poll(() => editorText(b)).toBe(text);
  await expect.poll(() => kim.markdown(team, doc.id), { timeout: 20_000 }).toContain(text);

  // A reconnect the server asked for never shows the page offline (the editor waits RESUME_GRACE_MS before saying so).
  for (const page of [a, b]) expect(await saveStates(page)).not.toContain('offline');
});
