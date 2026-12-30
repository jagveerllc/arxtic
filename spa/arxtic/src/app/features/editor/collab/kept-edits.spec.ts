import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AUTH_PROVIDER, DeviceDrafts } from '@jagveerllc/platform/auth';
import { PLATFORM_CONFIG } from '@jagveerllc/platform/config';
import * as Y from 'yjs';
import { KEEP_AFTER_MS, KeptEdits } from './kept-edits';

type TestDrafts = DeviceDrafts & { storageKeys: () => string[] };

/** The device's storage, shared by the tabs. */
function device(full = false) {
  const values = new Map<string, unknown>();
  let next: (() => void) | undefined;
  const beforeMutation = () => {
    const task = next;
    next = undefined;
    task?.();
  };
  return {
    values,
    interleave: (task: () => void) => (next = task),
    drafts: {
      storageKeys: () => [...values.keys()].map((name) => 'account.' + name),
      read: (name: string) =>
        values.has(name) ? { value: values.get(name), savedAt: new Date() } : null,
      write: (name: string, value: unknown) => {
        beforeMutation();
        if (!full) values.set(name, value);
      },
      remove: (name: string) => {
        beforeMutation();
        values.delete(name);
      },
    } as unknown as TestDrafts,
  };
}

/** A tab that starts from the server's copy; `type` edits it there and tells its {@link KeptEdits}. */
function tab(drafts: TestDrafts, server: Y.Doc, signingOut = signal(false)) {
  const doc = new Y.Doc();
  Y.applyUpdate(doc, Y.encodeStateAsUpdate(server));
  const kept = new KeptEdits(drafts, 'd1', signingOut, drafts.storageKeys);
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
    const open = (drafts: TestDrafts, server: Y.Doc) => {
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
    return { drafts, values, server, first, second };
  }

  it.each(['confirmed', 'refused'] as const)(
    'keeps a pending entry when an unrelated restored edit is %s',
    (outcome) => {
      const { drafts, server, first } = refusedDependency();
      const writer = tab(drafts, server);
      writer.type('Independent ');
      writer.kept.keep();
      const next = tab(drafts, server);
      next.kept.restore(next.doc);
      expect(next.text()).toBe('Independent base');
      next.kept[outcome]();

      // Only the independent edit was submitted. The blocked edit can be recovered after a reload.
      Y.applyUpdate(server, Y.encodeStateAsUpdate(first.doc));
      const again = tab(drafts, server);
      expect(again.kept.restore(again.doc)).toBe(true);
      expect(again.text()).toBe('Other Refused base');
    }
  );

  it('retains the blocked part of a partially applied entry across confirmation', () => {
    const { drafts, server, first } = refusedDependency(true);
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('base survives');
    next.kept.confirmed();
    Y.applyUpdate(server, Y.encodeStateAsUpdate(first.doc));
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Other Refused base survives');
  });

  it('offers both parts of a refused mixed entry as text without resubmitting its applied edits', () => {
    const { drafts, server } = refusedDependency(true);
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('base survives');
    next.kept.refused();

    const again = tab(drafts, server);
    expect(again.kept.restore(again.doc)).toBe(false);
    expect(again.text()).toBe('base');
    expect(again.kept.lost()).toContain('Other Refused base survives');
    expect(again.kept.lost()).toContain('base survives');
  });

  it('allows dismissal of a still-blocked entry after a later save', () => {
    const { drafts, values, server } = refusedDependency();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    next.type('Later ');
    next.kept.keep();
    next.kept.confirmed();
    expect(next.kept.lost()).toContain('Other Refused base');
    next.kept.dismissLost();
    expect(values.size).toBe(0);
  });

  it('retires a retained update on the confirmation after its dependency arrives', () => {
    const { drafts, values, server, first } = refusedDependency();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    next.kept.confirmed();
    Y.applyUpdate(next.doc, Y.encodeStateAsUpdate(first.doc));
    expect(next.text()).toBe('Other Refused base');
    next.kept.confirmed();
    next.kept.dismissLost();
    expect(values.size).toBe(0);
  });

  it('keeps a pending deletion alongside a completed deletion until its target arrives', () => {
    const { drafts } = device();
    const server = document('base');
    const first = tab(drafts, server);
    first.type('New ');
    first.kept.keep();
    const waiting = tab(drafts, server);
    waiting.kept.restore(waiting.doc);
    waiting.doc.getText('t').delete(0, 1);
    waiting.kept.keep();
    first.kept.refused();
    const ready = tab(drafts, server);
    ready.doc.getText('t').delete(3, 1);
    ready.kept.keep();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('bas');
    next.kept.confirmed();
    Y.applyUpdate(server, Y.encodeStateAsUpdate(first.doc));
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('ew base');
  });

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

  it('keeps an update whose missing dependency arrives before dismissal', () => {
    const { drafts, server, first } = refusedDependency();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.kept.lost()).toContain('Other Refused base');
    Y.applyUpdate(server, Y.encodeStateAsUpdate(first.doc));
    Y.applyUpdate(next.doc, Y.encodeStateAsUpdate(server));
    expect(next.text()).toBe('Other Refused base');
    next.kept.dismissLost();
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Other Refused base');
    expect(again.kept.lost()).toEqual([]);
  });

  it.each([false, true])(
    'rechecks a deletion-only update before dismissal (dependency arrived: %s)',
    (arrived) => {
      const { drafts } = device();
      const server = document('base');
      const writer = tab(drafts, server);
      writer.kept.follow(writer.doc);
      writer.type('Missing ');
      writer.kept.keep();
      const deleting = tab(drafts, server);
      deleting.kept.restore(deleting.doc);
      deleting.doc.getText('t').delete(0, 1);
      deleting.kept.keep();
      writer.kept.refused();

      const next = tab(drafts, server);
      next.kept.restore(next.doc);
      expect(next.kept.lost()).toContain('Missing base');
      expect(next.doc.store.pendingDs).not.toBeNull();
      if (arrived) {
        Y.applyUpdate(server, Y.encodeStateAsUpdate(writer.doc));
        Y.applyUpdate(next.doc, Y.encodeStateAsUpdate(server));
      }
      next.kept.dismissLost();
      const again = tab(drafts, server);
      again.kept.restore(again.doc);
      expect(again.doc.store.pendingDs).toBeNull();
      expect(again.text()).toBe(arrived ? 'issing base' : 'base');
    }
  );

  it.each(['keep', 'confirmed', 'dismissLost'] as const)(
    'cannot erase a simultaneous save in another tab during %s',
    (operation) => {
      const { drafts, interleave } = device();
      const server = document('base');
      const first = tab(drafts, server);
      first.kept.follow(first.doc);
      first.type('First ');
      if (operation !== 'keep') first.kept.keep();
      const reader = tab(drafts, server);
      if (operation === 'dismissLost') reader.kept.withhold();
      const second = tab(drafts, server);
      second.type('Second ');
      interleave(() => second.kept.keep());
      if (operation === 'dismissLost') reader.kept.dismissLost();
      else first.kept[operation]();

      const again = tab(drafts, server);
      again.kept.restore(again.doc);
      expect(again.text()).toContain('Second ');
      expect(again.text().includes('First ')).toBe(operation === 'keep');
    }
  );

  it('cannot erase a concurrent refusal while dismissing a different loss', () => {
    const { drafts, interleave } = device();
    const server = document('base');
    const first = tab(drafts, server);
    first.kept.follow(first.doc);
    first.type('First ');
    first.kept.refused();
    const second = tab(drafts, server);
    second.kept.follow(second.doc);
    second.type('Second ');
    interleave(() => second.kept.refused());
    first.kept.dismissLost();
    expect(tab(drafts, server).kept.lost()).toEqual(['Second base']);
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

  it('finds only this account’s entries through DeviceDrafts and clears them at sign-out', () => {
    const user = signal({ sub: 'alice' });
    TestBed.configureTestingModule({
      providers: [
        { provide: AUTH_PROVIDER, useValue: { user } },
        {
          provide: PLATFORM_CONFIG,
          useValue: { customization: { instance: { id: 'arxtic-test' } } },
        },
      ],
    });
    const drafts = TestBed.inject(DeviceDrafts);
    const open = () => new KeptEdits(drafts, 'd1', signal(false));
    const writer = open();
    writer.add(Y.encodeStateAsUpdate(document('Private')));
    writer.keep();
    expect(writer.onDevice()).toBe(true);
    user.set({ sub: 'bob' });
    expect(open().restore(document(''))).toBe(false);
    user.set({ sub: 'alice' });
    const again = document('');
    expect(open().restore(again)).toBe(true);
    expect(again.getText('t').toString()).toBe('Private');
    drafts.clear();
    expect(open().restore(document(''))).toBe(false);
  });

  it.each([1, 2])('restores a legacy draft with %s writer(s) alongside newer entries', (count) => {
    const { drafts, values } = device();
    const server = document('base');
    for (let i = 0; i < count; i++) {
      const writer = tab(drafts, server);
      writer.type('Old ');
      writer.kept.keep();
    }
    const old = [...values.values()];
    values.clear();
    values.set('document.d1', count === 1 ? old[0] : old);
    values.set('document.d1.lost', ['Earlier refusal']);
    const other = tab(drafts, server);
    other.type('New ');
    other.kept.keep();
    const next = tab(drafts, server);
    expect(next.kept.restore(next.doc)).toBe(true);
    expect(next.text().match(/Old /g)).toHaveLength(count);
    expect(next.text()).toContain('New ');
    expect(next.kept.lost()).toEqual(['Earlier refusal']);
    next.kept.confirmed();
    next.kept.dismissLost();
    expect(values.size).toBe(0);
  });

  it('retains the last safe snapshot if storage refuses a replacement', () => {
    const { drafts } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.type('Safe ');
    writer.kept.keep();
    writer.type('Later ');
    const storage = vi.spyOn(drafts, 'write').mockImplementation(() => {});
    writer.kept.keep();
    expect(writer.kept.onDevice()).toBe(false);
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Safe base');
    storage.mockRestore();
    writer.kept.keep();
    const retry = tab(drafts, server);
    retry.kept.restore(retry.doc);
    expect(retry.text()).toBe('Later Safe base');
  });

  it('never reports a partial write as safe when only the difference would fit', () => {
    const { drafts, values } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.type('x'.repeat(128));
    writer.kept.keep();
    const [previous] = values.keys();
    const write = drafts.write;
    const storage = vi.spyOn(drafts, 'write').mockImplementation((key, value) => {
      if (JSON.stringify(value).length < 128) write(key, value);
    });
    writer.type('New ');
    writer.kept.keep();
    expect(writer.kept.onDevice()).toBe(false);
    expect([...values.keys()]).toEqual([previous]);
    storage.mockRestore();
    writer.kept.keep();
    expect(writer.kept.onDevice()).toBe(true);
    expect(values.size).toBe(1);
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe(writer.text());
  });

  it('retries the full snapshot on the same close when storage initially refuses it', () => {
    const { drafts, values } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.type('Safe ');
    writer.kept.keep();
    writer.type('Later ');
    vi.spyOn(drafts, 'write').mockImplementationOnce(() => {});
    writer.kept.keep();
    expect(writer.kept.onDevice()).toBe(true);
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Later Safe base');
    writer.kept.confirmed();
    expect(values.size).toBe(0);
  });

  it('recovers valid parts of a legacy draft even when a sibling is unreadable', () => {
    const { drafts, values } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.type('Safe ');
    writer.kept.keep();
    const [valid] = values.values();
    values.clear();
    values.set('document.d1', [
      { update: 'not base64', texts: [] },
      valid,
      { update: 'AQ==', texts: [] },
    ]);
    values.set('document.d1.ignored', { damaged: true });
    const next = tab(drafts, server);
    expect(next.kept.restore(next.doc)).toBe(true);
    expect(next.text()).toBe('Safe base');
    next.kept.confirmed();
    expect(values.size).toBe(0);
  });

  it('keeps later saves independent when a reader dismisses the first snapshot', () => {
    const { drafts } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.kept.follow(writer.doc);
    writer.type('First ');
    writer.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    const block = vi.spyOn(drafts, 'write');
    for (const text of ['Second ', 'Third ']) {
      writer.type(text);
      block.mockImplementationOnce(() => {});
      writer.kept.keep();
    }
    reader.kept.dismissLost();
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Third Second First base');
    writer.type('Last ');
    writer.kept.keep();
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('Last Third Second First base');
  });

  it('keeps a complete save made during a reader’s dismissal', () => {
    const { drafts, interleave } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.kept.follow(writer.doc);
    writer.type('First ');
    writer.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    writer.type('Second ');
    interleave(() => {
      vi.spyOn(drafts, 'write').mockImplementationOnce(() => {});
      writer.kept.keep();
    });
    reader.kept.dismissLost();
    expect(writer.kept.onDevice()).toBe(true);
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Second First base');
  });

  it('can close immediately after a retry races a reader’s dismissal', () => {
    const { drafts, values, interleave } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.kept.follow(writer.doc);
    writer.type('First ');
    writer.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    writer.type('Second ');
    interleave(() =>
      interleave(() => {
        vi.spyOn(drafts, 'write').mockImplementationOnce(() => {});
        writer.kept.keep();
      })
    );
    reader.kept.dismissLost();
    expect(values.size).toBeGreaterThan(0);
    const again = tab(drafts, server);
    again.kept.restore(again.doc);
    expect(again.text()).toBe('Second First base');
  });

  it('can save after a reader has already dismissed an older copy', () => {
    const { drafts } = device();
    const server = document('base');
    const writer = tab(drafts, server);
    writer.kept.follow(writer.doc);
    writer.type('First ');
    writer.kept.keep();
    const reader = tab(drafts, server);
    reader.kept.withhold();
    reader.kept.dismissLost();
    writer.type('Second ');
    vi.spyOn(drafts, 'write').mockImplementationOnce(() => {});
    writer.kept.keep();
    expect(writer.kept.onDevice()).toBe(true);
    const next = tab(drafts, server);
    next.kept.restore(next.doc);
    expect(next.text()).toBe('Second First base');
  });

  it('writes nothing once the person signs out', () => {
    const { drafts, values } = device();
    const { kept, type } = tab(drafts, document('base'), signal(true));
    type('one ');
    kept.keep();
    expect(values.size).toBe(0);
  });
});
