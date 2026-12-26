// Confluence (CONTRACTS C39.3), through the browser from the account to the document. The stub's `confluence` provider plays
// a Confluence Cloud site (http://connector-stub:8080/confluence, Basic stub@example.org:stub-confluence-token) with a
// page and two below it; `POST /_confluence/page` changes them. The backend's ConfluenceConnectorTests and
// AtlassianTokenCredentialCheckerTests cover the rules.
//
// Users: faye (Owner of a new team).
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { connectorCalls, resetStub, stub, untilCheckable } from '../../lib/connectors.ts';
import { RUN } from '../../lib/env.ts';
import { pendingSuggestion, stubCalls, suggestions } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test('a team connects Confluence, reads a page with those below it, and a change becomes a suggestion', async ({ browser }) => {
  const faye = new Api('faye');
  await faye.provision();
  const team = (await faye.createTeam(`Confluence ${RUN}`)).slug;
  const projectId = (await faye.project(team, 'Confluence E2E')).id;
  await resetStub('confluence');

  const { page } = await signIn(browser, 'faye', { path: `/w/${team}/projects/${projectId}?tab=sources` });
  await page.getByTestId('connect-account').click();
  await page.getByTestId('connect-pick-confluence').click();
  await page.getByTestId('connect-token-input').fill('not-the-token');
  await page.locator('#connect-meta-site').fill('http://connector-stub:8080/confluence/wiki');
  await page.locator('#connect-meta-flavor').selectOption({ label: 'Cloud' });
  await page.locator('#connect-meta-email').fill('stub@example.org');
  await page.getByTestId('connect-token-submit').click();
  await expect(page.getByTestId('connect-token-error')).toHaveText("Confluence didn't accept this token.");
  await page.getByTestId('connect-token-input').fill('stub-confluence-token');
  await page.getByTestId('connect-token-submit').click();
  await expect(page.getByTestId('account-label')).toHaveText('Confluence (connector-stub)');

  await page.getByTestId('add-source').click();
  await page.getByTestId('connector-Confluence').click();
  await expect(page.getByTestId('account-line')).toContainText('Reads through Confluence (connector-stub)');
  await page.locator('#source-field-1').fill('Runbook');
  await page.locator('#source-Confluence-page').fill('http://connector-stub:8080/confluence/wiki/spaces/ENG/pages/98316/Release+runbook');
  await page.getByLabel('Also read the pages below it').check();
  await page.getByTestId('add-source-submit').click();
  await expect(page.getByTestId('source-row').filter({ hasText: 'Runbook' })).toBeVisible();

  const [source] = await faye.get<{ id: string }[]>(`/workspaces/${team}/projects/${projectId}/sources`);
  const doc = await faye.createDocument(team, projectId, `Releases ${RUN}`, '# Releases\n\nHow we release.\n');
  const section = await faye.post<{ id: string }>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'When and how',
    instruction: 'Say when releases go out and how to undo one.',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    inputs: [{ kind: 'Source', sourceId: source.id, name: 'Runbook', enabled: true }],
    placement: {},
  });
  await pendingSuggestion(faye, team, doc.id, section.id);
  const prompt = async () => (await stubCalls({ section: section.id })).at(-1)?.prompt ?? '';
  expect(await prompt()).toContain('Releases go out on **Tuesday** at 10:00.');
  expect(await prompt()).toMatch(/# Release runbook[^]*# Announce a release[^]*# Roll back a release/);
  expect(JSON.stringify(await connectorCalls('confluence', 0))).not.toContain('stub-confluence-token');

  const [first] = await suggestions(faye, team, doc.id, 'Pending');
  await stub('/_confluence/page', { id: '98316', html: '<p>Releases go out on Thursday.</p>' });
  await untilCheckable(source.id);
  expect((await faye.call('POST', `/workspaces/${team}/projects/${projectId}/sources/${source.id}/check`)).status).toBe(202);
  await expect.poll(async () => (await suggestions(faye, team, doc.id, 'Pending'))[0]?.id, { timeout: 90_000 }).not.toBe(first.id);
  expect(await prompt()).toContain('Releases go out on Thursday.');
});
