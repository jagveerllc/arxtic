import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { TextSelection } from '@tiptap/pm/state';
import { ToastService } from '@jagveerllc/platform/ui';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { sectionScope, selectionDraft } from './keep-current';
import { SUGGESTIONS_LAG_RETRY_MS } from './live-sections.store';
import {
  BLOCK,
  BLOCK_2,
  BLOCK_3,
  SECTION,
  SECTION_2,
  SECTIONS_URL,
  SUGGESTION,
  SUGGESTIONS_URL,
  cleanupLive,
  doc,
  liveSection,
  paragraph,
  sectionUrl,
  setupLive,
  testSection,
  testSuggestion,
} from './testing';

const wait = (ms = 350) => new Promise((r) => setTimeout(r, ms));

describe('LiveSectionsStore', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    cleanupLive();
  });

  it('reads nothing for a document without live sections or suggestions', async () => {
    const view = setupLive(doc(paragraph(BLOCK, 'Just text')));
    await view.settle();
    expect(view.store.sectionIds()).toEqual([]);
    expect(view.store.sectionsState()).toBe('idle');
  });

  it('reads the sections once the document holds one, and the suggestions once it holds their marks', async () => {
    const view = setupLive(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter', SUGGESTION))));
    const sections = view.http.expectOne(SECTIONS_URL);
    expect(sections.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    sections.flush([testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })]);
    const suggestions = view.http.expectOne((r) => r.url === SUGGESTIONS_URL);
    expect(suggestions.request.params.get('status')).toBe('Pending');
    expect(suggestions.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    suggestions.flush([testSuggestion(), testSuggestion({ id: 'resolved', status: 'Accepted' })]);
    await view.settle();

    expect(view.store.sectionIds()).toEqual([SECTION]);
    expect(view.store.section(SECTION)?.title).toBe('Pricing');
    expect(view.store.suggestions().map((s) => s.id)).toEqual([SUGGESTION]);
    expect(view.store.docSuggestions()).toEqual([{ id: SUGGESTION, blocks: [BLOCK] }]);
  });

  it('reloads sections and suggestions when reattached during both in-flight reads', async () => {
    const view = setupLive(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter', SUGGESTION))));
    const staleSections = view.http.expectOne(SECTIONS_URL);
    const staleSuggestions = view.http.expectOne((r) => r.url === SUGGESTIONS_URL);
    view.store.attach(view.editor, view.document);
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
    staleSections.flush([]);
    staleSuggestions.flush([]);
    await view.settle();

    expect(view.store.section(SECTION)?.title).toBe('Pricing');
    expect(view.store.suggestions().map((s) => s.id)).toEqual([SUGGESTION]);
  });

  it('reads the list again a few times while the document holds a suggestion it doesn’t list yet (the API lags)', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const view = setupLive(doc(paragraph(BLOCK, 'Starter', SUGGESTION)));
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      await vi.advanceTimersByTimeAsync(SUGGESTIONS_LAG_RETRY_MS);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      await vi.advanceTimersByTimeAsync(SUGGESTIONS_LAG_RETRY_MS);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
      await vi.advanceTimersByTimeAsync(SUGGESTIONS_LAG_RETRY_MS * 2);
      view.http.expectNone((r) => r.url === SUGGESTIONS_URL);
      expect(view.store.suggestions().map((s) => s.id)).toEqual([SUGGESTION]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('stops reading again for a mark no suggestion is listed for, after a few tries', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const view = setupLive(doc(paragraph(BLOCK, 'Starter', SUGGESTION)));
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      for (let i = 0; i < 4; i++) {
        await vi.advanceTimersByTimeAsync(SUGGESTIONS_LAG_RETRY_MS);
        view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      }
      await vi.advanceTimersByTimeAsync(SUGGESTIONS_LAG_RETRY_MS * 3);
      view.http.expectNone((r) => r.url === SUGGESTIONS_URL);
    } finally {
      vi.useRealTimers();
    }
  });

  it('never reads pending suggestions for Viewers, who read the accepted view', async () => {
    const view = setupLive(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter', SUGGESTION))), {
      editable: false,
      workspace: { role: 'Viewer' },
      document: { access: 'View' },
    });
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    await view.settle();
    view.store.ensureSuggestions();
    view.http.expectNone((r) => r.url === SUGGESTIONS_URL);
    expect(view.store.showsSuggestions()).toBe(false);
    expect(view.store.canControl()).toBe(false);
  });

  it('reads the list and the sections again when suggestions arrive or go through Yjs', async () => {
    const view = setupLive(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter $12'))));
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    await view.settle();

    // A run's suggestion arrives as a remote change: marks on the section's text.
    const { state } = view.editor;
    const from = 3 + 'Starter '.length;
    view.editor.view.dispatch(
      state.tr.addMark(
        from,
        from + 3,
        state.schema.marks['suggestionDelete'].create({ suggestionId: SUGGESTION })
      )
    );
    await wait();
    view.http
      .expectOne(SECTIONS_URL)
      .flush([testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })]);
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
    await view.settle();
    expect(view.store.section(SECTION)?.state).toBe('ChangesWaiting');

    // Typing elsewhere reads nothing again.
    view.editor.commands.insertContentAt(view.editor.state.doc.content.size, {
      type: 'paragraph',
      content: [{ type: 'text', text: 'More' }],
    });
    await wait();
    view.http.expectNone(SECTIONS_URL);
  });

  it('asks for a section the API doesn’t list once, not on every keystroke', async () => {
    const UNKNOWN = '9f3e2c74-7d20-4c73-9b5b-2e8f9e204c33';
    // Imported Markdown or a restored version can hold a section the API never had.
    const view = setupLive(doc(liveSection(UNKNOWN, paragraph(BLOCK, 'Imported'))));
    view.http.expectOne(SECTIONS_URL).flush([]);
    await view.settle();
    for (const ch of 'typing a while') {
      view.editor.commands.insertContentAt(view.editor.state.doc.content.size - 2, ch);
      await wait(40);
    }
    await wait();
    view.http.expectNone(SECTIONS_URL);

    // A new unknown section (pasted in, or from another member) is asked for once more.
    view.editor.commands.insertContentAt(
      view.editor.state.doc.content.size,
      liveSection(SECTION, paragraph(BLOCK_2, 'New'))
    );
    await wait();
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    await view.settle();
    view.editor.commands.insertContentAt(view.editor.state.doc.content.size - 2, 'x');
    await wait();
    view.http.expectNone(SECTIONS_URL);
    expect(view.store.section(SECTION)?.title).toBe('Pricing');
  });

  it('polls the sections while one runs, then slows down', async () => {
    const view = setupLive(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter'))), {
      poll: { running: 20, idle: 60_000 },
    });
    view.http.expectOne(SECTIONS_URL).flush([testSection({ state: 'Running' })]);
    await wait(60);
    view.http
      .expectOne(SECTIONS_URL)
      .flush([testSection({ state: 'UpToDate', lastChangedAt: '2026-11-05T09:00:00Z' })]);
    await wait(60);
    view.http.expectNone(SECTIONS_URL);
    expect(view.store.section(SECTION)?.state).toBe('UpToDate');
  });

  describe('Keep this current', () => {
    it('wraps the selected blocks in the new section (clientInserted), keeping their IDs', async () => {
      const view = setupLive(
        doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans'), paragraph(BLOCK_3, 'Outro'))
      );
      await view.settle();
      const { state } = view.editor;
      view.editor.view.dispatch(state.tr.setSelection(TextSelection.create(state.doc, 9, 12)));
      const draft = selectionDraft(view.editor.state)!;
      expect(draft.target).toEqual({ kind: 'wrap', blockIds: [BLOCK_2] });

      const created = view.store.create(draft, {
        title: 'Plans',
        mode: 'KeepCurrent',
        inputs: [{ kind: 'Source', sourceId: 'source-1' }],
      });
      const request = view.http.expectOne({ method: 'POST', url: SECTIONS_URL });
      expect(request.request.body).toEqual({
        title: 'Plans',
        mode: 'KeepCurrent',
        inputs: [{ kind: 'Source', sourceId: 'source-1' }],
        placement: { clientInserted: true },
      });
      request.flush(testSection({ title: 'Plans' }));
      expect((await created)?.id).toBe(SECTION);

      const types: string[] = [];
      view.editor.state.doc.forEach((n) => types.push(n.type.name));
      expect(types).toEqual(['paragraph', 'liveSection', 'paragraph']);
      const section = view.editor.state.doc.child(1);
      expect(section.attrs['sectionId']).toBe(SECTION);
      expect(section.firstChild!.attrs['id']).toBe(BLOCK_2);
      expect(view.store.sectionIds()).toEqual([SECTION]);
      expect(view.store.section(SECTION)?.title).toBe('Plans');
    });

    it('refuses to wrap text changed after approval while the request was in flight', async () => {
      const view = setupLive(doc(paragraph(BLOCK, 'Meet at sunrise.')));
      await view.settle();
      view.editor.commands.setTextSelection({ from: 1, to: 5 });
      const draft = selectionDraft(view.editor.state)!;
      const scope = sectionScope(view.editor.state.doc, draft.target)!;
      const created = view.store.create(draft, { changes: 'ApplyAutomatically' }, scope);
      view.editor.commands.insertContentAt(1, 'Updated: ');
      view.http.expectOne({ method: 'POST', url: SECTIONS_URL }).flush(testSection());
      expect(await created).toBeNull();
      view.http
        .expectOne({ method: 'DELETE', url: sectionUrl(SECTION) })
        .flush(null, { status: 204, statusText: 'No Content' });
      expect(view.editor.state.doc.textContent).toBe('Updated: Meet at sunrise.');
      expect(view.editor.state.doc.firstChild?.type.name).toBe('paragraph');
    });

    it('removes the section again when its blocks went while it was being created', async () => {
      const view = setupLive(doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans')));
      await view.settle();
      const warning = vi.spyOn(TestBed.inject(ToastService), 'warning');
      const created = view.store.create(
        { target: { kind: 'wrap', blockIds: [BLOCK_2] }, title: '' },
        {}
      );
      // Someone deletes the block meanwhile.
      view.editor.commands.setContent(doc(paragraph(BLOCK, 'Intro')));
      view.http.expectOne({ method: 'POST', url: SECTIONS_URL }).flush(testSection());
      expect(await created).toBeNull();
      const removal = view.http.expectOne({ method: 'DELETE', url: sectionUrl(SECTION) });
      expect(removal.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
      removal.flush(null, { status: 204, statusText: 'No Content' });
      expect(warning).toHaveBeenCalledWith(expect.stringContaining("couldn't be added"));
      expect(view.editor.state.doc.child(0).type.name).toBe('paragraph');
    });

    it('says so, and removes the section again, when the document turned read-only meanwhile', async () => {
      const view = setupLive(doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans')));
      await view.settle();
      const warning = vi.spyOn(TestBed.inject(ToastService), 'warning');
      const created = view.store.create(
        { target: { kind: 'wrap', blockIds: [BLOCK_2] }, title: '' },
        {}
      );
      view.editor.setEditable(false);
      view.http.expectOne({ method: 'POST', url: SECTIONS_URL }).flush(testSection());
      expect(await created).toBeNull();
      view.http
        .expectOne({ method: 'DELETE', url: sectionUrl(SECTION) })
        .flush(null, { status: 204, statusText: 'No Content' });
      expect(warning).toHaveBeenCalledWith(expect.stringContaining("can't be edited right now"));
    });

    it("doesn't put anything in the document when creating fails", async () => {
      const view = setupLive(doc(paragraph(BLOCK, '')));
      await view.settle();
      const created = view.store.create(
        { target: { kind: 'insert', anchorId: BLOCK, replace: true }, title: '' },
        {}
      );
      view.http
        .expectOne({ method: 'POST', url: SECTIONS_URL })
        .flush(
          { type: 'limit-reached', limit: 'live_sections' },
          { status: 402, statusText: 'Payment Required' }
        );
      await expect(created).rejects.toBeTruthy();
      expect(view.editor.state.doc.child(0).type.name).toBe('paragraph');
    });
  });

  describe('suggestions', () => {
    async function withSuggestion() {
      const view = setupLive(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter', SUGGESTION))));
      view.http
        .expectOne(SECTIONS_URL)
        .flush([testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
      await view.settle();
      return view;
    }

    it('accepts one, then reads the list and its section again', async () => {
      const view = await withSuggestion();
      const done = view.store.resolve(testSuggestion(), 'accept');
      expect(view.store.isResolving(SUGGESTION)).toBe(true);
      const request = view.http.expectOne({
        method: 'POST',
        url: `/api/workspaces/acme/suggestions/${SUGGESTION}/accept`,
      });
      expect(request.request.body).toEqual({});
      request.flush(testSuggestion({ status: 'Accepted' }));
      expect(await done).toBe(true);
      expect(view.store.suggestions()).toEqual([]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
      expect(view.store.isResolving(SUGGESTION)).toBe(false);
    });

    it('offers to undo one decided before the document has been read', async () => {
      const view = await withSuggestion();
      view.store.docSuggestions.set([]);
      void view.store.resolve(testSuggestion(), 'reject');
      view.http
        .expectOne({ method: 'POST', url: `/api/workspaces/acme/suggestions/${SUGGESTION}/reject` })
        .flush(testSuggestion({ status: 'Rejected', blocks: [] }));
      await view.settle();
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());

      TestBed.inject(ToastService).toasts().at(-1)!.undo!();
      const undo = view.http.expectOne({
        method: 'POST',
        url: `/api/workspaces/acme/suggestions/${SUGGESTION}/undo`,
      });
      expect(undo.request.body).toEqual({ blocks: testSuggestion().blocks });
      undo.flush(testSuggestion());
      await view.settle();
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });

    it('accepts only some blocks of one', async () => {
      const view = await withSuggestion();
      void view.store.resolve(testSuggestion(), 'reject', [BLOCK]);
      const request = view.http.expectOne({
        method: 'POST',
        url: `/api/workspaces/acme/suggestions/${SUGGESTION}/reject`,
      });
      expect(request.request.body).toEqual({ blocks: [BLOCK] });
      request.flush(testSuggestion({ status: 'Pending', blocks: [BLOCK_2] }));
      await view.settle();
      expect(view.store.suggestions()[0].blocks).toEqual([BLOCK_2]);
      view.http
        .expectOne((r) => r.url === SUGGESTIONS_URL)
        .flush([testSuggestion({ blocks: [BLOCK_2] })]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });

    it('drops one someone else resolved first (409 suggestion-resolved)', async () => {
      const view = await withSuggestion();
      const done = view.store.resolve(testSuggestion(), 'accept');
      view.http
        .expectOne({ method: 'POST', url: `/api/workspaces/acme/suggestions/${SUGGESTION}/accept` })
        .flush({ type: 'suggestion-resolved' }, { status: 409, statusText: 'Conflict' });
      expect(await done).toBe(false);
      expect(view.store.suggestions()).toEqual([]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });

    it('keeps a suggestion listed when only some of its blocks were already resolved (per-block 409)', async () => {
      const view = await withSuggestion();
      const done = view.store.resolve(testSuggestion(), 'accept', [BLOCK]);
      view.http
        .expectOne({ method: 'POST', url: `/api/workspaces/acme/suggestions/${SUGGESTION}/accept` })
        .flush({ type: 'suggestion-resolved' }, { status: 409, statusText: 'Conflict' });
      expect(await done).toBe(false);
      expect(view.store.suggestions().map((s) => s.id)).toEqual([SUGGESTION]);
      // The list read again says what's left.
      view.http
        .expectOne((r) => r.url === SUGGESTIONS_URL)
        .flush([testSuggestion({ blocks: [BLOCK_2] })]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });

    it("accepts all of a section's", async () => {
      const view = await withSuggestion();
      const done = view.store.acceptAll(SECTION);
      expect(view.store.isResolving(`section:${SECTION}`)).toBe(true);
      view.http
        .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/suggestions/accept-all` })
        .flush([]);
      expect(await done).toBe(true);
      expect(view.store.suggestionsOf(SECTION)).toEqual([]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });
  });

  it('changes and removes a section with PUT and DELETE', async () => {
    const view = setupLive(
      doc(
        liveSection(SECTION, paragraph(BLOCK, 'Starter')),
        liveSection(SECTION_2, paragraph(BLOCK_2, 'Notes'))
      )
    );
    view.http
      .expectOne(SECTIONS_URL)
      .flush([testSection(), testSection({ id: SECTION_2, title: 'Notes' })]);
    await view.settle();
    expect(view.store.sections().map((s) => s.title)).toEqual(['Pricing', 'Notes']);

    const updated = view.store.update(SECTION, { status: 'Paused' });
    const put = view.http.expectOne({ method: 'PUT', url: sectionUrl(SECTION) });
    expect(put.request.body).toEqual({ status: 'Paused' });
    put.flush(testSection({ status: 'Paused' }));
    expect((await updated).status).toBe('Paused');
    expect(view.store.section(SECTION)?.status).toBe('Paused');

    view.store.openSettings(SECTION_2, null);
    const removed = view.store.remove(SECTION_2);
    view.http
      .expectOne({ method: 'DELETE', url: sectionUrl(SECTION_2) })
      .flush(null, { status: 204, statusText: 'No Content' });
    await removed;
    expect(view.store.section(SECTION_2)).toBeUndefined();
    expect(view.store.settings()).toBeNull();
  });
});
