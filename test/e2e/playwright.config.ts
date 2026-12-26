// End-to-end tests against a running compose stack (README.md). One worker: the scenarios share one stack, and the
// collaboration scenario stops and starts its collab service.
import { defineConfig, devices } from '@playwright/test';
import { APP } from './lib/env.ts';

export default defineConfig({
  testDir: './specs',
  outputDir: './test-results/artifacts',
  workers: 1,
  fullyParallel: false,
  forbidOnly: !!process.env['CI'],
  retries: 0,
  timeout: 120_000,
  expect: { timeout: 15_000 },
  reporter: [['list'], ['html', { open: 'never', outputFolder: './playwright-report' }]],
  use: {
    ...devices['Desktop Chrome'],
    baseURL: APP,
    headless: true,
    // A system Chrome instead of Playwright's Chromium, when CHROME points at one.
    ...(process.env['CHROME'] ? { launchOptions: { executablePath: process.env['CHROME'] } } : {}),
    viewport: { width: 1280, height: 900 },
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    actionTimeout: 15_000,
    navigationTimeout: 30_000,
  },
  projects: [
    { name: 'app', testDir: './specs/app' },
    // The editor and the public page in Firefox and WebKit (npm run test:browsers).
    { name: 'firefox', testDir: './specs/browsers', use: { ...devices['Desktop Firefox'], viewport: { width: 1280, height: 900 }, launchOptions: {} } },
    { name: 'webkit', testDir: './specs/browsers', use: { ...devices['Desktop Safari'], viewport: { width: 1280, height: 900 }, launchOptions: {} } },
    // The collab connection lifetime, with compose.lifetime.yaml's collab (npm run test:lifetime).
    { name: 'lifetime', testDir: './specs/lifetime' },
  ],
});
