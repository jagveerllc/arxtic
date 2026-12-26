import type { Editor } from '@tiptap/core';
import { TextSelection } from '@tiptap/pm/state';
import { positionOf, testEditor } from '../testing';
import { EMOJI_ITEMS, filterEmoji } from './emoji';
import { FindReplace, MAX_MATCHES, findMatches, findState } from './find-replace';
import { PlainTyping, ReadOnlyGuard } from './guards';
import { IMAGE_TYPES, ImageUpload, imageFiles, uploadImagesAt } from './image-upload';
import { matchItems } from './mention';
import { SLASH_ITEMS, filterSlashItems } from './slash-command';
import { SuggestionMenu } from '../menus/suggestion-menu';

const SUGGESTION = '11111111-2222-4333-8444-555555555555';

/** A paragraph whose middle word is a pending insertion. */
const suggested = {
  type: 'doc',
  content: [
    {
      type: 'paragraph',
      content: [
        { type: 'text', text: 'Price is ' },
        {
          type: 'text',
          text: 'fifteen',
          marks: [{ type: 'suggestionInsert', attrs: { suggestionId: SUGGESTION } }],
        },
        { type: 'text', text: ' dollars' },
      ],
    },
  ],
};

function marksAt(editor: Editor, text: string): string[] {
  const pos = positionOf(editor, text);
  return editor.state.doc
    .resolve(pos + 1)
    .marks()
    .map((m) => m.type.name);
}

describe('PlainTyping', () => {
  it('keeps typed text out of a pending suggestion', () => {
    const editor = testEditor(suggested, { extensions: [PlainTyping] });
    editor.commands.setTextSelection(positionOf(editor, 'fifteen') + 3);
    editor.commands.insertContent('XYZ');
    expect(editor.state.doc.textContent).toBe('Price is fifXYZteen dollars');
    expect(marksAt(editor, 'XYZ')).not.toContain('suggestionInsert');
    expect(marksAt(editor, 'fif')).toContain('suggestionInsert');
    editor.destroy();
  });

  it('leaves the suggestion marks of pasted and dropped content to the paste rule', () => {
    const editor = testEditor(suggested, { extensions: [PlainTyping] });
    const pos = positionOf(editor, 'fifteen') + 3;
    const mark = editor.schema.marks['suggestionInsert']!.create({ suggestionId: SUGGESTION });
    editor.view.dispatch(
      editor.state.tr
        .insertText('ABC', pos)
        .addMark(pos, pos + 3, mark)
        .setMeta('uiEvent', 'drop')
    );
    expect(marksAt(editor, 'ABC')).toContain('suggestionInsert');
    editor.destroy();
  });
});

describe('ReadOnlyGuard', () => {
  it("drops a read-only editor's own changes", () => {
    const editor = testEditor('Hello', { extensions: [ReadOnlyGuard], editable: false });
    editor.view.dispatch(editor.state.tr.insertText('X', 1));
    expect(editor.state.doc.textContent).toBe('Hello');
    // Selection changes still go through.
    editor.view.dispatch(editor.state.tr.setSelection(TextSelection.create(editor.state.doc, 3)));
    expect(editor.state.selection.from).toBe(3);
    editor.destroy();
  });

  it('lets an editable editor change its document', () => {
    const editor = testEditor('Hello', { extensions: [ReadOnlyGuard] });
    editor.view.dispatch(editor.state.tr.insertText('X', 1));
    expect(editor.state.doc.textContent).toBe('XHello');
    editor.destroy();
  });
});

