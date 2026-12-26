// A new account that Accounts is still setting up, and a session that ended there.
import { expect, test } from '@playwright/test';
import { accounts } from '../../lib/accounts.ts';
import { Api } from '../../lib/api.ts';
import { APP } from '../../lib/env.ts';
import { signIn, signInOnForm } from '../../lib/session.ts';

test("a new account's first page waits for its workspaces, then opens one", async ({ browser }) => {
  const context = await browser.newContext();
  const page = await context.newPage();
  // Until Accounts has put the workspaces into the person's token, the server refuses every request but the first ones.
  let ready = false;
  await page.route(/\/api\/(workspaces|notifications)/, (route) =>
    ready
      ? route.continue()
      : route.fulfill({
          status: 403,
          contentType: 'application/problem+json',
          body: JSON.stringify({ type: 'account-not-ready', status: 403 }),
        })
  );
  await page.goto(APP);
  await signInOnForm(page, 'zoe');
  await expect(page.getByTestId('setting-up')).toBeVisible({ timeout: 20_000 });
  // One round of asking again is refused too.
  await page.waitForResponse((response) => new URL(response.url()).pathname === '/api/workspaces');
  ready = true;
  await expect(page).toHaveURL(/\/w\/[a-z0-9-]+$/, { timeout: 20_000 });
  await context.close();
});

test('a session that ended sends the person to sign in, then back to where they were', async ({ browser }) => {
  await new Api('yuri').provision();
  const { context, page } = await signIn(browser, 'yuri');
  const slug = new URL(page.url()).pathname.split('/')[2]!;

  // End the session as an idle timeout would, and let the stored access token run out so the page has to renew it.
  await accounts('DELETE', '/people/yuri/sessions');
  await page.evaluate(() => {
    for (const key of Object.keys(localStorage).filter((k) => k.startsWith('oidc.user:'))) {
      const user = JSON.parse(localStorage.getItem(key)!) as { expires_at: number };
      user.expires_at = Math.floor(Date.now() / 1000) - 60;
      localStorage.setItem(key, JSON.stringify(user));
    }
  });

  await page.goto(`${APP}/w/${slug}/projects`);
  await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible({ timeout: 20_000 });
  await expect(page).toHaveURL(/\/signin\?returnUrl=/);
  await signInOnForm(page, 'yuri');
  await expect(page).toHaveURL(new RegExp(`/w/${slug}/projects$`), { timeout: 30_000 });
  await context.close();
});
