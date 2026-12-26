import type { PublicNodeJson } from '@/api/sharing';
import { renderDiagrams, type DiagramRenderer } from './public-mermaid';
import {
  EMBED_NOT_PUBLIC_TEXT,
  PUBLIC_LINK_REL,
  PublicRenderer,
  blockKeys,
  headingSlug,
} from './public-render';

const TOKEN = 'tok_ABC-123';
const FILE = '0f8fad5b-d9cb-469f-a165-70867728950e';
const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';

const text = (t: string, marks?: PublicNodeJson['marks']): PublicNodeJson => ({
  type: 'text',
  text: t,
  ...(marks ? { marks } : {}),
});
const paragraph = (...content: PublicNodeJson[]): PublicNodeJson => ({
  type: 'paragraph',
  attrs: { id: crypto.randomUUID() },
  content,
});
const link = (label: string, href: string) => text(label, [{ type: 'link', attrs: { href } }]);
const image = (fileId: string): PublicNodeJson => ({
  type: 'image',
  attrs: { id: crypto.randomUUID(), fileId, alt: 'A chart' },
});

function renderer(lastVisit?: string, underReview = false) {
  return new PublicRenderer(document, {
    token: TOKEN,
    lastVisit: lastVisit ? Date.parse(lastVisit) : null,
    section: (id) =>
      id === SECTION
        ? {
            sectionId: SECTION,
            title: 'Pricing',
            lastChangedAt: '2026-11-05T10:00:00Z',
            checkedAt: '2026-11-06T10:00:00Z',
            underReview,
          }
        : undefined,
  });
}

const marker = (section: HTMLElement) =>
  section.querySelector<HTMLElement>('[data-testid="public-live"]')!;

