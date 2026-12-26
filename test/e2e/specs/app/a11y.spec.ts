// Accessibility: axe-core on every page and state of the app (signed in, a guest, signed out, a phone), the open
// dialogs and menus (the command palette and the keyboard shortcuts among them), and the editor with each side-panel tab and menu; then keyboard-only walkthroughs (sign in, create
// a document, comment, accept a suggestion, share) and reduced motion. Serious and critical violations fail the test
// (softly, so one run reports every page); every violation, whatever its impact, is attached to the report as JSON.
import { randomUUID } from 'node:crypto';
import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Locator, type Page, type TestInfo } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { command, openEditor } from '../../lib/editor.ts';
import { ACCOUNTS, APP, RUN } from '../../lib/env.ts';
import { blockIds, pendingSuggestion, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice'];
const BLOCKING = ['serious', 'critical'];
const PHONE = { viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true };

const alma = new Api('alma');
const abel = new Api('abel');
const axel = new Api('axel');
let team = '';
let projectId = '';
let noteId = '';
let groupId = '';
/** A document with a live section (a change waiting), a comment thread and a guest. */
let doc: DocumentDetail;
let sectionId = '';
let publicUrl = '';

test.beforeAll(async () => {
  await Promise.all([alma, abel, axel].map((person) => person.provision()));
  team = (await alma.createTeam(`A11y ${RUN}`)).slug;
  await alma.setMember(team, abel, 'member');
  projectId = (await alma.project(team, 'A11y E2E')).id;
  await alma.project(team, 'A11y other');
  noteId = (
    await alma.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Acme pricing',
      connectionConfig: 'Acme Starter costs $15 per month.\nTeam costs $30 per month.',
    })
  ).id;
  doc = await alma.createDocument(team, projectId, `Pricing ${RUN}`, '## Pricing\n\nStarter costs $12 a month.\n\nClosing notes.');
  const ids = await blockIds(alma, team, doc);
  sectionId = (
    await alma.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
      title: 'Pricing',
      instruction: 'The Starter plan and its monthly price.',
      inputs: [{ kind: 'Source', sourceId: noteId }],
      placement: { wrapBlocks: ids.slice(0, 2) },
    })
  ).id;
  await pendingSuggestion(alma, team, doc.id, sectionId);
  await abel.post(`/workspaces/${team}/documents/${doc.id}/comments`, {
    anchor: { start: { block: ids[2], offset: 0 }, end: { block: ids[2], offset: 7 }, quote: 'Closing' },
    body: `Should this go, @[Alma E2e](arxtic-user:${await alma.userId()})?`,
  });
  await alma.post(`/workspaces/${team}/documents/${doc.id}/shares`, { userId: await axel.userId(), access: 'Comment' });
  // A group with Axel and Abel, shared with the document at View (C16.8): the share dialog and the Groups page list it.
  groupId = (await alma.post<{ id: string }>(`/workspaces/${team}/groups`, { name: `Client team ${RUN}` })).id;
  await alma.put(`/workspaces/${team}/groups/${groupId}/members/${await axel.userId()}`);
  await alma.put(`/workspaces/${team}/groups/${groupId}/members/${await abel.userId()}`);
  await alma.post(`/workspaces/${team}/documents/${doc.id}/group-shares`, { groupId, access: 'View' });
  publicUrl = (await alma.put<{ url: string }>(`/workspaces/${team}/documents/${doc.id}/public-page`, { showCitations: true })).url;
  // A review (C12.2): Alma verified it and Abel owns it, so the editor, the project and the public page show it.
  await alma.post(`/workspaces/${team}/documents/${doc.id}/review/verify`, { note: 'Checked the prices.' });
  await alma.put(`/workspaces/${team}/documents/${doc.id}/review`, { ownerUserId: await abel.userId(), intervalDays: 30 });
  // Something in the trash.
  const trashed = await alma.createDocument(team, projectId, `Old notes ${RUN}`, 'Gone.');
  await alma.ok('DELETE', `/workspaces/${team}/documents/${trashed.id}`);
});

