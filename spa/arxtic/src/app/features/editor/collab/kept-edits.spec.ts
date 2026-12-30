import { signal } from '@angular/core';
import type { DeviceDrafts } from '@jagveerllc/platform/auth';
import * as Y from 'yjs';
import { KEEP_AFTER_MS, KeptEdits } from './kept-edits';

/** The device's storage, shared by the tabs. */
function device(full = false) {
  const values = new Map<string, unknown>();
  return {
    values,
    drafts: {
      read: (name: string) =>
        values.has(name) ? { value: values.get(name), savedAt: new Date() } : null,
      write: (name: string, value: unknown) => void (full || values.set(name, value)),
      remove: (name: string) => void values.delete(name),
    } as unknown as DeviceDrafts,
  };
}

/** A tab that starts from the server's copy; `type` edits it there and tells its {@link KeptEdits}. */
function tab(drafts: DeviceDrafts, server: Y.Doc, signingOut = signal(false)) {
  const doc = new Y.Doc();
  Y.applyUpdate(doc, Y.encodeStateAsUpdate(server));
  const kept = new KeptEdits(drafts, 'd1', signingOut);
  doc.on('update', (update: Uint8Array) => kept.add(update));
  const text = doc.getText('t');
  return { doc, kept, text: () => text.toString(), type: (words: string) => text.insert(0, words) };
}

function document(text: string): Y.Doc {
  const doc = new Y.Doc();
  doc.getText('t').insert(0, text);
  return doc;
}

