// Back with an unsent comment, and switching between teams that share a name. CI runs these against the images it built
// (cloudbuild/ci.yaml), so they need nothing but the stack.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

const nell = new Api('nell');

test.beforeAll(async () => {
  await nell.provision();
});

test('Stay keeps an unsent comment and the next Back still returns to its project', async ({ browser }) => {
  const { slug } = await nell.createTeam(`Navigation ${RUN}`);
  const { id, name } = await nell.project(slug, 'Notes');
  await nell.createDocument(slug, id, 'Notes');

  const list = `${APP}/w/${slug}/projects/${id}`;
  const { page } = await signIn(browser, 'nell', { path: `/w/${slug}/projects/${id}` });
  await page.getByTestId('document-link').click();
  await expect(page.getByTestId('toggle-panel')).toBeVisible();
  if (!(await page.getByTestId('panel-tab-comments').isVisible())) await page.getByTestId('toggle-panel').click();
  await page.getByTestId('panel-tab-comments').click();
  await page.getByTestId('comment-new').click();
  const draft = page.getByTestId('comment-input');
  await draft.fill('Please review this section.');
  const editor = page.url();

  await page.goBack();
  await page.getByRole('button', { name: 'Stay', exact: true }).click();
  await expect(page).toHaveURL(editor);
  await expect(draft).toHaveValue('Please review this section.');

  await page.goBack();
  await page.getByRole('button', { name: 'Leave anyway' }).click();
  await expect(page).toHaveURL(list);
  await expect(page.getByTestId('project-name')).toHaveText(name);
  await page.goForward();
  await expect(page).toHaveURL(editor);
  await expect(page.getByTestId('comment-input')).toHaveCount(0);
});

test('the workspace menu identifies teams sharing a name, closes on rotation and switches by slug', async ({ browser }) => {
  const name = `Research ${RUN}`;
  const first = await nell.createTeam(name);
  const second = await nell.createTeam(name);

  const { page } = await signIn(browser, 'nell', { path: `/w/${first.slug}`, context: { hasTouch: true } });
  const opener = page.getByTestId('workspace-switcher');
  await expect(opener).toHaveAccessibleName(`${name} ${first.slug}`);
  await opener.press('ArrowDown');
  const current = page.getByTestId(`switch-${first.slug}`);
  const other = page.getByTestId(`switch-${second.slug}`);
  await expect(current).toHaveAttribute('aria-current', 'true');
  await expect(current).toHaveAccessibleName(new RegExp(first.slug));
  await expect(other).toHaveAccessibleName(new RegExp(second.slug));
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(opener).toHaveAttribute('aria-expanded', 'false');
  await page.getByRole('button', { name: 'Open menu' }).tap();
  await opener.tap();
  await other.tap();
  await expect(page).toHaveURL(`${APP}/w/${second.slug}`);
  await page.getByRole('button', { name: 'Open menu' }).tap();
  await expect(opener).toHaveAccessibleName(`${name} ${second.slug}`);
  await expect(opener).toHaveAttribute('aria-expanded', 'false');
});