/** Waits for the page to finish loading and its entrance animations to end. */
async function settle(page: Page): Promise<void> {
  await page.waitForLoadState('load');
  // Lists show skeletons until their data is in.
  await expect(page.locator('.skeleton')).toHaveCount(0, { timeout: 20_000 });
  // Dialogs and menus fade in: measure colours once they are opaque. Bounded: a spinner never finishes.
  await page.evaluate(() =>
    Promise.race([
      Promise.all(document.getAnimations().map((a) => a.finished.catch(() => undefined))),
      new Promise((resolve) => setTimeout(resolve, 1_500)),
    ])
  );
}

/** Runs axe on the page as it is now; serious or critical violations fail (softly, so every state is reported). */
async function audit(page: Page, label: string, info: TestInfo): Promise<void> {
  await settle(page);
  const { violations } = await new AxeBuilder({ page })
    .withTags(TAGS)
    // Experimental in axe, so off unless named: a control whose name drops its visible text (WCAG 2.5.3).
    .options({ rules: { 'label-content-name-mismatch': { enabled: true } } })
    .analyze();
  if (violations.length)
    await info.attach(`axe ${label}`, {
      body: JSON.stringify(
        violations.map((v) => ({ id: v.id, impact: v.impact, help: v.help, nodes: v.nodes.map((n) => n.target) })),
        null,
        2
      ),
      contentType: 'application/json',
    });
  const blocking = violations
    .filter((v) => BLOCKING.includes(v.impact ?? ''))
    .map((v) => `${v.impact} ${v.id}: ${v.help} at ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
  expect.soft(blocking, `${label} (${page.url().replace(APP, '')})`).toEqual([]);
}

/** Opens each path and audits it once its heading is there. */
async function auditPages(page: Page, paths: string[], info: TestInfo): Promise<void> {
  for (const path of paths) {
    await page.goto(APP + path);
    await expect(page.locator('h1').first()).toBeAttached({ timeout: 30_000 });
    await audit(page, path, info);
  }
}

/** Presses Tab (Shift+Tab with `back`) until `target` has focus; fails if it never does. Keyboard only. */
async function tabTo(page: Page, target: Locator, options: { back?: boolean; max?: number } = {}): Promise<void> {
  const key = options.back ? 'Shift+Tab' : 'Tab';
  await expect(target).toBeVisible();
  for (let i = 0; i < (options.max ?? 120); i++) {
    if (await target.evaluate((el) => el === document.activeElement || el.contains(document.activeElement), undefined, { timeout: 2_000 }))
      return;
    await page.keyboard.press(key);
  }
  throw new Error(`Tab never reached ${target}`);
}

const focusedTestId = (page: Page) => page.evaluate(() => document.activeElement?.getAttribute('data-testid') ?? null);

async function openTab(page: Page, tab: 'changes' | 'comments' | 'sources' | 'history' | 'assistant'): Promise<void> {
  if ((await page.locator('app-editor-side-panel').count()) === 0) await page.getByTestId('toggle-panel').click();
  await page.getByTestId(`panel-tab-${tab}`).click();
  await expect(page.getByTestId(`panel-${tab}`)).toBeVisible();
}

test.describe('axe', () => {
  test('every page of a workspace', async ({ browser }, info) => {
    const { page } = await signIn(browser, 'alma');
    await auditPages(
      page,
      [
        `/w/${team}`,
        `/w/${team}/review`,
        `/w/${team}/review/health`,
        `/w/${team}/projects`,
        `/w/${team}/projects/${projectId}`,
        `/w/${team}/search?q=Starter`,
        `/w/${team}/ask`,
        `/w/${team}/sources`,
        `/w/${team}/templates`,
        `/w/${team}/trash`,
        '/settings',
        '/settings/notifications',
        '/settings/api-keys',
        '/connect',
        `/w/${team}/settings`,
        `/w/${team}/settings/groups`,
        `/w/${team}/settings/files`,
        `/w/${team}/settings/activity`,
        `/w/${team}/settings/export`,
        '/notifications',
        '/shared',
        // An invitation that isn't the person's.
        '/invited/00000000-0000-0000-0000-000000000000',
      ],
      info
    );
    // An answer on the Ask page, with its source (the stub model's).
    const { runId } = await alma.post<{ runId: string }>(`/workspaces/${team}/ask`, { question: 'What does Starter cost?' });
    await page.goto(`${APP}/w/${team}/ask?run=${runId}`);
    await expect(page.getByTestId('assistant-sources')).toBeVisible({ timeout: 30_000 });
    await audit(page, 'ask answer', info);
    // The project's other tabs.
    await page.goto(`${APP}/w/${team}/projects/${projectId}`);
    for (const tab of ['sources', 'settings']) {
      await page.getByTestId(`tab-${tab}`).click();
      await audit(page, `project ${tab} tab`, info);
    }
    // A group, opened: its people (a picker for more) and its documents.
    await page.goto(`${APP}/w/${team}/settings/groups`);
    await page.getByTestId('group-open').first().click();
    await expect(page.getByTestId('group-document')).toBeVisible();
    await audit(page, 'group', info);
    // A Member's home page, and home's first question in a workspace with no documents.
    const { page: member } = await signIn(browser, 'abel');
    const empty = (await abel.personal()).slug;
    await auditPages(member, [`/w/${team}`, `/w/${empty}`], info);
    await member.getByTestId('start-link').fill('our pricing page');
    await member.keyboard.press('Enter');
    await expect(member.getByTestId('start-problem')).toBeVisible();
    await audit(member, 'home, not an address', info);
  });

  test('dialogs and menus', async ({ browser }, info) => {
    const { page } = await signIn(browser, 'alma', { path: `/w/${team}/templates` });
    // The command palette, empty and with results, and the keyboard shortcuts.
    await page.keyboard.press('Control+K');
    await expect(page.getByTestId('command-palette')).toBeVisible();
    await audit(page, 'command palette', info);
    await page.getByTestId('palette-input').fill('Pricing');
    await expect(page.getByTestId('palette-option').first()).toHaveAttribute('data-key', /^document:/);
    await audit(page, 'command palette results', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('command-palette')).toHaveCount(0);
    await page.keyboard.press('?');
    await expect(page.getByTestId('shortcuts-dialog')).toBeVisible();
    await audit(page, 'keyboard shortcuts', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('shortcuts-dialog')).toHaveCount(0);

    await page.getByTestId('template-card').first().getByTestId('use-template').click();
    await expect(page.getByTestId('template-dialog')).toBeVisible();
    await audit(page, 'template dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('template-dialog')).toHaveCount(0);

    await page.getByTestId('workspace-switcher').click();
    await expect(page.getByRole('menu')).toBeVisible();
    await audit(page, 'workspace switcher', info);
    await page.keyboard.press('Escape');

    await page.getByTestId('user-menu').click();
    await expect(page.getByRole('menu')).toBeVisible();
    await audit(page, 'account menu', info);
    await page.keyboard.press('Escape');

    await page.getByTestId('sidebar-create-project').click();
    await expect(page.getByRole('dialog')).toBeVisible();
    await audit(page, 'new project dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await page.goto(`${APP}/w/${team}/projects/${projectId}`);
    await page.getByTestId('import-markdown').click();
    await expect(page.getByRole('dialog')).toBeVisible();
    await audit(page, 'import dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await page.getByTestId('export-project').click();
    await expect(page.getByTestId('export-archive-dialog')).toBeVisible();
    await audit(page, 'export project dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await page.getByTestId('duplicate-document').first().click();
    await expect(page.getByTestId('duplicate-dialog')).toBeVisible();
    await audit(page, 'duplicate dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await page.goto(`${APP}/w/${team}/settings/export`);
    await page.getByTestId('export-workspace-button').click();
    await expect(page.getByTestId('export-archive-dialog')).toBeVisible();
    await audit(page, 'export workspace dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);
  });

  test('code, diagrams and task lists in the light theme, in the editor and on a public page', async ({ browser }, info) => {
    const markdown = '`code` and a [link](https://example.com).\n\n```ts\n// note\nconst price: number = 12;\n```\n\n'
      + '```mermaid\ngraph TD\n  A[Start] -->|yes| B[Done]\n```\n\n> [!NOTE]\n> A callout.\n\n- [x] done\n- [ ] open\n';
    const light = await alma.createDocument(team, projectId, `Light ${RUN}`, markdown);
    const url = (await alma.put<{ url: string }>(`/workspaces/${team}/documents/${light.id}/public-page`, { showCitations: false })).url;
    const { page } = await signIn(browser, 'alma');
    await page.addInitScript(() => localStorage.setItem('theme.arxtic', 'light'));
    await openEditor(page, team, light.id);
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
    await expect(page.locator('.ProseMirror svg[id*="mermaid"]')).toBeVisible();
    await audit(page, 'editor, light theme', info);
    await page.goto(url);
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
    await expect(page.locator('figure[data-rendered="true"]')).toBeVisible();
    await audit(page, 'public page, light theme', info);
  });

  test('the editor, its panel tabs, menus and dialogs', async ({ browser }, info) => {
    const { page } = await signIn(browser, 'alma');
    await openEditor(page, team, doc.id);
    await expect(page.locator(`app-live-section-view[data-section-id="${sectionId}"]`).getByTestId('live-state')).toHaveText(
      '1 change waiting',
      { timeout: 30_000 }
    );
    await audit(page, 'editor', info);

    for (const tab of ['changes', 'comments', 'sources', 'history', 'assistant'] as const) {
      await openTab(page, tab);
      await audit(page, `panel: ${tab}`, info);
    }
    // History: a version open, then compared with the current document; the restore confirmation.
    await openTab(page, 'history');
    await page.getByTestId('version-1').click();
    await expect(page.getByTestId('version-diff')).toBeVisible();
    await page.getByTestId('compare-current').click();
    await expect(page.getByTestId('diff-summary')).toBeVisible();
    await audit(page, 'history compare', info);
    await page.getByTestId('restore-version').click();
    await expect(page.getByRole('alertdialog').or(page.getByRole('dialog'))).toBeVisible();
    await audit(page, 'restore confirmation', info);
    await page.keyboard.press('Escape');
    await page.getByTestId('toggle-panel').click();

    // The selection (bubble) menu, then a comment on the selection.
    await page.locator('.ProseMirror p', { hasText: 'Closing notes' }).dblclick({ position: { x: 8, y: 8 } });
    await expect(page.getByTestId('selection-menu')).toBeVisible();
    await audit(page, 'selection menu', info);
    await page.keyboard.press('Control+Alt+KeyM');
    await expect(page.getByTestId('comment-draft')).toBeVisible();
    await audit(page, 'comment draft', info);
    await page.keyboard.press('Escape');

    // Keep this current, from a selection.
    await page.locator('.ProseMirror p', { hasText: 'Closing notes' }).dblclick({ position: { x: 8, y: 8 } });
    await page.getByTestId('selection-menu').getByTestId('keep-current').click();
    await expect(page.getByTestId('keep-current-dialog')).toBeVisible();
    await audit(page, 'keep current dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('keep-current-dialog')).toHaveCount(0);

    // The slash menu and the mention menu, at the end of the document.
    await page.locator('.ProseMirror p', { hasText: 'Closing notes' }).click();
    // The editor reads the new caret a moment after the click; keys pressed before that replace the old selection.
    await expect(page.getByTestId('selection-menu')).toBeHidden();
    await page.keyboard.press('End');
    await page.keyboard.press('Enter');
    await page.keyboard.type('/');
    await expect(page.getByTestId('slash-menu')).toBeVisible();
    await audit(page, 'slash menu', info);
    // A live value: choosing one, making one, and what it says about itself.
    await page.keyboard.type('value');
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('embed-picker')).toBeVisible();
    await audit(page, 'live value picker', info);
    await page.getByTestId('new-value-open').click();
    await expect(page.getByTestId('new-value')).toBeVisible();
    await audit(page, 'new live value', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('new-value')).toHaveCount(0);
    await command(page, 'insertContent', { type: 'mention', attrs: { kind: 'value', id: randomUUID(), label: '$49' } });
    await page.locator('.ProseMirror [data-kind="value"]').click();
    await expect(page.getByTestId('live-value')).toContainText('Its live section is gone');
    await audit(page, 'live value', info);
    await page.getByTestId('live-value-text').click();
    await expect(page.locator('.ProseMirror')).toBeFocused();
    await page.keyboard.press('End');
    await page.keyboard.type(' Ask @Ab');
    await expect(page.getByTestId('mention-menu')).toBeVisible();
    await audit(page, 'mention menu', info);
    await page.keyboard.press('Escape');

    // The link popover, find and replace, the outline.
    await page.keyboard.press('ControlOrMeta+k');
    await expect(page.getByTestId('link-editor')).toBeVisible();
    await audit(page, 'link editor', info);
    await page.keyboard.press('Escape');
    await page.getByTestId('open-find').click();
    await expect(page.getByTestId('find-query')).toBeVisible();
    await audit(page, 'find bar', info);
    await page.keyboard.press('Escape');
    await page.getByTestId('toggle-outline').click();
    await audit(page, 'outline', info);
    await page.getByTestId('toggle-outline').click();

    // The top bar's menus: the mode switch and More.
    await page.getByTestId('mode-switch').click();
    await expect(page.getByRole('menu')).toBeVisible();
    await audit(page, 'mode menu', info);
    await page.keyboard.press('Escape');
    await page.getByTestId('more-menu').click();
    await expect(page.getByRole('menu')).toBeVisible();
    await audit(page, 'more menu', info);
    await page.keyboard.press('Escape');

    // Save as template (More menu).
    await page.getByTestId('more-menu').click();
    await page.getByTestId('save-as-template').click();
    await expect(page.getByTestId('template-details-dialog')).toBeVisible();
    await audit(page, 'save as template dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('template-details-dialog')).toHaveCount(0);

    // Move to a project, and to the trash (More menu).
    for (const [item, state] of [['move-document', 'move dialog'], ['trash-document', 'trash question']] as const) {
      await page.getByTestId('more-menu').click();
      await page.getByTestId(item).click();
      await expect(page.locator('.dialog')).toBeVisible();
      await audit(page, state, info);
      await page.keyboard.press('Escape');
      await expect(page.locator('.dialog')).toHaveCount(0);
    }

    // The live section's settings.
    await page.locator(`app-live-section-view[data-section-id="${sectionId}"]`).getByTestId('live-settings').click();
    await expect(page.getByRole('dialog')).toBeVisible();
    await audit(page, 'section settings', info);
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    // The share dialog.
    await page.getByTestId('share-button').click();
    await expect(page.getByRole('dialog')).toBeVisible();
    await expect(page.getByTestId('share-entry').first()).toBeVisible();
    await audit(page, 'share dialog', info);
    // The people and groups found for a name.
    await page.getByTestId('people-search').fill('axel@example.com');
    await expect(page.getByTestId('people-candidate').first()).toBeVisible();
    await audit(page, 'share dialog with people found', info);
    await page.keyboard.press('Escape');
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    // The review dialog, from the review line under the title.
    await page.getByTestId('document-review').click();
    await expect(page.getByTestId('review-dialog').getByTestId('review-history')).toBeVisible();
    await audit(page, 'review dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('review-dialog')).toHaveCount(0);

    // The weekly report, from the document's menu.
    await page.getByTestId('more-menu').click();
    await page.getByTestId('weekly-report').click();
    await expect(page.getByTestId('report-dialog').getByTestId('report-reader').first()).toBeVisible();
    await audit(page, 'weekly report dialog', info);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('report-dialog')).toHaveCount(0);

    // A whiteboard (`/whiteboard`): the dialog with a drawing, a selected item and a note being typed, then the block.
    await page.locator('.ProseMirror p', { hasText: 'Closing notes' }).click();
    await page.keyboard.press('End');
    await page.keyboard.press('Enter');
    await page.keyboard.type('/whiteboard');
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('whiteboard-editor')).toBeVisible();
    const board = (await page.getByTestId('wb-board').boundingBox())!;
    await page.getByTestId('wb-tool-rect').click();
    await page.mouse.move(board.x + board.width * 0.2, board.y + board.height * 0.2);
    await page.mouse.down();
    await page.mouse.move(board.x + board.width * 0.4, board.y + board.height * 0.4, { steps: 3 });
    await page.mouse.up();
    await page.getByTestId('wb-tool-select').click();
    await page.mouse.click(board.x + board.width * 0.2, board.y + board.height * 0.3);
    await expect(page.getByTestId('wb-delete')).toBeVisible();
    await page.getByTestId('wb-board').focus();
    await page.keyboard.press('n');
    await page.keyboard.press('Enter');
    await page.getByTestId('wb-text-input').fill('Launch plan');
    await audit(page, 'whiteboard dialog', info);
    await page.getByTestId('wb-done').click();
    await expect(page.getByTestId('whiteboard-editor')).toHaveCount(0);
    await expect(page.getByTestId('whiteboard').locator('[data-item]')).toHaveCount(2);
    await audit(page, 'whiteboard block', info);
  });

  test('a guest: Shared with me and the shared document', async ({ browser }, info) => {
    const { page } = await signIn(browser, 'axel', { path: '/shared' });
    await expect(page.getByTestId('shared-document').first()).toBeVisible();
    await audit(page, '/shared (guest)', info);
    await page.goto(`${APP}/shared/d/${doc.id}`);
    await expect(page.getByTestId('save-status')).toHaveText(/Saved|View only/, { timeout: 30_000 });
    await audit(page, 'shared document (guest)', info);
  });

  test('signed out: the sign-in page, a public page and the end of connecting an account', async ({ browser }, info) => {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    try {
      const page = await context.newPage();
      await page.goto(`${APP}/signin`);
      await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible();
      await audit(page, '/signin', info);
      await page.goto(publicUrl.startsWith('http') ? publicUrl : APP + publicUrl);
      await expect(page.getByTestId('public-title')).toHaveText(`Pricing ${RUN}`);
      await audit(page, 'public page', info);
      await page.goto(`${APP}/connected?connector=google&result=connected`);
      await expect(page.getByTestId('connected-page')).toBeVisible();
      await audit(page, '/connected', info);
    } finally {
      await context.close();
    }
  });

  test('a phone: the menu, home, a project, the editor and its panel', async ({ browser }, info) => {
    const { page } = await signIn(browser, 'alma', { path: `/w/${team}`, context: PHONE });
    await expect(page.locator('h1').first()).toBeAttached();
    await audit(page, 'phone home', info);
    await page.getByTestId('open-drawer').click();
    await expect(page.getByTestId('close-drawer')).toBeVisible();
    await audit(page, 'phone menu', info);
    await page.getByTestId('close-drawer').click();
    await auditPages(page, [`/w/${team}/projects/${projectId}`, '/notifications'], info);
    await openEditor(page, team, doc.id);
    await audit(page, 'phone editor', info);
    // The title stays readable beside the controls (it used to shrink to one letter).
    const crumb = page.getByTestId('crumb-title');
    expect(await crumb.evaluate((el) => el.scrollWidth <= el.clientWidth + 1), 'the title is not cut short').toBe(true);
    await openTab(page, 'changes');
    await audit(page, 'phone editor panel', info);
  });
});