describe('FindReplace', () => {
  it('finds plain-text matches in every block, ignoring case unless asked', () => {
    const editor = testEditor(
      'Price is $15.\n\n- the price (15)\n\n| a | b |\n| --- | --- |\n| PRICE | x |'
    );
    expect(findMatches(editor.state.doc, 'price', false)).toHaveLength(3);
    expect(findMatches(editor.state.doc, 'price', true)).toHaveLength(1);
    // Regex characters are literal.
    expect(findMatches(editor.state.doc, '(15)', false)).toHaveLength(1);
    expect(findMatches(editor.state.doc, '', false)).toEqual([]);
    editor.destroy();
  });

  it('steps through the matches, selecting each, and wraps around', () => {
    const editor = testEditor('one two one two one', { extensions: [FindReplace] });
    editor.commands.setTextSelection(1);
    editor.commands.setFindQuery('one');
    expect(findState(editor.state)).toMatchObject({ index: 0 });
    expect(findState(editor.state)!.matches).toHaveLength(3);
    editor.commands.findNext();
    editor.commands.findNext();
    expect(findState(editor.state)!.index).toBe(2);
    editor.commands.findNext();
    expect(findState(editor.state)!.index).toBe(0);
    editor.commands.findPrevious();
    expect(findState(editor.state)!.index).toBe(2);
    const { from, to } = editor.state.selection;
    expect(editor.state.doc.textBetween(from, to)).toBe('one');
    editor.destroy();
  });

  it('replaces one match or all of them, and follows edits', () => {
    const editor = testEditor('cat dog cat dog cat', { extensions: [FindReplace] });
    editor.commands.setTextSelection(1);
    editor.commands.setFindQuery('cat');
    editor.commands.replaceMatch('cow');
    expect(editor.state.doc.textContent).toBe('cow dog cat dog cat');
    expect(findState(editor.state)!.matches).toHaveLength(2);
    editor.commands.replaceAllMatches('emu');
    expect(editor.state.doc.textContent).toBe('cow dog emu dog emu');
    expect(findState(editor.state)!.matches).toHaveLength(0);
    editor.commands.clearFind();
    expect(findState(editor.state)!.query).toBe('');
    editor.destroy();
  });

  it("doesn't replace in a read-only editor", () => {
    const editor = testEditor('cat', { extensions: [FindReplace], editable: false });
    editor.commands.setFindQuery('cat');
    expect(editor.commands.replaceAllMatches('dog')).toBe(false);
    expect(editor.state.doc.textContent).toBe('cat');
    editor.destroy();
  });

  it('in the accepted view, never finds what pending suggestions insert', () => {
    const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
    const insert = [{ type: 'suggestionInsert', attrs: { suggestionId: SUGGESTION } }];
    const editor = testEditor(
      {
        type: 'doc',
        content: [
          {
            type: 'paragraph',
            attrs: { id: id(1) },
            content: [
              { type: 'text', text: 'Price: ' },
              {
                type: 'text',
                text: '$12',
                marks: [{ type: 'suggestionDelete', attrs: { suggestionId: SUGGESTION } }],
              },
              { type: 'text', text: 'SECRET-$15', marks: insert },
              { type: 'text', text: ' monthly' },
            ],
          },
          {
            type: 'paragraph',
            attrs: { id: id(2), suggestion: { id: SUGGESTION, op: 'insert' } },
            content: [{ type: 'text', text: 'SECRET block' }],
          },
          {
            type: 'paragraph',
            attrs: { id: id(3) },
            content: [
              { type: 'text', text: 'Ask ' },
              {
                type: 'mention',
                attrs: {
                  kind: 'user',
                  id: id(9),
                  label: 'SECRET',
                  suggestion: { id: SUGGESTION, op: 'insert' },
                },
              },
              { type: 'text', text: 'us' },
            ],
          },
        ],
      },
      { extensions: [FindReplace.configure({ acceptedView: () => true })] }
    );
    const doc = editor.state.doc;

    expect(findMatches(doc, 'SECRET', false)).toHaveLength(2);
    expect(findMatches(doc, 'SECRET', false, true)).toEqual([]);
    // What the reader sees is still found, at its real position; a match never spans the hidden text.
    const [price] = findMatches(doc, '$12', false, true);
    expect(doc.textBetween(price!.from, price!.to)).toBe('$12');
    expect(findMatches(doc, '$12 monthly', false, true)).toEqual([]);
    const [monthly] = findMatches(doc, 'monthly', false, true);
    expect(doc.textBetween(monthly!.from, monthly!.to)).toBe('monthly');
    const [us] = findMatches(doc, 'us', false, true);
    expect(doc.textBetween(us!.from, us!.to)).toBe('us');
    // The extension's option drives the find bar's commands.
    editor.commands.setFindQuery('secret');
    expect(findState(editor.state)!.matches).toEqual([]);
    editor.commands.setFindQuery('price');
    expect(findState(editor.state)!.matches).toHaveLength(1);
    editor.destroy();
  });

  it('stops counting at the cap', () => {
    const editor = testEditor('a'.repeat(MAX_MATCHES + 50));
    expect(findMatches(editor.state.doc, 'a', false)).toHaveLength(MAX_MATCHES);
    editor.destroy();
  });
});

