// The interface's languages (docs/ARXTIC.md, "Languages"): a browser that prefers French gets the frame in French on
// its own; a language picked in the settings is kept with the account and starts the app again in it; Automatic goes
// back to the browser's. Documents aren't translated.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { signIn } from '../../lib/session.ts';

const lena = new Api('lena');

test.beforeAll(async () => {
  await lena.provision();
});

const nav = (page: Page) => page.getByRole('navigation', { name: /^(Workspace|Arbeitsbereich|Espace de travail)$/ });

const picker = (page: Page) => page.getByTestId('setting-language');
const picked = (page: Page) => picker(page).locator('option:checked');

test('a browser that prefers French gets French; a picked language stays until Automatic', async ({ browser }) => {
  const french = { path: '/settings', context: { locale: 'fr-FR' } };
  const { page } = await signIn(browser, 'lena', french);
  await expect(page.locator('html')).toHaveAttribute('lang', 'fr');
  await expect(nav(page).getByRole('link', { name: 'Accueil' })).toBeVisible();
  await expect(page.getByTestId('nav-notifications')).toContainText('Notifications');
  await expect(picked(page)).toHaveText('Automatique (Français)');

  // Deutsch: the app starts again in German, and stays German on the next visit and in another browser.
  await picker(page).selectOption({ label: 'Deutsch' });
  await expect(page.locator('html')).toHaveAttribute('lang', 'de');
  await expect(nav(page).getByRole('link', { name: 'Startseite' })).toBeVisible();
  await expect(page.getByTestId('nav-notifications')).toContainText('Benachrichtigungen');
  await expect(picked(page)).toHaveText('Deutsch');
  await nav(page).getByRole('link', { name: 'Startseite' }).click();
  await expect(page.getByRole('heading', { name: 'Was soll aktuell bleiben?' })).toBeVisible();
  const other = await signIn(browser, 'lena', french);
  await expect(other.page.locator('html')).toHaveAttribute('lang', 'de');
  await expect(picked(other.page)).toHaveText('Deutsch');
  await other.context.close();

  // Automatic: back to the browser's French.
  await page.goto('/settings');
  await picker(page).selectOption({ label: 'Automatisch (Français)' });
  await expect(page.locator('html')).toHaveAttribute('lang', 'fr');
  await expect(nav(page).getByRole('link', { name: 'Accueil' })).toBeVisible();

  // English, picked explicitly, wins over the browser's French.
  await picker(page).selectOption({ label: 'English' });
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await expect(nav(page).getByRole('link', { name: 'Home' })).toBeVisible();
  await picker(page).selectOption({ label: 'Automatic (Français)' });
  await expect(page.locator('html')).toHaveAttribute('lang', 'fr');
});

test('an English browser stays in English', async ({ browser }) => {
  const { page } = await signIn(browser, 'lena', { path: '/settings', context: { locale: 'en-GB' } });
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await expect(nav(page).getByRole('link', { name: 'Home' })).toBeVisible();
  await expect(picked(page)).toHaveText('Automatic (English)');
});