test.describe('keyboard only', () => {
  test('sign in', async ({ browser }) => {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    try {
      const page = await context.newPage();
      await page.goto(`${APP}/signin`);
      await tabTo(page, page.getByRole('button', { name: 'Sign in' }));
      await page.keyboard.press('Enter');
      await page.waitForURL((url) => url.href.startsWith(ACCOUNTS));
      await tabTo(page, page.getByLabel('Username'));
      await page.keyboard.type('abel');
      await page.keyboard.press('Enter');
      await expect(page.getByTestId('user-menu')).toBeVisible({ timeout: 60_000 });
    } finally {
      await context.close();
    }
  });

  test('create a document from the project page, title it and write in it', async ({ browser }) => {
    const { page } = await signIn(browser, 'abel', { path: `/w/${team}/projects/${projectId}` });
    await expect(page.getByTestId('project-name')).toBeVisible();
    await tabTo(page, page.getByTestId('new-document'));
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/, { timeout: 30_000 });
    await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
    const title = page.getByTestId('document-title');
    await tabTo(page, title);
    const name = `Typed ${RUN}`;
    await page.keyboard.type(name);
    // Enter moves on to the document's text.
    await page.keyboard.press('Enter');
    await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('.ProseMirror'))).toBe(true);
    await page.keyboard.type('Written without a mouse.');
    await expect(page.locator('.ProseMirror')).toContainText('Written without a mouse.');
    await expect(page.getByTestId('crumb-title')).toHaveText(name);
  });

  test('comment on a selection', async ({ browser }) => {
    const target = await abel.createDocument(team, projectId, `Comment ${RUN}`, 'Starter costs $12 a month.');
    const { page } = await signIn(browser, 'abel');
    await openEditor(page, team, target.id);
    // The text arrives with the collab sync: select only once it's there.
    await expect(page.locator('.ProseMirror')).toContainText('Starter costs $12 a month.');
    await tabTo(page, page.locator('.ProseMirror'));
    await page.keyboard.press('ControlOrMeta+Home');
    // One character at a time until the word is selected, as a person watching the selection would: a press that lands
    // while the editor redraws its selection can be lost.
    const selected = () => page.evaluate(() => document.getSelection()?.toString() ?? '');
    for (let i = 0; i < 12 && (await selected()) !== 'Starter'; i++) await page.keyboard.press('Shift+ArrowRight');
    await expect.poll(selected).toBe('Starter');
    // The editor takes the browser's selection over a moment later.
    await page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))));
    await page.keyboard.press('Control+Alt+KeyM');
    const draft = page.getByTestId('comment-draft');
    await expect(draft).toContainText('Starter');
    await expect(draft.getByTestId('comment-input')).toBeFocused();
    await page.keyboard.type('Is this per seat?');
    await page.keyboard.press('Control+Enter');
    await expect(page.getByTestId('comment-thread')).toContainText('Is this per seat?');
    await expect(page.locator('.ProseMirror .editor-comment')).toHaveText('Starter');
  });

  test('accept a suggestion from the Changes panel', async ({ browser }) => {
    const { page } = await signIn(browser, 'alma');
    await openEditor(page, team, doc.id);
    const header = page.locator(`app-live-section-view[data-section-id="${sectionId}"]`);
    await expect(header.getByTestId('live-state')).toHaveText('1 change waiting', { timeout: 30_000 });
    await tabTo(page, page.getByTestId('toggle-panel'));
    await page.keyboard.press('Enter');
    // The panel opens on a tab; arrow keys move between tabs.
    const tabs = page.locator('.editor-panel-tabs');
    await tabTo(page, tabs.locator('[role="tab"][tabindex="0"]'));
    // Home moves to the first tab, Changes (the focus follows a moment later).
    await page.keyboard.press('Home');
    await expect.poll(() => focusedTestId(page)).toBe('panel-tab-changes');
    await page.keyboard.press('Enter');
    const panel = page.getByTestId('panel-changes');
    await expect(panel).toBeVisible();
    await tabTo(page, panel.getByTestId('accept').first());
    await page.keyboard.press('Enter');
    await expect(header.getByTestId('live-state')).toHaveText('Up to date', { timeout: 30_000 });
  });

  test('share with a person, then close the dialog back onto Share', async ({ browser }) => {
    const target = await alma.createDocument(team, projectId, `Share ${RUN}`, 'For Axel.');
    const { page } = await signIn(browser, 'alma');
    await openEditor(page, team, target.id);
    const share = page.getByTestId('share-button');
    await tabTo(page, share);
    await page.keyboard.press('Enter');
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    const search = dialog.getByRole('combobox', { name: 'Name or email' });
    await expect(search).toBeFocused();
    await page.keyboard.type('axel@example.com');
    await expect(dialog.getByRole('option', { name: /Axel/ })).toBeVisible();
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    await expect(dialog.getByTestId('share-entry').filter({ hasText: 'Axel' })).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
    await expect(share).toBeFocused();
  });
});

