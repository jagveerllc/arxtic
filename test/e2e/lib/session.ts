// Browser sessions: one context per person, signed in on the form of the stand-in for Accounts.
import { expect, test, type Browser, type BrowserContext, type BrowserContextOptions, type Page } from '@playwright/test';
import { EDITOR_PROBE } from './editor.ts';
import { ACCOUNTS, APP } from './env.ts';

export type Session = { context: BrowserContext; page: Page };

/**
 * The sessions this worker opened, with the spec file that opened them. Every page holds a /collab WebSocket from the
 * same address, and nginx allows 50 per address (NGINX_COLLAB_MAX_CONNECTIONS_PER_IP), so a spec's sessions are closed
 * when the next spec file signs someone in. Within a file they stay open: serial scenarios share pages.
 */
const opened: { file: string; context: BrowserContext }[] = [];

async function closeEarlierFiles(file: string): Promise<void> {
  for (const session of opened.filter((s) => s.file !== file)) {
    opened.splice(opened.indexOf(session), 1);
    await session.context.close().catch(() => undefined);
  }
}

/** Every toast's text, collected from the start of the page (window.__toasts). */
export const TOAST_PROBE = () => {
  const w = window as unknown as { __toasts: string[] };
  w.__toasts = [];
  const watch = () =>
    new MutationObserver((records) => {
      for (const record of records)
        record.addedNodes.forEach((node) => {
          if (!(node instanceof HTMLElement)) return;
          const toasts = node.matches('.toast') ? [node] : [...node.querySelectorAll('.toast')];
          toasts.forEach((el) => w.__toasts.push((el.textContent ?? '').trim()));
        });
    }).observe(document.documentElement, { childList: true, subtree: true });
  if (document.documentElement) watch();
  else document.addEventListener('DOMContentLoaded', watch);
};

export const toasts = (page: Page) => page.evaluate(() => (window as unknown as { __toasts: string[] }).__toasts);

/** Signs in from wherever the page is. */
export async function signInOnForm(page: Page, username: string): Promise<void> {
  await page.getByTestId('sign-in').click();
  await page.waitForURL((url) => url.href.startsWith(ACCOUNTS));
  await page.getByLabel('Username').fill(username);
  await page.getByRole('button', { name: 'Sign in' }).click();
}

/** A new browser context signed in as `username`, on the app's home page (or `path`). */
export async function signIn(
  browser: Browser,
  username: string,
  options: { path?: string; context?: BrowserContextOptions } = {}
): Promise<Session> {
  const { file } = test.info();
  await closeEarlierFiles(file);
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 }, ...options.context });
  opened.push({ file, context });
  await context.addInitScript(TOAST_PROBE);
  await context.addInitScript(EDITOR_PROBE);
  const page = await context.newPage();
  await page.goto(APP + (options.path ?? '/'));
  await signInOnForm(page, username);
  // The sidebar's user menu; the editor's full layout has its save status instead.
  await expect(page.locator('[data-testid="user-menu"], [data-testid="save-status"]').first()).toBeAttached({ timeout: 30_000 });
  return { context, page };
}
