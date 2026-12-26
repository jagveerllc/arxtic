// Whiteboards (CONTRACTS C2 `whiteboard`): inserted from the slash menu, drawn in the dialog with the pointer and the
// keyboard, written back as one change that keeps what someone else drew meanwhile, exported as Markdown and HTML,
// drawn on a public page, and suggested as one block in suggesting mode.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { command, openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { storedMarkdown } from '../../lib/stack.ts';

const wanda = new Api('wanda');
const wes = new Api('wes');
let team = '';
let projectId = '';

test.beforeAll(async () => {
  await wanda.provision();
  await wes.provision();
  team = (await wanda.createTeam(`Boards ${RUN}`)).slug;
  await wanda.setMember(team, wes, 'member');
  projectId = (await wanda.project(team, 'Whiteboard E2E')).id;
});

/** Drags on the board from one point to another, in fractions of its size. */
async function drag(page: Page, from: [number, number], to: [number, number]): Promise<void> {
  const box = (await page.getByTestId('wb-board').boundingBox())!;
  await page.mouse.move(box.x + box.width * from[0], box.y + box.height * from[1]);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width * ((from[0] + to[0]) / 2), box.y + box.height * ((from[1] + to[1]) / 2), { steps: 4 });
  await page.mouse.move(box.x + box.width * to[0], box.y + box.height * to[1], { steps: 4 });
  await page.mouse.up();
}

/** The scene of the document's first whiteboard, as the editor holds it. */
const sceneOf = (page: Page) =>
  page.evaluate(() => {
    let scene: string | null = null;
    editorOf().state.doc.descendants((node: { type: { name: string }; attrs: Record<string, unknown> }) => {
      if (node.type.name === 'whiteboard' && scene === null) scene = node.attrs['scene'] as string;
    });
    return scene ? (JSON.parse(scene) as { h: number; items: { k: string; t?: string; c: string }[] }) : null;
  });