describe('KeptEdits', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('keeps edits the server has not confirmed, and adds them when the document opens again', () => {
    const { drafts, values } = device();
    const server = document('base');
    const first = tab(drafts, server);
    first.type('one ');
    expect(values.size, 'the server may still answer').toBe(0);
    vi.advanceTimersByTime(KEEP_AFTER_MS);
    expect(first.kept.onDevice()).toBe(true);
    first.type('two ');
    first.kept.keep();

    const again = tab(drafts, server);
    expect(again.kept.restore(again.doc)).toBe(true);
    expect(again.text()).toBe('two one base');
    expect(values.size, 'still there until the server has them').toBe(1);
    again.kept.confirmed();
    expect(values.size).toBe(0);
  });

  describe('words that find no place in the document any more', () => {
    /** A document of one paragraph, and what Bob makes of it while Ada writes without a connection. */
    function paragraph(text: string) {
      const server = new Y.Doc();
      const element = new Y.XmlElement('paragraph');
      element.insert(0, [new Y.XmlText(text)]);
      server.getXmlFragment('default').insert(0, [element]);
      return server;
    }
    const body = (doc: Y.Doc) => doc.getXmlFragment('default');
    const words = (doc: Y.Doc) => (body(doc).get(0) as Y.XmlElement).get(0) as Y.XmlText;
    /** The way the editor makes a paragraph a heading: a new block with the text it had. */
    const makeHeading = (doc: Y.Doc) => {
      const heading = new Y.XmlElement('heading');
      heading.insert(0, [new Y.XmlText(words(doc).toString())]);
      doc.transact(() => {
        body(doc).delete(0, 1);
        body(doc).insert(0, [heading]);
      });
    };
    const open = (drafts: DeviceDrafts, server: Y.Doc) => {
      const { doc, kept } = tab(drafts, server);
      kept.follow(doc);
      return { doc, kept };
    };

    it('are kept with their paragraph until the person has seen them', () => {
      const { drafts, values } = device();
      const server = paragraph('The price is $12.');
      const ada = open(drafts, server);
      words(ada.doc).insert(17, ' Ask Grace.');
      words(ada.doc).insert(0, 'Note: ');
      ada.kept.keep();
      makeHeading(server);

      const again = open(drafts, server);
      again.kept.restore(again.doc);
      expect(again.kept.lost()).toEqual(['Note: The price is $12. Ask Grace.']);
      again.kept.confirmed();
      expect(open(drafts, server).kept.lost(), 'after a reload too').toHaveLength(1);
      again.kept.dismissLost();
      expect(values.size).toBe(0);
    });

    it('are none when the paragraph is still there, or the person took them out again', () => {
      const { drafts } = device();
      const server = paragraph('The price is $12.');
      const ada = open(drafts, server);
      words(ada.doc).insert(0, 'Note: ');
      words(ada.doc).delete(0, 6);
      ada.kept.keep();
      words(server).insert(17, ' Per month.');
      Y.applyUpdate(ada.doc, Y.encodeStateAsUpdate(server));
      ada.kept.restore(ada.doc);
      expect(ada.kept.lost()).toEqual([]);

      words(ada.doc).insert(0, 'Mine: ');
      ada.kept.keep();
      ada.kept.restore(ada.doc);
      expect(ada.kept.lost()).toEqual([]);
      makeHeading(server);
      Y.applyUpdate(ada.doc, Y.encodeStateAsUpdate(server));
      ada.kept.restore(ada.doc);
      expect(ada.kept.lost()).toEqual(['Mine: The price is $12. Per month.']);
    });
  });

  describe('edits the server does not take', () => {
    const written = () => {
      const { drafts, values } = device();
      const server = document('base');
      const ada = tab(drafts, server);
      ada.kept.follow(ada.doc);
      ada.type('My ');
      ada.kept.keep();
      return { drafts, values, server, ada };
    };

    it('are shown as text when it refused them, and never sent again', () => {
      const { drafts, values, server, ada } = written();
      ada.kept.refused();
      expect(ada.kept.lost()).toEqual(['My base']);
      const again = tab(drafts, server);
      expect(again.kept.restore(again.doc)).toBe(false);
      expect(again.kept.lost(), 'after a reload too').toEqual(['My base']);
      again.kept.dismissLost();
      expect(values.size).toBe(0);
    });

    it('are shown as text while the person may only read, and stay on the device until they discard them', () => {
      const { drafts, values, server } = written();
      const reader = tab(drafts, server);
      reader.kept.withhold();
      expect(reader.kept.lost()).toEqual(['My base']);

      const editor = tab(drafts, server);
      expect(editor.kept.restore(editor.doc), 'they may write again').toBe(true);
      expect(editor.text()).toBe('My base');
      expect(editor.kept.lost()).toEqual([]);

      reader.kept.dismissLost();
      expect(reader.kept.lost()).toEqual([]);
      expect(values.size).toBe(0);
    });
  });

  it('writes nothing for edits the server confirms in time', () => {
    const { drafts, values } = device();
    const { kept, type } = tab(drafts, document('base'));
    type('one ');
    kept.confirmed();
    vi.advanceTimersByTime(KEEP_AFTER_MS);
    kept.keep();
    expect(values.size).toBe(0);
  });

  it('says when nothing new came back: the server had it all', () => {
    const { drafts } = device();
    const server = document('base');
    const first = tab(drafts, server);
    first.type('one ');
    first.kept.keep();
    Y.applyUpdate(server, Y.encodeStateAsUpdate(first.doc));
    const again = tab(drafts, server);
    expect(again.kept.restore(again.doc)).toBe(false);
  });

  it('retires only the confirmed tab’s update when another tab has written since', () => {
    const { drafts, values } = device();
    const server = document('base');
    const [a, b] = [tab(drafts, server), tab(drafts, server)];
    a.kept.follow(a.doc);
    a.type('A ');
    a.kept.keep();
    b.type('B ');
    b.kept.keep();
    Y.applyUpdate(server, Y.encodeStateAsUpdate(a.doc));
    a.kept.confirmed();
    expect(values.size, "B's edits are in it").toBe(1);

    // Somebody else removes the confirmed text. It isn't an unsaved edit to recover.
    server.getText('t').delete(0, 2);
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('B base');
    expect(again.kept.lost()).toEqual([]);
    b.kept.confirmed();
    expect(values.size).toBe(0);
  });

  it.each(['confirmed', 'refused'] as const)(
    'keeps the first tab’s unsubmitted edits when the second tab is %s',
    (outcome) => {
      const { drafts } = device();
      const server = document('base');
      const first = tab(drafts, server);
      const second = tab(drafts, server);
      first.type('First ');
      first.kept.keep();
      second.type('Second ');
      second.kept.keep();
      second.type('Again ');
      second.kept.keep();
      second.kept[outcome]();
      const next = tab(drafts, server);
      expect(next.kept.restore(next.doc)).toBe(true);
      expect(next.text()).toBe('First base');
    }
  );

  it.each([false, true])(
    'removes refused edits even after another tab saves (first tab wrote again: %s)',
    (writeAgain) => {
      const { drafts } = device();
      const server = document('base');
      const first = tab(drafts, server);
      const second = tab(drafts, server);
      first.kept.follow(first.doc);
      first.type('Refused ');
      first.kept.keep();
      second.type('Second ');
      second.kept.keep();
      if (writeAgain) {
        first.type('Also ');
        first.kept.keep();
      }
      first.kept.refused();
      const next = tab(drafts, server);
      expect(next.kept.restore(next.doc)).toBe(true);
      expect(next.text()).toBe('Second base');
      expect(next.kept.lost()).toEqual([writeAgain ? 'Also Refused base' : 'Refused base']);
      second.kept.confirmed();
      const last = tab(drafts, server);
      last.kept.restore(last.doc);
      expect(last.text()).not.toContain('Refused');
    }
  );

  function refusedDependency(withPrefix = false) {
    const { drafts, values } = device();
    const server = document('base');
    const first = tab(drafts, server);
    first.kept.follow(first.doc);
    first.type('Refused ');
    first.kept.keep();
    const second = tab(drafts, server);
    second.kept.follow(second.doc);
    second.kept.restore(second.doc);
    if (withPrefix) second.doc.getText('t').insert(second.text().length, ' survives');
    second.type('Other ');
    second.kept.keep();
    first.kept.refused();
    return { drafts, values, server, second };
  }

  it('offers recovery text for a refused dependency until it is dismissed', () => {
    const { drafts, values, server } = refusedDependency();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('base');
    expect(next.kept.lost()).toContain('Other Refused base');
    next.kept.dismissLost();
    expect(values.size).toBe(0);
    const again = tab(drafts, server);
    expect(again.kept.restore(again.doc)).toBe(false);
    expect(again.kept.lost()).toEqual([]);
  });

  it('dismisses a blocked update without discarding other tabs’ pending insertions or deletions', () => {
    const { drafts, server } = refusedDependency();
    const writer = tab(drafts, server);
    writer.type('Independent ');
    writer.kept.keep();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.kept.lost()).toContain('Other Refused base');
    const later = tab(drafts, server);
    later.doc.getText('t').delete(3, 1);
    later.kept.keep();
    next.kept.dismissLost();

    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Independent bas');
    expect(again.kept.lost()).toEqual([]);
    expect(again.doc.store.pendingStructs).toBeNull();
  });

  it('keeps valid changes in a partially restored update when dismissing its blocked text', () => {
    const { drafts, server } = refusedDependency(true);
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('base survives');
    expect(next.kept.lost()).toContain('Other Refused base survives');
    next.kept.dismissLost();

    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('base survives');
    expect(again.kept.lost()).toEqual([]);
  });

  it('never dismisses newer edits from the writer whose blocked text was shown', () => {
    const { drafts, server, second } = refusedDependency();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    second.type('New ');
    second.kept.keep();
    next.kept.dismissLost();

    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.kept.lost()).toContain('New Other Refused base');
  });

  it('keeps an independent deletion when another tab’s deletion is refused', () => {
    const { drafts } = device();
    const server = document('base');
    const first = tab(drafts, server);
    const second = tab(drafts, server);
    first.doc.getText('t').delete(0, 1);
    first.kept.keep();
    second.doc.getText('t').delete(3, 1);
    second.kept.keep();
    first.kept.refused();
    const next = tab(drafts, server);
    expect(next.kept.restore(next.doc)).toBe(true);
    expect(next.text()).toBe('bas');
  });

  it('removes refused restored edits while keeping changes made after the restore', () => {
    const { drafts } = device();
    const server = document('base');
    const first = tab(drafts, server);
    first.type('Waiting ');
    first.kept.keep();
    const resuming = tab(drafts, server);
    resuming.kept.follow(resuming.doc);
    expect(resuming.kept.restore(resuming.doc)).toBe(true);
    const other = tab(drafts, server);
    other.type('Later ');
    other.kept.keep();
    resuming.kept.refused();
    const next = tab(drafts, server);
    expect(next.kept.restore(next.doc)).toBe(true);
    expect(next.text()).toBe('Later base');
    expect(next.kept.lost()).toEqual(['Waiting base']);
  });

  it('keeps a newer edit when a reader dismisses the previous draft', () => {
    const { drafts } = device();
    const server = document('base');
    const editor = tab(drafts, server);
    editor.kept.follow(editor.doc);
    editor.type('Old ');
    editor.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    editor.type('New ');
    editor.kept.keep();
    reader.kept.dismissLost();
    const next = tab(drafts, server);
    expect(next.kept.restore(next.doc)).toBe(true);
    expect(next.text()).toBe('New Old base');
  });

  it('discards only the withheld text shown to a reader in a shared draft', () => {
    const { drafts } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.kept.follow(writer.doc);
    writer.type('Shown ');
    writer.kept.keep();
    const deletion = tab(drafts, server);
    deletion.doc.getText('t').delete(3, 1);
    deletion.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    expect(reader.kept.lost()).toEqual(['Shown base']);
    const later = tab(drafts, server);
    later.type('Later ');
    later.kept.keep();
    reader.kept.dismissLost();
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Later bas');
  });

  it('keeps each tab’s refused text until it was shown and dismissed', () => {
    const { drafts } = device();
    const server = document('base');
    const first = tab(drafts, server);
    const second = tab(drafts, server);
    first.kept.follow(first.doc);
    second.kept.follow(second.doc);
    first.type('First ');
    first.kept.refused();
    second.type('Second ');
    second.kept.refused();
    expect(tab(drafts, server).kept.lost()).toEqual(['First base', 'Second base']);
    first.kept.dismissLost();
    expect(tab(drafts, server).kept.lost()).toEqual(['Second base']);
  });

  it('leaves refused text alone when a reader dismisses an older withheld draft', () => {
    const { drafts } = device();
    const server = document('base');
    const editor = tab(drafts, server);
    editor.kept.follow(editor.doc);
    editor.type('Old ');
    editor.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    editor.type('New ');
    editor.kept.keep();
    editor.kept.refused();
    reader.kept.dismissLost();
    expect(tab(drafts, server).kept.lost()).toEqual(['New Old base']);
  });

  it('forgets edits the server refused, and a draft that is no update', () => {
    const { drafts, values } = device();
    const { kept, type, doc } = tab(drafts, document('base'));
    type('one ');
    kept.keep();
    kept.refused();
    expect(values.size).toBe(0);
    values.set('document.d1', { update: 'not an update', texts: [] });
    expect(kept.restore(doc)).toBe(false);
    expect(values.size).toBe(0);
  });

  it('does not claim to keep what the storage refused', () => {
    const { kept, type } = tab(device(true).drafts, document('base'));
    type('one ');
    kept.keep();
    expect(kept.onDevice()).toBe(false);
  });

  it('writes nothing once the person signs out', () => {
    const { drafts, values } = device();
    const { kept, type } = tab(drafts, document('base'), signal(true));
    type('one ');
    kept.keep();
    expect(values.size).toBe(0);
  });
});
