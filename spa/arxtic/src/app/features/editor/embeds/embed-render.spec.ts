import { EmbedRenderer, copiedBlocks } from './embed-render';

const FILE = '1f2e3d4c-5b6a-4978-8a9b-0c1d2e3f4a5b';

describe('EmbedRenderer', () => {
  const render = (content: unknown) => new EmbedRenderer(document).render(content as never);

  it('renders the blocks a section holds, with links checked, images waiting for a URL and no IDs', () => {
    const { elements, fileIds } = render([
      {
        type: 'heading',
        attrs: { id: 'h1', level: 2 },
        content: [{ type: 'text', text: 'Plans' }],
      },
      {
        type: 'paragraph',
        content: [
          {
            type: 'text',
            text: 'web',
            marks: [{ type: 'link', attrs: { href: 'https://example.com' } }],
          },
          {
            type: 'text',
            text: ' doc',
            marks: [
              {
                type: 'link',
                attrs: { href: 'arxtic-document:9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d' },
              },
            ],
          },
          { type: 'text', text: ' here', marks: [{ type: 'link', attrs: { href: '#plans' } }] },
        ],
      },
      { type: 'image', attrs: { fileId: FILE, alt: '' } },
      { type: 'image', attrs: { fileId: 'not-a-file', alt: '' } },
      {
        type: 'taskList',
        content: [
          {
            type: 'taskItem',
            attrs: { checked: true },
            content: [{ type: 'paragraph', content: [{ type: 'text', text: 'Done' }] }],
          },
        ],
      },
      { type: 'mermaid', attrs: { source: 'flowchart LR\n A-->B' } },
    ]);
    const root = document.createElement('div');
    root.append(...elements);

    expect(root.querySelector('h2')!.textContent).toBe('Plans');
    expect(root.querySelectorAll('a')).toHaveLength(1);
    expect(root.querySelector('a')!.getAttribute('rel')).toBe('noopener noreferrer');
    expect(root.textContent).toContain('web doc here');
    expect(fileIds).toEqual([FILE]);
    const images = root.querySelectorAll('img');
    expect(images).toHaveLength(1);
    expect(images[0]!.hasAttribute('src')).toBe(false);
    expect(images[0]!.dataset['embedFileId']).toBe(FILE);
    expect(root.querySelector<HTMLInputElement>('input')!.disabled).toBe(true);
    expect(root.querySelector('figure.public-mermaid')!.getAttribute('data-source')).toContain(
      'A-->B'
    );
    expect(root.querySelector('[id], [data-id], [data-file-id]')).toBeNull();
  });

  it('leaves out what a section can’t hold, and what the schema refuses', () => {
    const { elements } = render([
      {
        type: 'liveSection',
        attrs: { sectionId: '4d1a2f3e-5b6c-4d7e-8f9a-0b1c2d3e4f5a' },
        content: [{ type: 'paragraph' }],
      },
      { type: 'sectionEmbed', attrs: { sectionId: '4d1a2f3e-5b6c-4d7e-8f9a-0b1c2d3e4f5a' } },
      { type: 'doc', content: [] },
      { type: 'nope' },
      { type: 'paragraph', content: [{ type: 'text', text: 'Kept' }] },
    ]);
    expect(elements).toHaveLength(1);
    expect(elements[0]!.textContent).toBe('Kept');
    expect(render(null).elements).toEqual([]);
  });

  it('copies blocks without their IDs, and only valid ones', () => {
    expect(
      copiedBlocks([
        { type: 'paragraph', attrs: { id: 'a1' }, content: [{ type: 'text', text: 'One' }] },
        {
          type: 'bulletList',
          attrs: { id: 'l1' },
          content: [
            {
              type: 'listItem',
              attrs: { id: 'i1' },
              content: [{ type: 'paragraph', content: [{ type: 'text', text: 'Two' }] }],
            },
          ],
        },
        { type: 'sectionEmbed', attrs: { sectionId: '4d1a2f3e-5b6c-4d7e-8f9a-0b1c2d3e4f5a' } },
        { type: 'paragraph', content: [{ type: 'image' }] },
      ])
    ).toEqual([
      { type: 'paragraph', attrs: {}, content: [{ type: 'text', text: 'One' }] },
      {
        type: 'bulletList',
        attrs: {},
        content: [
          {
            type: 'listItem',
            attrs: {},
            content: [{ type: 'paragraph', content: [{ type: 'text', text: 'Two' }] }],
          },
        ],
      },
    ]);
  });
});