describe('ImageUpload', () => {
  const png = (name = 'shot.png', type = 'image/png') =>
    new File([new Uint8Array([137, 80, 78, 71])], name, { type });

  it('takes only the image types the files API accepts', () => {
    const files = [
      png(),
      png('a.svg', 'image/svg+xml'),
      png('b.pdf', 'application/pdf'),
      png('c.webp', 'image/webp'),
    ];
    expect(imageFiles(files).map((f) => f.name)).toEqual(['shot.png', 'c.webp']);
    expect(IMAGE_TYPES).not.toContain('image/svg+xml');
  });

  it('inserts each uploaded image where it was dropped, even after other edits', async () => {
    let finish: (value: { fileId: string; alt: string }) => void = () => undefined;
    const upload = vi.fn(
      () => new Promise<{ fileId: string; alt: string }>((resolve) => (finish = resolve))
    );
    const editor = testEditor('First\n\nSecond', {
      extensions: [ImageUpload.configure({ upload })],
    });
    const at = positionOf(editor, 'Second') - 1;
    const done = uploadImagesAt(editor, upload, [png()], at);
    expect(editor.view.dom.querySelector('.image-upload-placeholder')?.textContent).toContain(
      'shot.png'
    );

    // Someone adds text before the drop point while the upload runs.
    editor.commands.insertContentAt(1, 'Zero ');
    finish({ fileId: '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f', alt: '' });
    await done;

    const types: string[] = [];
    editor.state.doc.forEach((node) => types.push(node.type.name));
    expect(types).toEqual(['paragraph', 'image', 'paragraph']);
    expect(editor.state.doc.child(1).attrs['fileId']).toBe('0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f');
    expect(editor.view.dom.querySelector('.image-upload-placeholder')).toBeNull();
    editor.destroy();
  });

  it('keeps several images in the order they were chosen', async () => {
    const ids = [
      '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d61',
      '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d62',
      '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d63',
    ];
    const upload = vi.fn((file: File) =>
      Promise.resolve({ fileId: ids[Number(file.name[0]) - 1]!, alt: '' })
    );
    const editor = testEditor('Text', { extensions: [ImageUpload.configure({ upload })] });
    const order = (e: typeof editor) => {
      const found: string[] = [];
      e.state.doc.descendants((node) => {
        if (node.type.name === 'image') found.push(node.attrs['fileId'] as string);
      });
      return found;
    };
    await uploadImagesAt(
      editor,
      upload,
      [png('1.png'), png('2.png'), png('3.png')],
      editor.state.doc.content.size - 1
    );
    expect(order(editor)).toEqual(ids);
    editor.destroy();

    // Dropped in the middle of a sentence, which splits the paragraph.
    const middle = testEditor('Hello world', { extensions: [ImageUpload.configure({ upload })] });
    await uploadImagesAt(
      middle,
      upload,
      [png('1.png'), png('2.png'), png('3.png')],
      positionOf(middle, ' world')
    );
    expect(order(middle)).toEqual(ids);
    expect(middle.state.doc.textContent).toBe('Hello world');
    middle.destroy();
  });

  it('removes the placeholder when the upload fails', async () => {
    const upload = vi.fn(() => Promise.reject(new Error('413')));
    const editor = testEditor('Text', { extensions: [ImageUpload.configure({ upload })] });
    await uploadImagesAt(editor, upload, [png()], 1);
    expect(editor.view.dom.querySelector('.image-upload-placeholder')).toBeNull();
    expect(editor.state.doc.textContent).toBe('Text');
    expect(editor.state.doc.childCount).toBe(1);
    editor.destroy();
  });

  it('uploads pasted images instead of pasting them', () => {
    const upload = vi.fn(() =>
      Promise.resolve({ fileId: '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f', alt: '' })
    );
    const editor = testEditor('Text', { extensions: [ImageUpload.configure({ upload })] });
    const event = new Event('paste', { bubbles: true, cancelable: true }) as ClipboardEvent;
    Object.defineProperty(event, 'clipboardData', {
      value: { files: [png()], getData: () => '', types: ['Files'] },
    });
    editor.view.dom.dispatchEvent(event);
    expect(upload).toHaveBeenCalledTimes(1);
    expect(event.defaultPrevented).toBe(true);
    editor.destroy();
  });
});

describe('slash menu items', () => {
  it('finds items by label first, then by keyword', () => {
    expect(filterSlashItems(SLASH_ITEMS, '')).toEqual(SLASH_ITEMS);
    expect(SLASH_ITEMS[0].label).toBe('Live section');
    expect(filterSlashItems(SLASH_ITEMS, 'head').map((i) => i.key)).toEqual([
      'heading-1',
      'heading-2',
      'heading-3',
    ]);
    expect(filterSlashItems(SLASH_ITEMS, 'mermaid').map((i) => i.key)).toEqual(['diagram']);
    expect(filterSlashItems(SLASH_ITEMS, 'draw').map((i) => i.key)).toEqual(['whiteboard']);
    expect(filterSlashItems(SLASH_ITEMS, 'todo').map((i) => i.key)).toEqual(['task-list']);
    expect(filterSlashItems(SLASH_ITEMS, 'zzz')).toEqual([]);
  });

  it('replaces the typed command with the block', () => {
    const editor = testEditor('/cal');
    const range = { from: 1, to: 5 };
    const pickImage = vi.fn();
    const run = (key: string) =>
      SLASH_ITEMS.find((i) => i.key === key)!.run({ editor, range, pickImage });

    run('callout-warning');
    const callout = editor.state.doc.firstChild!;
    expect(callout.type.name).toBe('callout');
    expect(callout.attrs['tone']).toBe('warning');
    expect(editor.state.doc.textContent).toBe('');
    editor.destroy();

    const second = testEditor('/img');
    SLASH_ITEMS.find((i) => i.key === 'image')!.run({
      editor: second,
      range: { from: 1, to: 5 },
      pickImage,
    });
    expect(pickImage).toHaveBeenCalled();
    expect(second.state.doc.textContent).toBe('');
    second.destroy();
  });

  it('inserts tables, diagrams and collapsible sections from the schema', () => {
    for (const [key, type] of [
      ['table', 'table'],
      ['diagram', 'mermaid'],
      ['whiteboard', 'whiteboard'],
      ['details', 'details'],
      ['task-list', 'taskList'],
      ['heading-2', 'heading'],
    ] as const) {
      const editor = testEditor('/x');
      SLASH_ITEMS.find((i) => i.key === key)!.run({
        editor,
        range: { from: 1, to: 3 },
        pickImage: () => undefined,
      });
      const types: string[] = [];
      editor.state.doc.forEach((node) => types.push(node.type.name));
      expect(types, key).toContain(type);
      editor.destroy();
    }
  });
});

