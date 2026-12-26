// Weekly reports (CONTRACTS C12.4). The stack's worker sweeps every two seconds, so a report set for the next minute is
// made then. No AI is needed.
//
// Users: wanda (Owner of a new team), wim (a Viewer there).
//
//   1. Wanda sets one up from the document's menu, for herself and Wim. At its time the document's history has a dated
//      report, and each hears of it by email.
//   2. She changes the text, and the next report says where. Wim's notification opens it at what changed, and the project's
//      channel has it too.
//   3. She stops it. The reports stay.
import { expect, test } from '@playwright/test';
import { accounts } from '../../lib/accounts.ts';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { stub } from '../../lib/connectors.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Version = { id: string; reason: string; name: string | null; summary: string | null };
type Email = { sub: string; subject: string; intro: string; action: { url: string } };

const wanda = new Api('wanda');
const wim = new Api('wim');
let team = '';
let projectId = '';
let doc: DocumentDetail;

/** The day and time a report is made in one to two minutes, in UTC. */
function soon(): { weekday: string; time: string } {
  const at = new Date(Date.now() + 65_000);
  return { weekday: at.toLocaleDateString('en-US', { weekday: 'long', timeZone: 'UTC' }), time: at.toISOString().slice(11, 16) };
}

const reports = async (): Promise<Version[]> =>
  (await wanda.get<Version[]>(`/workspaces/${team}/documents/${doc.id}/versions`)).filter((v) => v.reason === 'Report');
const emails = async (): Promise<Email[]> => (await accounts<Email[]>('GET', '/emails')).filter((e) => e.subject.startsWith(doc.title));

test.beforeAll(async () => {
  await Promise.all([wanda.provision(), wim.provision()]);
  team = (await wanda.createTeam(`Reports ${RUN}`)).slug;
  await wanda.setMember(team, wim, 'viewer');
  projectId = (await wanda.project(team, 'Reports E2E')).id;
  await wanda.call('PUT', `/workspaces/${team}/projects/${projectId}/channel`, {
    format: 'signed',
    address: `http://connector-stub:8080/channels/in/report-${RUN}`,
    events: ['report'],
    enabled: true,
  });
  doc = await wanda.createDocument(team, projectId, `Rivals ${RUN}`, '# Prices\n\nOrbit costs $10.\n\n# Team\n\nSix people.');
});

test('is set up from the menu, and made and emailed at its time', async ({ browser }) => {
  test.setTimeout(240_000);
  const { page } = await signIn(browser, 'wanda');
  await openEditor(page, team, doc.id);
  await page.getByTestId('more-menu').click();
  await page.getByTestId('weekly-report').click();
  const dialog = page.getByTestId('report-dialog');
  await expect(dialog.getByTestId('report-reader')).toHaveCount(2);
  await dialog.getByLabel('Wim').check();
  const { weekday, time } = soon();
  await dialog.getByTestId('rhythm-timezone').selectOption('UTC');
  await dialog.getByTestId('rhythm-weekday').selectOption(weekday);
  await dialog.getByTestId('rhythm-time').fill(time);
  await dialog.getByTestId('report-save').click();
  await expect(dialog).toHaveCount(0);

  await expect.poll(async () => (await reports()).length, { timeout: 180_000 }).toBe(1);
  expect((await reports())[0]).toMatchObject({ name: expect.stringMatching(/^Report of \d+ \w+ \d{4}$/), summary: null });
  await expect.poll(async () => (await emails()).length, { timeout: 15_000 }).toBe(2);
});

test('the next one says where the document changed, in the history, by email and in the channel', async ({ browser }) => {
  test.setTimeout(240_000);
  const { page } = await signIn(browser, 'wanda');
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p', { hasText: 'Orbit costs' }).click();
  await page.keyboard.press('End');
  await page.keyboard.type(' Now $12.');
  const readers = [await wanda.userId(), await wim.userId()];
  await wanda.put(`/workspaces/${team}/documents/${doc.id}/report`, { ...soon(), timezone: 'UTC', readers });
  await expect.poll(async () => (await reports()).length, { timeout: 180_000 }).toBe(2);
  const summary = 'Changed since the last report: Prices.';
  const [latest] = await reports();
  expect(latest!.summary).toBe(summary);

  await expect.poll(async () => (await emails()).length, { timeout: 15_000 }).toBe(4);
  const email = (await emails()).find((e) => e.intro === summary)!;
  expect(email.action.url).toBe(`${APP}/w/${team}/d/${doc.id}?panel=history&version=${latest!.id}`);
  const posted = async () => ((await stub(`/_channels/posts?name=report-${RUN}`, undefined, 'GET')) as { body: string }[]).map((p) => p.body).join();
  await expect.poll(posted, { timeout: 60_000 }).toContain(summary);

  const reader = await signIn(browser, 'wim');
  await reader.page.goto(`${APP}/notifications`);
  await reader.page.getByText(`${doc.title}: report of`).first().click();
  const panel = reader.page.getByTestId('panel-history');
  await expect(panel.getByTestId('version-title')).toHaveText(latest!.name!);
  await expect(panel.getByRole('radio', { name: 'Since the last report' })).toBeChecked();
  await expect(panel.getByTestId('diff-edited').locator('ins')).toContainText('Now $12.');
});

test('stops, and the reports it made stay', async ({ browser }) => {
  const { page } = await signIn(browser, 'wanda');
  await openEditor(page, team, doc.id);
  await page.getByTestId('more-menu').click();
  await page.getByTestId('weekly-report').click();
  await expect(page.getByTestId('report-status')).toContainText('The last one was made');
  await page.getByTestId('report-stop').click();
  await expect(page.getByTestId('report-dialog')).toHaveCount(0);
  expect(await wanda.get(`/workspaces/${team}/documents/${doc.id}/report`)).toMatchObject({ report: null });
  expect(await reports()).toHaveLength(2);
});
