import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { TextSelection } from '@tiptap/pm/state';
import {
  caretTarget,
  embedPosition,
  insertEmbed,
  pickEmbed,
  registerEmbedPicker,
} from './embeds.store';
import { SECTION, cleanupEmbeds, doc, embed, paragraph, setupEmbeds } from './testing';

const LIVE = '6a6a6a6a-1111-4222-8333-444455556666';

describe('embeds in the editor', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).match(() => true);
    cleanupEmbeds();
  });

  const at = (view: ReturnType<typeof setupEmbeds>, pos: number) =>
    view.editor.view.dispatch(
      view.editor.state.tr.setSelection(TextSelection.create(view.editor.state.doc, pos))
    );
  const types = (view: ReturnType<typeof setupEmbeds>) =>
    view.editor.getJSON().content!.map((n) => n.type);

  it('puts an embed after the caret’s block, in place of an empty paragraph, and after a section the caret is in', () => {
    const view = setupEmbeds(
      doc(
        paragraph('p1', 'One'),
        paragraph('p2', ''),
        {
          type: 'liveSection',
          attrs: { sectionId: LIVE },
          content: [paragraph('p3', 'In the section')],
        },
        paragraph('p4', 'Last')
      )
    );
    at(view, 2);
    expect(caretTarget(view.editor)).toEqual({ anchorId: 'p1', replace: false });
    expect(insertEmbed(view.editor, SECTION, caretTarget(view.editor))).toBe(true);
    expect(types(view)).toEqual([
      'paragraph',
      'sectionEmbed',
      'paragraph',
      'liveSection',
      'paragraph',
    ]);

    expect(insertEmbed(view.editor, SECTION, { anchorId: 'p2', replace: true })).toBe(true);
    expect(types(view)).toEqual([
      'paragraph',
      'sectionEmbed',
      'sectionEmbed',
      'liveSection',
      'paragraph',
    ]);

    // Inside a section: after the section, never inside it.
    let inside = 0;
    view.editor.state.doc.descendants((node, pos) => {
      if (node.attrs['id'] === 'p3') inside = pos + 1;
    });
    at(view, inside);
    expect(caretTarget(view.editor)).toEqual({
      anchorId: null,
      replace: false,
      anchorSectionId: LIVE,
    });
    insertEmbed(view.editor, SECTION, caretTarget(view.editor));
    expect(types(view)).toEqual([
      'paragraph',
      'sectionEmbed',
      'sectionEmbed',
      'liveSection',
      'sectionEmbed',
      'paragraph',
    ]);
    expect(view.editor.getJSON().content![3]!.content!.map((n) => n.type)).toEqual(['paragraph']);
  });

  it('falls back to the end when the block is gone, and refuses a section ID that isn’t one', () => {
    const view = setupEmbeds(doc(paragraph('p1', 'One')));
    expect(insertEmbed(view.editor, SECTION, { anchorId: 'gone', replace: false })).toBe(true);
    expect(types(view)).toEqual(['paragraph', 'sectionEmbed']);
    expect(embedPosition(view.editor.state.doc, SECTION)).toBe(
      view.editor.state.doc.child(0).nodeSize
    );
    expect(insertEmbed(view.editor, 'not-an-id', { anchorId: null, replace: false })).toBe(false);
  });

  it('reaches the page’s picker from the slash menu through the editor, only while it is registered', () => {
    const view = setupEmbeds(doc(paragraph('p1', 'One'), embed()));
    view.http.match(() => true);
    expect(pickEmbed(view.editor, 'embed')).toBe(false);
    const unregister = registerEmbedPicker(view.editor, (e, kind) => view.store.pick(e, kind));
    at(view, 2);
    expect(pickEmbed(view.editor, 'embed')).toBe(true);
    expect(view.store.picker()?.target).toEqual({ anchorId: 'p1', replace: false });
    unregister();
    expect(pickEmbed(view.editor, 'embed')).toBe(false);
  });

  it('opens no picker for a reader', () => {
    const view = setupEmbeds(doc(paragraph('p1', 'One')), { editable: false });
    expect(view.store.pick(view.editor, 'embed')).toBe(false);
    expect(view.store.picker()).toBeNull();
  });
});