describe('PublicRenderer', () => {
  it('renders blocks with the schema, and links that carry no referrer', () => {
    const el = renderer().render(
      paragraph(
        text('See '),
        link('the site', 'https://example.com/a'),
        text(', '),
        link('mail', 'mailto:a@example.com'),
        text(' and '),
        link('pricing', '#pricing')
      )
    )!;
    expect(el.tagName).toBe('P');
    const [web, mail, fragment] = Array.from(el.querySelectorAll('a'));
    expect(web.getAttribute('href')).toBe('https://example.com/a');
    expect(web.getAttribute('rel')).toBe(PUBLIC_LINK_REL);
    expect(web.getAttribute('target')).toBe('_blank');
    expect(web.getAttribute('referrerpolicy')).toBe('no-referrer');
    expect(mail.getAttribute('rel')).toBe(PUBLIC_LINK_REL);
    // A same-page link stays on the page.
    expect(fragment.getAttribute('target')).toBeNull();
    expect(fragment.getAttribute('rel')).toBeNull();
  });

  it('turns any link a public page may not keep into its text', () => {
    const el = renderer().render(
      paragraph(
        link('app', 'arxtic-document:0f8fad5b-d9cb-469f-a165-70867728950e'),
        text(' '),
        link('x', 'javascript:alert(1)')
      )
    )!;
    expect(el.querySelectorAll('a')).toHaveLength(0);
    expect(el.textContent).toBe('app x');
  });

  it("loads an image only from the page's own route", () => {
    const own = renderer().render(image(`/api/public/${TOKEN}/files/${FILE}`))!;
    expect(own.getAttribute('src')).toBe(`/api/public/${TOKEN}/files/${FILE}`);
    expect(own.getAttribute('referrerpolicy')).toBe('no-referrer');
    expect(own.getAttribute('loading')).toBe('lazy');
    expect(own.hasAttribute('data-file-id')).toBe(false);

    for (const elsewhere of [
      `https://tracker.example/${FILE}.png`,
      `//tracker.example/api/public/${TOKEN}/files/${FILE}`,
      `/api/public/other-token/files/${FILE}`,
      `/api/workspaces/acme/files/${FILE}`,
      `/api/public/${TOKEN}/files/${FILE}?x=1`,
      FILE,
    ]) {
      expect(renderer().render(image(elsewhere)), elsewhere).toBeNull();
    }
  });

  it('says so where an image cannot be loaded', () => {
    const block = document.createElement('div');
    const own = renderer().render(image(`/api/public/${TOKEN}/files/${FILE}`))!;
    block.append(own);
    own.dispatchEvent(new Event('error'));
    expect(block.querySelector('img')).toBeNull();
    expect(block.textContent).toContain("This image can't be shown right now.");
  });

  it('keeps task boxes from being ticked, wraps tables, and anchors headings', () => {
    const tasks = renderer().render({
      type: 'taskList',
      attrs: { id: crypto.randomUUID() },
      content: [
        {
          type: 'taskItem',
          attrs: { id: crypto.randomUUID(), checked: true },
          content: [paragraph(text('done'))],
        },
      ],
    })!;
    const box = tasks.querySelector('input')!;
    expect(box.disabled).toBe(true);
    expect(box.tabIndex).toBe(-1);
    expect(box.getAttribute('aria-label')).toBe('done');

    const table = renderer().render({
      type: 'table',
      attrs: { id: crypto.randomUUID() },
      content: [
        {
          type: 'tableRow',
          attrs: { id: crypto.randomUUID() },
          content: [
            {
              type: 'tableCell',
              attrs: { id: crypto.randomUUID() },
              content: [paragraph(text('1'))],
            },
          ],
        },
      ],
    })!;
    expect(table.className).toBe('tableWrapper');
    expect(table.firstElementChild!.tagName).toBe('TABLE');

    const heading = renderer().render({
      type: 'heading',
      attrs: { id: crypto.randomUUID(), level: 2 },
      content: [text('How we compare!')],
    })!;
    expect(heading.dataset['anchor']).toBe('how-we-compare');
    // No id: nothing on the page can be clobbered by a heading's text.
    expect(heading.id).toBe('');
  });

  it('says what a reader should know about a live section, and its title only once', () => {
    const section = (...content: PublicNodeJson[]): PublicNodeJson => ({
      type: 'liveSection',
      attrs: { sectionId: SECTION },
      content,
    });
    const heading: PublicNodeJson = {
      type: 'heading',
      attrs: { id: crypto.randomUUID(), level: 2 },
      content: [text('Pricing')],
    };

    const plain = marker(renderer().render(section(paragraph(text('$15'))))!);
    expect(plain.textContent).toBe('LivePricing');
    expect([...plain.querySelectorAll('time')].map((t) => [t.dataset['what'], t.dateTime])).toEqual(
      [
        ['checked', '2026-11-06T10:00:00Z'],
        ['updated', '2026-11-05T10:00:00Z'],
      ]
    );
    expect(marker(renderer().render(section(heading))!).textContent).toBe('Live');

    const since = marker(renderer('2026-11-04T10:00:00Z', true).render(section(heading))!);
    expect(since.textContent).toBe('LiveUnder reviewChanged since your last visit');
    expect(marker(renderer('2026-11-05T11:00:00Z').render(section(heading))!).textContent).toBe(
      'Live'
    );
  });

  it('marks a live section, and leaves a diagram for later', () => {
    const section = renderer().render({
      type: 'liveSection',
      attrs: { sectionId: SECTION },
      content: [
        paragraph(text('Starter: $15')),
        { type: 'mermaid', attrs: { source: 'graph TD; A-->B' } },
      ],
    })!;
    expect(section.tagName).toBe('SECTION');
    expect(marker(section).textContent).toBe('LivePricing');
    const figure = section.querySelector<HTMLElement>('figure.public-mermaid')!;
    expect(figure.dataset['source']).toBe('graph TD; A-->B');
    expect(figure.dataset['rendered']).toBe('pending');
    expect(section.querySelector('pre[data-mermaid]')).toBeNull();
  });

  it('draws a whiteboard as SVG without its scene, its text as text', () => {
    const scene = JSON.stringify({
      v: 1,
      h: 400,
      items: [
        { id: 'a1', k: 'arrow', c: 'red', s: 2, p: [10, 10, 200, 200] },
        { id: 'a2', k: 'text', c: 'ink', z: 1, x: 300, y: 40, t: '<script>alert(1)</script>' },
      ],
    });
    const figure = renderer().render({
      type: 'whiteboard',
      attrs: { id: crypto.randomUUID(), scene },
    })!;
    expect(figure.tagName).toBe('FIGURE');
    expect(figure.dataset['testid']).toBe('public-whiteboard');
    expect(figure.hasAttribute('data-whiteboard')).toBe(false);
    const svg = figure.querySelector('svg')!;
    expect(svg.namespaceURI).toBe('http://www.w3.org/2000/svg');
    expect(svg.getAttribute('role')).toBe('img');
    expect(svg.querySelector('[data-item="a1"] polygon')).not.toBeNull();
    expect(svg.querySelector('script')).toBeNull();
    expect(svg.querySelector('text')!.textContent).toBe('<script>alert(1)</script>');
  });

  it('fills an embedded section from the page’s embeds, or says it isn’t public (C42.5)', () => {
    const SHOWN = '1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d';
    const HIDDEN = '2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e';
    const embeds = {
      [SHOWN]: {
        title: 'Plans',
        content: [
          paragraph(
            text('Starter is $15.'),
            text(' '),
            link('app', 'arxtic-document:0f8fad5b-d9cb-469f-a165-70867728950e')
          ),
          image(`/api/public/${encodeURIComponent(TOKEN)}/files/${FILE}`),
          image(`/api/public/other/files/${FILE}`),
          { type: 'sectionEmbed', attrs: { sectionId: SHOWN } },
          {
            type: 'liveSection',
            attrs: { sectionId: SECTION },
            content: [paragraph(text('Nested'))],
          },
        ],
      },
      [HIDDEN]: { unavailable: true as const },
    };
    const r = new PublicRenderer(document, {
      token: TOKEN,
      section: () => undefined,
      embed: (id) => embeds[id as keyof typeof embeds],
    });

    const shown = r.render({
      type: 'sectionEmbed',
      attrs: { id: crypto.randomUUID(), sectionId: SHOWN },
    })!;
    expect(shown.getAttribute('data-testid')).toBe('public-embed');
    expect(shown.querySelector('.public-live')!.textContent).toContain('Plans');
    expect(shown.textContent).toContain('Starter is $15.');
    expect(shown.querySelectorAll('a')).toHaveLength(0);
    expect(Array.from(shown.querySelectorAll('img')).map((i) => i.getAttribute('src'))).toEqual([
      `/api/public/${encodeURIComponent(TOKEN)}/files/${FILE}`,
    ]);
    expect(shown.textContent).not.toContain('Nested');
    expect(shown.querySelector('[data-section-embed] [data-section-embed]')).toBeNull();

    for (const id of [HIDDEN, '3c4d5e6f-7a8b-4c9d-8e0f-2a3b4c5d6e7f']) {
      const hidden = r.render({
        type: 'sectionEmbed',
        attrs: { id: crypto.randomUUID(), sectionId: id },
      })!;
      expect(hidden.querySelector('[data-testid="public-embed-missing"]')!.textContent).toBe(
        EMBED_NOT_PUBLIC_TEXT
      );
      expect(hidden.querySelector('.public-live')).toBeNull();
    }
  });

  it('leaves out a block the schema refuses', () => {
    expect(renderer().render({ type: 'script', content: [text('x')] })).toBeNull();
    expect(
      renderer().render({ type: 'paragraph', content: [{ type: 'heading', content: [] }] })
    ).toBeNull();
  });

  it('keys blocks by ID, then by place', () => {
    expect(
      blockKeys([
        { type: 'paragraph', attrs: { id: 'a' } },
        { type: 'liveSection', attrs: { sectionId: 's' } },
        { type: 'mermaid' },
        { type: 'paragraph', attrs: { id: 'a' } },
      ])
    ).toEqual(['id:a', 'id:s', 'at:2', 'id:a#1']);
    expect(headingSlug('  Prices & plans 2026 ')).toBe('prices-plans-2026');
  });
});

