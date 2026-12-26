// The document editor (the SPA's features/editor): opening it, and reading what it shows.
import { expect, type Page } from '@playwright/test';
import { APP } from './env.ts';

/** A tiny 16×16 PNG. */
export const PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAHUlEQVR4nGP8z8DwnwEJMDEwMDCiCzAw/GcgUwMAQ+MCHuK+f2QAAAAASUVORK5CYII=',
  'base64'
);

/** Opens a document and waits until it is connected (Saved) or read-only (View only). */
export async function openEditor(page: Page, slug: string, id: string): Promise<void> {
  await page.goto(`${APP}/w/${slug}/d/${id}`);
  await settle(page);
}

/** Waits until the editor shows Saved or View only. */
export async function settle(page: Page): Promise<void> {
  await expect(page.getByTestId('save-status')).toHaveText(/Saved|View only/, { timeout: 30_000 });
  await expect(page.locator('.ProseMirror')).toBeVisible();
}

/** The document's text, without other people's caret labels. */
export const editorText = (page: Page) =>
  page.locator('.ProseMirror').evaluate((el) => {
    const copy = el.cloneNode(true) as HTMLElement;
    copy.querySelectorAll('.collaboration-carets__caret').forEach((c) => c.remove());
    return copy.textContent ?? '';
  });

/** The editor's own selection head, as offset/size in its text block. */
export const caret = (page: Page) =>
  page.evaluate(() => {
    const { $head } = editorOf().state.selection;
    return `${$head.parentOffset}/${$head.parent.content.size}`;
  });

/** Runs a Tiptap command on the page's editor, e.g. `focus('end')` or `setTextSelection(1)`. */
export const command = (page: Page, name: string, ...args: unknown[]) =>
  page.evaluate(
    ([name, args]) => (editorOf().commands as unknown as Record<string, (...a: unknown[]) => boolean>)[name as string]!(...(args as unknown[])),
    [name, args] as const
  );

/** The Tiptap editor behind `.ProseMirror` (the editor exposes it as `element.editor`), typed loosely for page scripts. */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type PageEditor = any;
declare global {
  function editorOf(): PageEditor;
}

/** Installs `editorOf()` in every page of a context, for page scripts. */
export const EDITOR_PROBE = () => {
  (globalThis as unknown as { editorOf: () => unknown }).editorOf = () =>
    (document.querySelector('.ProseMirror') as unknown as { editor: unknown }).editor;
};

/** Dispatches a paste of `html` (and plain text) into the editor. */
export const pasteHtml = (page: Page, html: string, plain = 'fallback') =>
  page.evaluate(
    ([html, plain]) => {
      const data = new DataTransfer();
      data.setData('text/html', html);
      data.setData('text/plain', plain);
      document
        .querySelector('.ProseMirror')!
        .dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    },
    [html, plain] as const
  );

/** Dispatches a paste of image files into the editor. */
export const pasteImage = (page: Page, png: Buffer, name = 'pasted.png') =>
  page.evaluate(
    ([b64, name]) => {
      const bytes = Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));
      const data = new DataTransfer();
      data.items.add(new File([bytes], name, { type: 'image/png' }));
      document
        .querySelector('.ProseMirror')!
        .dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    },
    [png.toString('base64'), name] as const
  );
