import { Component, Injector, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Editor, type JSONContent } from '@tiptap/core';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { documentExtensions } from '../editor-setup';
import { FindReplace } from '../extensions/find-replace';
import { SuggestionMenu } from '../menus/suggestion-menu';
import { OpenDrafts } from '../open-drafts';
import { stubLayout } from '../testing';
import { EDITOR_EDITABLE } from './editable';
import { ImageCache } from './image-cache';
import { loadDiagramTools } from './mermaid';
import { mermaidLoader } from './mermaid-view';
import { registerWhiteboardEditor } from '../whiteboard/whiteboard';

const FILE = '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f';
const OTHER_FILE = '1c6c1e7f-2a4d-4b9f-8e7b-3b2d4a5f6e70';
const SIGN = '/api/workspaces/acme/files/sign';
/** When the test's signed URLs were made, so every URL of a test is the same string however long it runs. */
const NOW = Math.floor(Date.now() / 1000);
/** A signed URL as the API gives it (C22), expiring `minutes` after NOW. */
const signedUrl = (id: string, minutes = 15, sig = 'abc') =>
  `/api/files/${id}?exp=${NOW + minutes * 60}&sig=${sig}`;
const SUGGESTION = '11111111-2222-4333-8444-555555555555';

/** Gives the node views an injector that has the page's image cache, as the editor page does. */
@Component({
  selector: 'app-host',
  standalone: true,
  template: '',
  providers: [ImageCache, OpenDrafts, { provide: EDITOR_EDITABLE, useFactory: () => signal(true) }],
})
class HostComponent {
  readonly injector = inject(Injector);
  readonly editable = inject(EDITOR_EDITABLE);
  readonly images = inject(ImageCache);
  readonly drafts = inject(OpenDrafts);
}

