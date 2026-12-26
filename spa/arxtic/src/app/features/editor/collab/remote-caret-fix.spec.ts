import { Editor } from '@tiptap/core';
import { Collaboration } from '@tiptap/extension-collaboration';
import { NodeSelection, Plugin, PluginKey } from '@tiptap/pm/state';
import * as Y from 'yjs';
import {
  applyBlockPatch,
  arxticExtensions,
  blockHash,
  getArxticSchema,
  markdownToDoc,
  writeNodeToYDoc,
  writeTransactionToYDoc,
  yDocToNode,
} from '@arxtic/doc-core';
import { EditorState } from '@tiptap/pm/state';
import { stubLayout } from '../testing';
import { RemoteCaretFix } from './remote-caret-fix';

const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';

/** Two people editing one document: two Y.Docs that exchange every update, as through the collab service. */
function twoEditors(markdown: string, fix: boolean) {
  stubLayout();
  const server = new Y.Doc();
  writeNodeToYDoc(server, getArxticSchema().nodeFromJSON(markdownToDoc(markdown)));
  const docs = [new Y.Doc(), new Y.Doc()];
  const all = [server, ...docs];
  for (const doc of all) {
    Y.applyUpdate(doc, Y.encodeStateAsUpdate(server));
    doc.on('update', (update: Uint8Array, origin: unknown) => {
      if (origin === 'remote') return;
      for (const other of all) if (other !== doc) Y.applyUpdate(other, update, 'remote');
    });
  }
  const editors = docs.map((document) => {
    const element = window.document.createElement('div');
    window.document.body.append(element);
    return new Editor({
      element,
      extensions: [
        ...arxticExtensions(),
        Collaboration.configure({ document }),
        ...(fix ? [RemoteCaretFix.configure({ document })] : []),
      ],
    });
  });
  const [a, b] = editors as [Editor, Editor];
  return { a, b, server, destroy: () => editors.forEach((e) => e.destroy()) };
}

/** The first paragraph's start, end and the editor's caret as an offset in it. */
function paragraph(editor: Editor) {
  let start = -1;
  let size = 0;
  editor.state.doc.descendants((node, pos) => {
    if (start === -1 && node.type.name === 'paragraph') {
      start = pos + 1;
      size = node.content.size;
    }
    return start === -1;
  });
  return { start, end: start + size, size, caret: editor.state.selection.head - start };
}

/** Puts the caret `fromEnd` characters before the end of the first paragraph. */
function caretAtEnd(editor: Editor, fromEnd = 0): void {
  editor.commands.setTextSelection(paragraph(editor).end - fromEnd);
}

/** A server-side patch through doc-core, as the collab service applies one (C7). */
function serverPatch(
  server: Y.Doc,
  mode: 'direct' | 'suggest',
  edit: (markdown: string) => string
) {
  const state = EditorState.create({ schema: getArxticSchema(), doc: yDocToNode(server) });
  const section = state.doc.firstChild!;
  const block = section.firstChild!;
  const blockId = block.attrs['id'] as string;
  const { tr, conflicts } = applyBlockPatch(state, {
    sectionId: SECTION,
    suggestionId: crypto.randomUUID(),
    mode,
    edits: [
      {
        op: 'replace',
        block: blockId,
        markdown: edit(block.textContent),
        baseHash: blockHash(block),
      },
    ],
  });
  expect(conflicts).toEqual([]);
  // One Yjs transaction, which reaches both people.
  server.transact(() => writeTransactionToYDoc(server, tr), 'server');
}

describe('RemoteCaretFix', () => {
  it('keeps the caret on its text when someone types earlier in the paragraph', () => {
    const { a, b, destroy } = twoEditors('Hello world.', true);
    caretAtEnd(a);
    expect(paragraph(a)).toMatchObject({ caret: 12, size: 12 });

    b.commands.insertContentAt(paragraph(b).start, 'XYZ ');
    expect(paragraph(a)).toMatchObject({ caret: 16, size: 16 });

    caretAtEnd(a, 6);
    b.commands.insertContentAt(paragraph(b).start, 'QQ ');
    expect(paragraph(a)).toMatchObject({ caret: 13, size: 19 });
    destroy();
  });

  it('keeps working after other plugins join the editor (the menus register theirs later)', () => {
    const { a, b, destroy } = twoEditors('Hello world.', true);
    // ProseMirror re-creates every plugin view when the plugin set changes.
    a.registerPlugin(new Plugin({ key: new PluginKey('late') }));
    a.unregisterPlugin('late');
    caretAtEnd(a);
    b.commands.insertContentAt(paragraph(b).start, 'XYZ ');
    expect(paragraph(a)).toMatchObject({ caret: 16, size: 16 });
    destroy();
  });

  it('keeps the caret on its text through server patches (direct and suggested)', () => {
    const markdown = `<!-- live:${SECTION} -->\n\nHello world.\n\n<!-- /live -->`;
    const { a, server, destroy } = twoEditors(markdown, true);
    caretAtEnd(a);
    expect(paragraph(a).caret).toBe(12);

    serverPatch(server, 'direct', (text) => `AAAA ${text}`);
    expect(paragraph(a)).toMatchObject({ caret: 17, size: 17 });

    // "world" becomes "there" as a suggestion: the deleted word stays (marked), the new one is inserted before the
    // caret, which still follows the full stop.
    serverPatch(server, 'suggest', (text) => text.replace('world', 'there'));
    const after = paragraph(a);
    expect(after.caret).toBe(after.size);
    expect(after.size).toBe(22);
    destroy();
  });

  it('leaves a node selection alone', () => {
    const { a, b, destroy } = twoEditors(
      'Before\n\n```mermaid\nflowchart LR\n  A --> B\n```\n\nAfter',
      true
    );
    let mermaidPos = -1;
    a.state.doc.descendants((node, pos) => {
      if (node.type.name === 'mermaid') mermaidPos = pos;
    });
    a.commands.setNodeSelection(mermaidPos);

    b.commands.insertContentAt(paragraph(b).start, 'Just ');
    expect(a.state.selection).toBeInstanceOf(NodeSelection);
    expect((a.state.selection as NodeSelection).node.type.name).toBe('mermaid');
    destroy();
  });

  it("defers to y-tiptap when the caret's text was deleted", () => {
    const { a, b, destroy } = twoEditors('One two three.\n\nNext paragraph.', true);
    caretAtEnd(a);
    const { start, end } = paragraph(b);
    b.commands.deleteRange({ from: start, to: end });
    // No error, and a valid caret somewhere in the document.
    const head = a.state.selection.head;
    expect(head).toBeGreaterThanOrEqual(0);
    expect(head).toBeLessThanOrEqual(a.state.doc.content.size);
    destroy();
  });

  it('upstream: y-tiptap still moves the caret back without the fix (remove the fix once this fails)', () => {
    const { a, b, destroy } = twoEditors('Hello world.', false);
    caretAtEnd(a);
    b.commands.insertContentAt(paragraph(b).start, 'XYZ ');
    // The bug: the caret keeps its offset (12) while the text grows to 16.
    expect(paragraph(a)).toMatchObject({ caret: 12, size: 16 });
    destroy();
  });
});