test('reduced motion: animations end at once and nothing scrolls smoothly', async ({ browser }) => {
  const { context, page } = await signIn(browser, 'alma', { path: `/w/${team}/templates` });
  // Every scrollIntoView the app asks for, with its behavior.
  await context.addInitScript(() => {
    const seen: string[] = [];
    const original = Element.prototype.scrollIntoView;
    Element.prototype.scrollIntoView = function (this: Element, arg?: boolean | ScrollIntoViewOptions) {
      seen.push(typeof arg === 'object' ? (arg.behavior ?? 'auto') : 'auto');
      original.call(this, arg);
    };
    (window as unknown as { __scrolls: string[] }).__scrolls = seen;
  });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await page.getByTestId('template-card').first().getByTestId('use-template').click();
  await expect(page.getByTestId('template-dialog')).toBeVisible();
  // The dialog's entrance, spinners and pulses: all over at once.
  await expect
    .poll(() => page.evaluate(() => document.getAnimations().filter((a) => a.playState === 'running').length), { timeout: 2_000 })
    .toBe(0);
  await page.keyboard.press('Escape');

  // Opening a comment from its highlight brings its card into view, without smooth scrolling.
  await openEditor(page, team, doc.id);
  const scrolls = () => page.evaluate(() => (window as unknown as { __scrolls: string[] }).__scrolls);
  await page.locator('.ProseMirror .editor-comment').first().click();
  await expect(page.getByTestId('panel-comments')).toBeVisible();
  await expect.poll(async () => (await scrolls()).length).toBeGreaterThan(0);
  expect(await scrolls()).not.toContain('smooth');
});