test('draw a board with the pointer and the keyboard; Done keeps what someone else drew meanwhile', async ({ browser }) => {
  const doc = await wanda.createDocument(team, projectId, `Board ${RUN}`, 'Plan for May.');
  const { page } = await signIn(browser, 'wanda');
  const { page: other } = await signIn(browser, 'wes');
  await openEditor(page, team, doc.id);
  await openEditor(other, team, doc.id);

  await command(page, 'focus', 'end');
  await page.keyboard.press('Enter');
  await page.keyboard.type('/whiteb');
  await expect(page.getByTestId('slash-menu')).toContainText('Whiteboard');
  await page.keyboard.press('Enter');
  const dialog = page.getByTestId('whiteboard-editor');
  await expect(dialog).toBeVisible();
  await expect(page.getByTestId('wb-board')).toBeFocused();

  // The pen, then a blue rectangle and an arrow.
  await drag(page, [0.1, 0.2], [0.3, 0.35]);
  await page.getByTestId('wb-tool-rect').click();
  await page.getByTestId('wb-color-blue').click();
  await drag(page, [0.4, 0.2], [0.6, 0.5]);
  await page.keyboard.press('a');
  await expect(page.getByTestId('wb-tool-arrow')).toHaveAttribute('aria-pressed', 'true');
  await drag(page, [0.62, 0.35], [0.8, 0.35]);
  // A sticky note from the keyboard.
  await page.getByTestId('wb-board').focus();
  await page.keyboard.press('n');
  await page.keyboard.press('Enter');
  await page.getByTestId('wb-text-input').fill('Ship in May');
  await page.keyboard.press('Control+Enter');
  await expect(page.getByTestId('wb-text-input')).toHaveCount(0);
  await expect(page.getByTestId('wb-board').locator('[data-item]:not(.wb-hit)')).toHaveCount(4);
  await page.screenshot({ path: OUT + 'whiteboard-dialog.png' });

  // Meanwhile Wes adds text to the same board (it has reached him empty).
  await expect(other.getByTestId('whiteboard')).toBeVisible({ timeout: 20_000 });
  await other.getByTestId('whiteboard-edit').click();
  await other.getByTestId('wb-tool-text').click();
  await other.getByTestId('wb-board').click({ position: { x: 40, y: 300 } });
  await other.getByTestId('wb-text-input').fill('Owner: Wes');
  await other.keyboard.press('Enter');
  await other.getByTestId('wb-done').click();
  await expect(other.getByTestId('whiteboard-editor')).toHaveCount(0);
  // Wanda sees it in her dialog before she is done.
  await expect(page.getByTestId('wb-board').locator('text', { hasText: 'Owner: Wes' })).toBeVisible({ timeout: 20_000 });

  await page.getByTestId('wb-done').click();
  await expect(dialog).toHaveCount(0);
  await expect.poll(async () => (await sceneOf(other))?.items.map((i) => i.k).sort()).toEqual(['arrow', 'note', 'pen', 'rect', 'text']);
  const scene = (await sceneOf(page))!;
  expect(scene.items.find((i) => i.k === 'rect')!.c).toBe('blue');
  expect(scene.items.find((i) => i.k === 'note')!.t).toBe('Ship in May');
  await expect(page.getByTestId('whiteboard').locator('svg[role="img"]')).toHaveAttribute('aria-label', /Ship in May/);
  await page.getByTestId('whiteboard').screenshot({ path: OUT + 'whiteboard-block.png' });

  // Stored, exported and searchable as its text.
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 20_000 }).toContain('```whiteboard');
  const markdown = await wanda.call('GET', `/workspaces/${team}/documents/${doc.id}/export?format=md`);
  expect(markdown.text).toMatch(/```whiteboard\n\{"v":1,"h":900,"items":\[.*"t":"Ship in May"/);
  const html = await wanda.call('GET', `/workspaces/${team}/documents/${doc.id}/export?format=html`);
  expect(html.text).toMatch(/<figure[^>]* class="whiteboard"/);
  expect(html.text).toContain('<svg');

  // A public page draws it (no scene JSON in the page).
  const token = (await wanda.put<{ url: string }>(`/workspaces/${team}/documents/${doc.id}/public-page`, {})).url.split('/p/')[1]!;
  const reader = await (await browser.newContext()).newPage();
  await reader.goto(`${APP}/p/${token}`);
  const board = reader.getByTestId('public-whiteboard');
  await expect(board.locator('svg')).toHaveAttribute('aria-label', /Ship in May/);
  await expect(board.locator('[data-item]:not(.wb-hit)')).toHaveCount(5);
  expect(await board.getAttribute('data-whiteboard')).toBeNull();
  await reader.context().close();
});

test('Cancel drops the session; in suggesting mode the board changes as one suggestion', async ({ browser }) => {
  const doc = await wanda.createDocument(
    team,
    projectId,
    `Suggested board ${RUN}`,
    'Intro.\n\n```whiteboard\n{"v":1,"h":600,"items":[{"id":"n1","k":"note","c":"yellow","x":40,"y":40,"w":280,"h":200,"t":"First idea"}]}\n```'
  );
  const { page } = await signIn(browser, 'wes');
  await openEditor(page, team, doc.id);
  await expect(page.getByTestId('whiteboard').locator('[data-item]')).toHaveCount(1);

  // Cancel: nothing changes.
  await page.getByTestId('whiteboard-edit').click();
  await drag(page, [0.5, 0.5], [0.7, 0.7]);
  await page.getByTestId('wb-cancel').click();
  expect((await sceneOf(page))!.items).toHaveLength(1);

  // Suggesting mode: the edited board is a suggestion until someone accepts it.
  await page.getByTestId('mode-switch').click();
  await page.getByTestId('mode-suggesting').click();
  await expect(page.getByTestId('mode-switch')).toHaveAttribute('aria-label', 'Mode: Suggesting');
  await page.getByTestId('whiteboard-edit').last().click();
  await page.getByTestId('wb-tool-ellipse').click();
  await drag(page, [0.5, 0.4], [0.8, 0.8]);
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('whiteboard-editor')).toHaveCount(0);
  await expect(page.locator('[data-suggestion-op="insert"] [data-testid="whiteboard"]')).toHaveCount(1);
  await expect(page.locator('[data-suggestion-op="delete"] [data-testid="whiteboard"]')).toHaveCount(1);
  // The stored text (the accepted view) still has the board as it was.
  await expect.poll(() => storedMarkdown(doc.id), { timeout: 20_000 }).toContain('First idea');
  expect(await storedMarkdown(doc.id)).not.toContain('"k":"ellipse"');
});