describe('mention and emoji items', () => {
  const people = [
    { key: 'a', label: 'Ada Lovelace', hint: '@ada' },
    { key: 'b', label: 'Grace Hopper', hint: '@grace' },
    { key: 'c', label: 'Alan Turing', hint: '@alan' },
  ];

  it('matches every word, prefixes first, up to the limit', () => {
    expect(matchItems(people, 'a', 5).map((p) => p.key)).toEqual(['a', 'c', 'b']);
    expect(matchItems(people, 'grace hop', 5).map((p) => p.key)).toEqual(['b']);
    expect(matchItems(people, '@alan', 5).map((p) => p.key)).toEqual(['c']);
    expect(matchItems(people, '', 2)).toHaveLength(2);
  });

  it('suggests emoji by shortcode', () => {
    expect(filterEmoji('fir')[0]).toMatchObject({ key: 'fire', emoji: '🔥' });
    expect(filterEmoji('zzzz')).toEqual([]);
    expect(new Set(EMOJI_ITEMS.map((e) => e.key)).size).toBe(EMOJI_ITEMS.length);
  });
});

describe('SuggestionMenu', () => {
  const key = (k: string) => ({ event: new KeyboardEvent('keydown', { key: k }) }) as never;

  it('moves through the items with the arrow keys and picks one with Enter or Tab', () => {
    const menu = new SuggestionMenu<{ key: string; label: string }>('Test');
    const command = vi.fn();
    const lifecycle = menu.render();
    lifecycle.onStart!({
      items: [
        { key: 'a', label: 'A' },
        { key: 'b', label: 'B' },
      ],
      command,
      query: '',
      loading: false,
    } as never);
    expect(menu.keyDown(key('ArrowDown'))).toBe(true);
    expect(menu.activeId()).toBe(`${menu.id}-1`);
    expect(menu.keyDown(key('ArrowDown'))).toBe(true);
    expect(menu.active()).toBe(0);
    expect(menu.keyDown(key('ArrowUp'))).toBe(true);
    expect(menu.keyDown(key('Enter'))).toBe(true);
    expect(command).toHaveBeenCalledWith({ key: 'b', label: 'B' });
    expect(menu.keyDown(key('Escape'))).toBe(true);
    expect(menu.open()).toBe(false);
    expect(menu.keyDown(key('Enter'))).toBe(false);
  });

  it('holds Enter while the list is still loading, and lets it through when nothing matches', () => {
    const menu = new SuggestionMenu<{ key: string; label: string }>('Test');
    const lifecycle = menu.render();
    lifecycle.onStart!({ items: [], command: vi.fn(), query: 'sm', loading: true } as never);
    expect(menu.keyDown(key('Enter'))).toBe(true);
    lifecycle.onUpdate!({ items: [], command: vi.fn(), query: 'smx', loading: false } as never);
    expect(menu.keyDown(key('Enter'))).toBe(false);
  });
});

describe('abortable', () => {
  it('resolves with the first value, and an abort unsubscribes (which cancels an HTTP request)', async () => {
    const { Subject } = await import('rxjs');
    const { abortable } = await import('./mention');
    const subject = new Subject<number>();
    const first = abortable(subject);
    subject.next(1);
    expect(await first).toBe(1);

    const controller = new AbortController();
    const pending = abortable(subject, controller.signal);
    expect(subject.observed).toBe(true);
    controller.abort();
    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
    expect(subject.observed).toBe(false);
    await expect(abortable(subject, controller.signal)).rejects.toMatchObject({
      name: 'AbortError',
    });
  });
});