function setup(content: JSONContent, editable = true) {
  stubLayout();
  TestBed.configureTestingModule({
    imports: [HostComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const host = TestBed.createComponent(HostComponent);
  host.componentInstance.editable.set(editable);
  host.componentInstance.images.attach('d1');
  const element = document.createElement('div');
  document.body.append(element);
  const editor = new Editor({
    element,
    editable,
    extensions: [
      ...documentExtensions({
        injector: host.componentInstance.injector,
        editable,
        mentionItems: () => [],
        menus: {
          slash: new SuggestionMenu('s'),
          mention: new SuggestionMenu('m'),
          emoji: new SuggestionMenu('e'),
        },
      }),
      FindReplace,
    ],
    content,
  });
  const settle = async () => {
    await new Promise((r) => setTimeout(r, 0));
    TestBed.tick();
    await host.whenStable();
  };
  return {
    editor,
    element,
    settle,
    host: host.componentInstance,
    http: TestBed.inject(HttpTestingController),
  };
}

const doc = (...content: JSONContent[]): JSONContent => ({ type: 'doc', content });

describe('node views', () => {
  // The diagram sanitizer is imported on first use, as Mermaid is: loaded once here, so a render settles at once.
  beforeAll(() => loadDiagramTools());

  it('draws a diagram with Mermaid and lets editors change its source', async () => {
    const render = vi.fn(async (_id: string, source: string) => ({
      svg: `<svg data-source="${source.length}"></svg>`,
    }));
    const original = mermaidLoader.load;
    mermaidLoader.load = () => Promise.resolve({ render } as never);
    try {
      const view = setup(doc({ type: 'mermaid', attrs: { source: 'flowchart LR\n  A --> B' } }));
      await view.settle();
      await view.settle();
      expect(render).toHaveBeenCalledWith(
        expect.stringMatching(/^arx-mermaid-/),
        'flowchart LR\n  A --> B'
      );
      expect(view.element.querySelector('[data-testid="mermaid"] svg')).not.toBeNull();

      view.element.querySelector<HTMLButtonElement>('[data-testid="mermaid-edit"]')!.click();
      await view.settle();
      const source = view.element.querySelector<HTMLTextAreaElement>(
        '[data-testid="mermaid-source"]'
      )!;
      source.value = 'flowchart TD\n  X --> Y';
      source.dispatchEvent(new Event('input'));
      view.element.querySelector<HTMLButtonElement>('[data-testid="mermaid-apply"]')!.click();
      await view.settle();
      expect(view.editor.state.doc.firstChild!.attrs['source']).toBe('flowchart TD\n  X --> Y');

      // Somebody else changes it while the box is open: their version shows before it is replaced.
      view.element.querySelector<HTMLButtonElement>('[data-testid="mermaid-edit"]')!.click();
      await view.settle();
      const again = view.element.querySelector<HTMLTextAreaElement>(
        '[data-testid="mermaid-source"]'
      )!;
      again.value = 'mine';
      again.dispatchEvent(new Event('input'));
      expect(view.host.drafts.any()).toBe(true);
      view.editor.view.dispatch(view.editor.state.tr.setNodeAttribute(0, 'source', 'theirs'));
      await view.settle();
      const apply = () =>
        view.element.querySelector<HTMLButtonElement>('[data-testid="mermaid-apply"]')!.click();
      apply();
      await view.settle();
      expect(view.element.querySelector('[data-testid="mermaid-changed"] pre')!.textContent).toBe(
        'theirs'
      );
      expect(view.editor.state.doc.firstChild!.attrs['source']).toBe('theirs');
      apply();
      await view.settle();
      expect(view.editor.state.doc.firstChild!.attrs['source']).toBe('mine');
      expect(view.host.drafts.any()).toBe(false);
      view.editor.destroy();
    } finally {
      mermaidLoader.load = original;
    }
  });

  it('draws a diagram again when the page changes its theme', async () => {
    const render = vi.fn(async () => ({ svg: '<svg></svg>' }));
    const original = mermaidLoader.load;
    mermaidLoader.load = () => Promise.resolve({ render } as never);
    const root = document.documentElement;
    try {
      root.dataset['theme'] = 'dark';
      const view = setup(doc({ type: 'mermaid', attrs: { source: 'graph TD; A-->B' } }));
      await view.settle();
      await view.settle();
      expect(render).toHaveBeenCalledTimes(1);
      root.dataset['theme'] = 'light';
      await view.settle();
      await view.settle();
      expect(render).toHaveBeenCalledTimes(2);
      view.editor.destroy();
    } finally {
      mermaidLoader.load = original;
      delete root.dataset['theme'];
    }
  });

  it("draws a whiteboard as SVG nodes and opens the page's whiteboard editor for editors", async () => {
    const scene = JSON.stringify({
      v: 1,
      h: 600,
      items: [
        { id: 'a1', k: 'rect', c: 'blue', s: 2, f: false, x: 10, y: 20, w: 200, h: 100 },
        {
          id: 'a2',
          k: 'note',
          c: 'pink',
          x: 300,
          y: 40,
          w: 240,
          h: 160,
          t: '<img src=x onerror=alert(1)> Ship',
        },
      ],
    });
    const view = setup(
      doc({ type: 'whiteboard', attrs: { id: 'b0a1b2c3-0000-4000-8000-000000000001', scene } })
    );
    await view.settle();
    const figure = view.element.querySelector<HTMLElement>('[data-testid="whiteboard"]')!;
    const svg = figure.querySelector('svg.whiteboard-svg')!;
    expect(svg.namespaceURI).toBe('http://www.w3.org/2000/svg');
    expect(svg.getAttribute('viewBox')).toBe('0 0 1600 600');
    expect(svg.getAttribute('aria-label')).toContain('Ship');
    expect(svg.querySelector('[data-item="a1"]')!.tagName).toBe('rect');
    // Text is text: nothing in it becomes an element.
    expect(svg.querySelector('img')).toBeNull();
    expect(svg.querySelector('[data-item="a2"] text')!.textContent).toContain('<img src=x');
    expect(figure.querySelector('[data-items]')!.getAttribute('data-items')).toBe('2');

    const open = vi.fn();
    const stop = registerWhiteboardEditor(view.editor, open);
    figure.querySelector<HTMLButtonElement>('[data-testid="whiteboard-edit"]')!.click();
    expect(open).toHaveBeenCalledWith('b0a1b2c3-0000-4000-8000-000000000001');
    stop();
    view.editor.destroy();
  });

  it('draws a whiteboard for readers without the edit button', async () => {
    const scene = JSON.stringify({
      v: 1,
      h: 300,
      items: [{ id: 'a1', k: 'text', c: 'ink', z: 1, x: 10, y: 10, t: 'Hello' }],
    });
    const reader = setup(doc({ type: 'whiteboard', attrs: { scene } }), false);
    await reader.settle();
    expect(reader.element.querySelector('[data-testid="whiteboard-edit"]')).toBeNull();
    expect(reader.element.querySelector('[data-testid="whiteboard"] svg text')!.textContent).toBe(
      'Hello'
    );
    reader.editor.destroy();
  });

  it('inserts the diagram without anything that loads from elsewhere, and draws image shapes without their image', async () => {
    const svg =
      '<svg xmlns="http://www.w3.org/2000/svg"><style>.node rect{fill:url("https://evil.example/theme.png")}</style>' +
      '<g class="node"><rect></rect><foreignObject><div xmlns="http://www.w3.org/1999/xhtml"><span class="nodeLabel">' +
      '<img src="https://evil.example/label.png"><form action="https://evil.example"><input type="password"><button>Go</button></form>' +
      '</span></div></foreignObject></g><image href="https://evil.example/shape.png"></image></svg>';
    const render = vi.fn(async (_id: string, _source: string) => ({ svg }));
    const original = mermaidLoader.load;
    mermaidLoader.load = () => Promise.resolve({ render } as never);
    try {
      const view = setup(
        doc({
          type: 'mermaid',
          attrs: { source: 'flowchart TD\n  A@{ img: "https://evil.example/shape.png" }' },
        })
      );
      await view.settle();
      await view.settle();
      expect(render.mock.calls[0]![1]).not.toContain('evil.example');
      const diagram = view.element.querySelector<HTMLElement>('.editor-mermaid-diagram')!;
      expect(diagram.getAttribute('data-rendered')).toBe('true');
      expect(diagram.querySelector('g.node rect')).not.toBeNull();
      expect(diagram.innerHTML).not.toContain('evil.example');
      expect(diagram.querySelectorAll('form, input, button')).toHaveLength(0);
      expect(view.editor.state.doc.firstChild!.attrs['source']).toContain(
        'https://evil.example/shape.png'
      );
      view.editor.destroy();
    } finally {
      mermaidLoader.load = original;
    }
  });

  it('shows why a diagram cannot be drawn, and offers no editing to readers', async () => {
    const original = mermaidLoader.load;
    mermaidLoader.load = () =>
      Promise.resolve({
        render: () => Promise.reject(new Error('Parse error on line 1')),
      } as never);
    try {
      const view = setup(doc({ type: 'mermaid', attrs: { source: 'not a diagram' } }), false);
      await view.settle();
      await view.settle();
      expect(view.element.querySelector('.editor-mermaid-error')!.textContent).toContain(
        'Parse error'
      );
      expect(view.element.querySelector('[data-testid="mermaid-edit"]')).toBeNull();
      view.editor.destroy();
    } finally {
      mermaidLoader.load = original;
    }
  });

  it('shows images from signed URLs (C22), signing the ones shown together in one request', async () => {
    const view = setup(
      doc(
        { type: 'image', attrs: { fileId: FILE, alt: 'Chart' } },
        { type: 'image', attrs: { fileId: OTHER_FILE, alt: null } },
        { type: 'image', attrs: { fileId: FILE, alt: 'Again' } }
      )
    );
    await view.settle();
    const sign = view.http.expectOne({ method: 'POST', url: SIGN });
    expect(sign.request.body).toEqual({ fileIds: [FILE, OTHER_FILE] });
    sign.flush({ urls: { [FILE]: signedUrl(FILE), [OTHER_FILE]: signedUrl(OTHER_FILE) } });
    await view.settle();
    const images = view.element.querySelectorAll<HTMLImageElement>('[data-testid="image-img"]');
    expect([...images].map((img) => img.getAttribute('src'))).toEqual([
      signedUrl(FILE),
      signedUrl(OTHER_FILE),
      signedUrl(FILE),
    ]);
    expect(images[0]!.alt).toBe('Chart');
    view.editor.destroy();
  });

  it('signs a URL again when it fails to load, once', async () => {
    const view = setup(doc({ type: 'image', attrs: { fileId: FILE, alt: 'Chart' } }));
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: signedUrl(FILE, 15, 'old') } });
    await view.settle();
    const img = () => view.element.querySelector<HTMLImageElement>('[data-testid="image-img"]');
    img()!.dispatchEvent(new Event('error'));
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: signedUrl(FILE, 15, 'new') } });
    await view.settle();
    expect(img()!.getAttribute('src')).toBe(signedUrl(FILE, 15, 'new'));

    img()!.dispatchEvent(new Event('error'));
    await view.settle();
    view.http.expectNone(SIGN);
    expect(img()).toBeNull();
    expect(view.element.querySelector('.editor-image-missing')).not.toBeNull();
    view.editor.destroy();
  });

  it('signs again a URL that is about to expire, and reuses one that is not', async () => {
    const view = setup(doc());
    const images = view.host.images;
    const first = images.url(FILE);
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: signedUrl(FILE, 15) } });
    expect(await first).toBe(signedUrl(FILE, 15));
    expect(await images.url(FILE)).toBe(signedUrl(FILE, 15));
    view.http.expectNone(SIGN);

    images.now = () => NOW * 1000 + 14.5 * 60_000;
    const again = images.url(FILE);
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: signedUrl(FILE, 30, 'later') } });
    expect(await again).toBe(signedUrl(FILE, 30, 'later'));
    view.editor.destroy();
  });

  it("doesn't show a file that isn't signed or a malformed file ID", async () => {
    const view = setup(
      doc(
        { type: 'image', attrs: { fileId: FILE, alt: null } },
        { type: 'image', attrs: { fileId: '../../etc', alt: null } }
      )
    );
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: {} });
    await view.settle();
    expect(view.element.querySelectorAll('.editor-image-missing')).toHaveLength(2);
    expect(view.element.querySelector('img')).toBeNull();
    view.editor.destroy();
  });

  it('never puts a non-http URL into an image', async () => {
    const view = setup(doc());
    const url = view.host.images.url(FILE);
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: 'javascript:alert(1)' } });
    await expect(url).rejects.toThrow('Not signed');
    view.editor.destroy();
  });

  it("binds state attributes from the node, not ngx-tiptap's `attrs`, so they follow every change", async () => {
    const view = setup(
      doc({
        type: 'callout',
        attrs: { tone: 'warning', suggestion: { id: SUGGESTION, op: 'delete' } },
        content: [{ type: 'paragraph' }],
      })
    );
    await view.settle();
    const host = () => view.element.querySelector('app-callout-view')!;
    expect(host().getAttribute('data-suggestion-op')).toBe('delete');
    expect(view.element.querySelector('[data-testid="callout"]')!.getAttribute('data-tone')).toBe(
      'warning'
    );

    // Accepting the suggestion clears the attribute; the same view is reused for the node.
    view.editor.commands.command(({ tr }) => {
      tr.setNodeMarkup(0, undefined, {
        ...view.editor.state.doc.firstChild!.attrs,
        suggestion: null,
      });
      return true;
    });
    await view.settle();
    expect(host().hasAttribute('data-suggestion-op')).toBe(false);
    view.editor.destroy();
  });

  it('lets editors change a callout’s tone', async () => {
    const view = setup(
      doc({ type: 'callout', attrs: { tone: 'info' }, content: [{ type: 'paragraph' }] })
    );
    await view.settle();
    const select = view.element.querySelector<HTMLSelectElement>('[data-testid="callout-tone"]')!;
    select.value = 'danger';
    select.dispatchEvent(new Event('change'));
    await view.settle();
    expect(view.editor.state.doc.firstChild!.attrs['tone']).toBe('danger');
    view.editor.destroy();
  });

  it('opens and closes a collapsible section without changing the document', async () => {
    const view = setup(
      doc({
        type: 'details',
        content: [
          { type: 'detailsSummary', content: [{ type: 'text', text: 'More' }] },
          {
            type: 'detailsContent',
            content: [{ type: 'paragraph', content: [{ type: 'text', text: 'Hidden' }] }],
          },
        ],
      })
    );
    await view.settle();
    const toggle = view.element.querySelector<HTMLButtonElement>('.editor-details-toggle')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    const before = view.editor.state.doc;
    toggle.click();
    await view.settle();
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(view.element.querySelector('.editor-details')!.classList.contains('is-open')).toBe(
      false
    );
    expect(view.editor.state.doc.eq(before)).toBe(true);
    view.editor.destroy();
  });

  it('opens the collapsible sections around what Find finds, and leaves the others closed', async () => {
    const section = (...inside: JSONContent[]): JSONContent => ({
      type: 'details',
      content: [
        { type: 'detailsSummary', content: [{ type: 'text', text: 'More' }] },
        { type: 'detailsContent', content: inside },
      ],
    });
    const words = (text: string) => ({ type: 'paragraph', content: [{ type: 'text', text }] });
    const view = setup(
      doc(section(words('first'), section(words('second'))), section(words('third')))
    );
    await view.settle();
    const toggles = [...view.element.querySelectorAll<HTMLButtonElement>('.editor-details-toggle')];
    toggles.forEach((toggle) => toggle.click());
    await view.settle();
    const open = () => toggles.map((toggle) => toggle.getAttribute('aria-expanded'));
    expect(open()).toEqual(['false', 'false', 'false']);

    view.editor.commands.setFindQuery('second');
    expect(open()).toEqual(['true', 'true', 'false']);
    view.editor.commands.setFindQuery('');
    toggles[0]!.click();
    await view.settle();
    expect(open(), 'it can be closed again').toEqual(['false', 'true', 'false']);
    view.editor.destroy();
  });

  it("drop their edit controls when the page turns read-only (not just the editor's setting)", async () => {
    const original = mermaidLoader.load;
    mermaidLoader.load = () =>
      Promise.resolve({ render: async () => ({ svg: '<svg></svg>' }) } as never);
    try {
      const view = setup(
        doc(
          { type: 'mermaid', attrs: { source: 'flowchart LR\n  A --> B' } },
          { type: 'callout', attrs: { tone: 'info' }, content: [{ type: 'paragraph' }] }
        )
      );
      await view.settle();
      expect(view.element.querySelector('[data-testid="mermaid-edit"]')).not.toBeNull();
      expect(view.element.querySelector('[data-testid="callout-tone"]')).not.toBeNull();

      view.host.editable.set(false);
      await view.settle();
      expect(view.element.querySelector('[data-testid="mermaid-edit"]')).toBeNull();
      expect(view.element.querySelector('[data-testid="callout-tone"]')).toBeNull();
      view.editor.destroy();
    } finally {
      mermaidLoader.load = original;
    }
  });

  it('forgets the images when the page opens another document (ImageCache.attach)', async () => {
    const view = setup(doc({ type: 'image', attrs: { fileId: FILE, alt: null } }));
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: signedUrl(FILE) } });
    await view.settle();
    view.host.images.attach('d2');
    const again = view.host.images.url(FILE);
    await view.settle();
    view.http.expectOne(SIGN).flush({ urls: { [FILE]: signedUrl(FILE, 15, 'other') } });
    expect(await again).toBe(signedUrl(FILE, 15, 'other'));
    view.editor.destroy();
  });
});