test('forced colours (Windows high contrast): the chosen tab, segment and page stand out', async ({ browser }) => {
  const { page } = await signIn(browser, 'alma', { path: `/w/${team}/projects/${projectId}` });
  await page.emulateMedia({ forcedColors: 'active' });
  // Loaded afresh in forced colours: switching them on mid-page starts colour transitions.
  await page.reload();
  const style = (locator: Locator) =>
    locator.evaluate((el) => {
      const s = getComputedStyle(el);
      return { background: s.backgroundColor, line: s.borderBottomColor };
    });
  // The project's tabs: only the chosen one keeps its line (forced colours draw transparent borders).
  await expect(page.getByTestId('tab-documents')).toBeVisible();
  const tab = await style(page.locator('.tab.tab-active').first());
  expect(tab.line).not.toBe((await style(page.locator('.tab:not(.tab-active)').first())).line);
  // The sidebar's current page (the project).
  const current = await style(page.locator('[data-testid="sidebar-projects"] .nav-link-active'));
  expect(current.background).not.toBe((await style(page.getByTestId('nav-notifications'))).background);
  // A segmented control: the comments' Open and Resolved.
  await openEditor(page, team, doc.id);
  await openTab(page, 'comments');
  const segment = await style(page.getByTestId('panel-comments').locator('.segment.segment-active').first());
  expect(segment.background).not.toBe((await style(page.getByTestId('panel-comments').locator('.segment:not(.segment-active)').first())).background);
});