describe('renderDiagrams', () => {
  function figure(source: string): HTMLElement {
    const root = document.createElement('div');
    const el = document.createElement('figure');
    el.className = 'public-mermaid';
    el.dataset['source'] = source;
    el.dataset['rendered'] = 'pending';
    root.append(el);
    return root;
  }

  it('draws each pending figure with nodes, never markup', async () => {
    const root = figure('graph TD; A-->B');
    const svg = document.createDocumentFragment();
    svg.append(document.createElementNS('http://www.w3.org/2000/svg', 'svg'));
    const render = vi.fn<DiagramRenderer['render']>().mockResolvedValue(svg);
    await renderDiagrams(root, async () => ({ render }));
    expect(render).toHaveBeenCalledWith(
      expect.stringMatching(/^arx-public-mermaid-/),
      'graph TD; A-->B'
    );
    expect(root.querySelector('figure')!.dataset['rendered']).toBe('true');
    expect(root.querySelector('svg')).not.toBeNull();
  });

  it('shows the source as text when a diagram can not be drawn', async () => {
    const root = figure('<img src=x onerror=alert(1)>');
    await renderDiagrams(root, async () => ({
      render: () => Promise.reject(new Error('Parse error')),
    }));
    const el = root.querySelector('figure')!;
    expect(el.dataset['rendered']).toBe('error');
    expect(el.querySelector('img')).toBeNull();
    expect(el.querySelector('pre')!.textContent).toBe('<img src=x onerror=alert(1)>');
  });
});
