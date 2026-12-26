import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import {
  BLOCK,
  cleanupLive,
  SECTION,
  SECTIONS_URL,
  SUGGESTION,
  SUGGESTIONS_URL,
  doc,
  liveSection,
  paragraph,
  sectionUrl,
  setupLive,
  testSection,
  testSuggestion,
} from './testing';

describe('LiveSectionViewComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    cleanupLive();
  });

  async function open(
    section = testSection(),
    options: Parameters<typeof setupLive>[1] = {},
    content = doc(liveSection(SECTION, paragraph(BLOCK, 'Starter')))
  ) {
    const view = setupLive(content, options);
    const request = view.http.expectOne(SECTIONS_URL);
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush([section]);
    await view.settle();
    return view;
  }

  it('shows the title, mode, state, when it changed and what it reads, from the store', async () => {
    const view = await open();
    const host = view.element.querySelector('app-live-section-view')!;
    expect(host.getAttribute('data-section-id')).toBe(SECTION);
    expect(host.getAttribute('data-state')).toBe('upToDate');
    expect(view.q('live-title')!.textContent).toContain('Pricing');
    expect(view.q('live-mode')!.textContent).toContain('Keep current');
    expect(view.q('live-state')!.textContent).toContain('Up to date');
    expect(view.q('live-updated')!.textContent).toContain('Updated');
    expect(view.q('live-inputs')!.textContent).toMatch(/1 source\s+checked/);
    expect(view.q('live-inputs')!.getAttribute('title')).toBe('Acme pricing');
    expect(view.q('live-update-now')).not.toBeNull();
    expect(view.q('live-settings')).not.toBeNull();
    // The section's text is the node's content, editable as any other.
    expect(view.element.querySelector('.editor-live-body')!.textContent).toContain('Starter');
    view.editor.destroy();
  });

  it('marks what changed between the last visit and this one', async () => {
    const changed = '2026-11-04T10:00:00Z';
    const view = await open(testSection({ lastChangedAt: changed }));
    const at = Date.parse(changed);
    const see = async (last: number | null, opened: number) => {
      view.store.visit.set({ last, opened });
      await view.settle();
      return !!view.q('live-new');
    };
    expect(await see(null, at + 1), 'the first visit').toBe(false);
    expect(await see(at - 1, at + 1)).toBe(true);
    expect(view.q('live-updated')).toBeNull();
    expect(await see(at + 1, at + 2), 'seen last time').toBe(false);
    expect(await see(at - 2, at - 1), 'while they watch').toBe(false);
    view.editor.destroy();
  });

  it('follows the store when the section changes, in the same view (never ngx-tiptap attrs)', async () => {
    const view = await open();
    const host = view.element.querySelector('app-live-section-view')!;
    void view.store.refreshSection(SECTION);
    view.http.expectOne(sectionUrl(SECTION)).flush(
      testSection({
        title: 'Plans',
        state: 'ChangesWaiting',
        pendingSuggestionIds: [SUGGESTION, 'x'],
      })
    );
    await view.settle();
    expect(view.element.querySelector('app-live-section-view')).toBe(host);
    expect(view.q('live-title')!.textContent).toContain('Plans');
    expect(view.q('live-state')!.textContent).toContain('2 changes waiting');
    view.editor.destroy();
  });

  it('opens the Changes panel at its suggestions from "N changes waiting"', async () => {
    const view = await open(
      testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })
    );
    const opened = vi.fn();
    view.store.changesRequested.subscribe(opened);
    view.q<HTMLButtonElement>('live-show-changes')!.click();
    expect(opened).toHaveBeenCalled();
    expect(view.store.changesFocus()).toBe(SECTION);
    view.editor.destroy();
  });

  it('runs Update now and shows the job stream’s progress, then the outcome', async () => {
    const view = await open();
    view.q<HTMLButtonElement>('live-update-now')!.click();
    await view.settle();
    expect(view.q('live-state')!.textContent).toContain('Starting');
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/run` })
      .flush({ jobId: 'job-1' });
    await view.settle();
    expect(view.q('live-state')!.textContent).toContain('Waiting to run');
    expect(view.q<HTMLButtonElement>('live-update-now')!.disabled).toBe(true);

    view.jobs.emit('job-1', 'checking_sources');
    await view.settle();
    expect(view.q('live-state')!.textContent).toContain('Checking sources');
    view.jobs.emit('job-1', 'calling_llm');
    await view.settle();
    expect(view.q('live-state')!.textContent).toContain('Writing the update');
    expect(view.element.querySelector('app-live-section-view')!.getAttribute('data-state')).toBe(
      'running'
    );

    view.jobs.end('job-1', 'succeeded', { sectionId: SECTION, suggestionId: SUGGESTION });
    await view.settle();
    view.http
      .expectOne(sectionUrl(SECTION))
      .flush(testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] }));
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
    await view.settle();
    expect(view.q('live-state')!.textContent).toContain('1 change waiting');
    expect(view.q('live-note')!.textContent).toContain('Update ready to review');

    // Once someone accepts it, the note goes.
    void view.store.resolve(testSuggestion(), 'accept');
    view.http
      .expectOne({ method: 'POST', url: `/api/workspaces/acme/suggestions/${SUGGESTION}/accept` })
      .flush(testSuggestion({ status: 'Accepted' }));
    await view.settle();
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    await view.settle();
    expect(view.q('live-note')).toBeNull();
    view.editor.destroy();
  });

  it('says when a run found nothing to change', async () => {
    const view = await open();
    view.q<HTMLButtonElement>('live-update-now')!.click();
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/run` })
      .flush({ jobId: 'job-1' });
    await view.settle();
    view.jobs.end('job-1', 'no_change');
    await view.settle();
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
    await view.settle();
    expect(view.q('live-note')!.textContent).toContain('nothing changed');
    expect(view.q('live-state')!.textContent).toContain('Up to date');
    view.editor.destroy();
  });

  it('says the update is queued when its job stream can’t be followed', async () => {
    const view = await open();
    view.q<HTMLButtonElement>('live-update-now')!.click();
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/run` })
      .flush({ jobId: 'job-1' });
    await view.settle();
    view.jobs.streams.get('job-1')!.error(new Error('gone'));
    await view.settle();
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
    await view.settle();
    expect(view.q('live-note')!.textContent).toContain('Update queued');
    expect(view.q<HTMLButtonElement>('live-update-now')!.disabled).toBe(false);
    view.editor.destroy();
  });

  it('says another update follows when the section was already running (followUp)', async () => {
    const view = await open();
    view.q<HTMLButtonElement>('live-update-now')!.click();
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/run` })
      .flush({ jobId: 'job-1', followUp: true });
    await view.settle();
    expect(view.q('live-note')!.textContent).toContain('another update runs after this one');
    view.editor.destroy();
  });

  it('puts the header back when Update now is refused', async () => {
    const view = await open();
    view.q<HTMLButtonElement>('live-update-now')!.click();
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/run` })
      .flush({ type: 'section-detached' }, { status: 409, statusText: 'Conflict' });
    await view.settle();
    // A detached section is read again so the header says so.
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection({ status: 'Detached' }));
    await view.settle();
    expect(view.q('live-state')!.textContent).toContain('Detached');
    expect(view.q('live-detached')).not.toBeNull();
    expect(view.q('live-update-now')).toBeNull();
    view.editor.destroy();
  });

  it('shows a Stale section’s reason with "Suggest an update", a manual run', async () => {
    const view = await open(
      testSection({
        mode: 'Watch',
        state: 'Stale',
        stateReason: 'Pricing changed since this was last edited.',
      })
    );
    expect(view.q('live-state')!.textContent).toContain('Stale');
    expect(view.q('live-stale')!.textContent).toContain(
      'Pricing changed since this was last edited.'
    );
    expect(view.q('live-update-now')!.textContent).toContain('Suggest');
    view.q<HTMLButtonElement>('live-suggest-update')!.click();
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/run` })
      .flush({ jobId: 'job-2' });
    await view.settle();
    // While it runs, the header shows the progress instead of the banner.
    expect(view.q('live-stale')).toBeNull();
    expect(view.q('live-state')!.textContent).toContain('Waiting to run');
    view.editor.destroy();
  });

  it('keeps a Stale section as it is when someone says so', async () => {
    const view = await open(testSection({ state: 'Stale', stateReason: 'Pricing changed.' }));
    view.q<HTMLButtonElement>('live-keep')!.click();
    await view.settle();
    expect(view.q<HTMLButtonElement>('live-keep')!.disabled).toBe(true);
    const kept = 'Someone kept this text when its source changed.';
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/keep` })
      .flush(testSection({ state: 'KeptAsWritten', stateReason: kept }));
    await view.settle();
    expect(view.q('live-stale')).toBeNull();
    expect(view.q('live-state')!.textContent).toContain('Kept as written');
    expect(view.q('live-state')!.getAttribute('title')).toBe(kept);
    view.editor.destroy();
  });

  it('says why a section failed or can’t be checked, and what an update waits for', async () => {
    const view = await open(
      testSection({ state: 'Failing', stateReason: 'The model returned no usable patch.' })
    );
    expect(view.q('live-state')!.textContent).toContain('Failing');
    expect(view.q('live-failing')!.textContent).toContain('The model returned no usable patch.');
    expect(view.q('live-retry')).not.toBeNull();
    const become = async (section: Parameters<typeof testSection>[0]) => {
      void view.store.refreshSection(SECTION);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection(section));
      await view.settle();
    };
    await become({ state: 'CannotCheck', stateReason: 'A source it read was deleted.' });
    expect(view.q('live-state')!.textContent).toContain('Can’t be checked');
    expect(view.q('live-cannot-check')!.textContent).toContain('A source it read was deleted.');
    await become({ state: 'UpdateDue', stateReason: 'Suggestions have to be reviewed first.' });
    expect(view.q('live-state')!.textContent).toContain('Update due');
    expect(view.q('live-due')!.textContent).toContain('Suggestions have to be reviewed first.');
    await become({ status: 'Paused', stateReason: 'The plan has no room for it.' });
    expect(view.q('live-state')!.textContent).toContain('Paused');
    expect(view.q('live-paused')!.textContent).toContain('The plan has no room for it.');
    view.editor.destroy();
  });

  it('shows Paused only when nothing else needs attention', async () => {
    const paused = await open(testSection({ status: 'Paused' }));
    expect(paused.q('live-state')!.textContent).toContain('Paused');
    paused.editor.destroy();
  });

  it('gives Viewers the state without any controls', async () => {
    const view = await open(
      testSection({ state: 'Stale', stateReason: 'Pricing changed.', mode: 'Watch' }),
      { editable: false, workspace: { role: 'Viewer' }, document: { access: 'View' } }
    );
    expect(view.q('live-state')!.textContent).toContain('Stale');
    expect(view.q('live-stale')!.textContent).toContain('Pricing changed.');
    expect(view.q('live-update-now')).toBeNull();
    expect(view.q('live-settings')).toBeNull();
    expect(view.q('live-suggest-update')).toBeNull();
    expect(view.q('live-keep')).toBeNull();
    view.editor.destroy();
  });

  it('lets someone who only reads ask for a review, once', async () => {
    const view = await open(
      testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] }),
      { editable: false, workspace: { role: 'Viewer' }, document: { access: 'View' } }
    );
    const ask = view.q<HTMLButtonElement>('live-ask-review')!;
    ask.click();
    await view.settle();
    const request = view.http.expectOne((r) => r.url.endsWith('/review-request'));
    expect(request.request.method).toBe('POST');
    request.flush(null);
    await view.settle();
    expect(ask.textContent).toContain('Review asked for');
    expect(ask.disabled).toBe(true);
    view.editor.destroy();
  });

  it('hides Update now without AI when the run needs the model, but not for built-in Add new items', async () => {
    const keep = await open(testSection(), { ai: false });
    expect(keep.q('live-update-now')).toBeNull();
    expect(keep.q('live-settings')).not.toBeNull();
    keep.editor.destroy();
    TestBed.inject(HttpTestingController).verify();
    cleanupLive();
    TestBed.resetTestingModule();

    const items = await open(testSection({ mode: 'AddItems', instruction: '' }), { ai: false });
    expect(items.q('live-update-now')).not.toBeNull();
    items.editor.destroy();
  });

  it('opens its settings under the settings button, and closes them again', async () => {
    const view = await open();
    const button = view.q<HTMLButtonElement>('live-settings')!;
    button.click();
    await view.settle();
    expect(view.store.settings()).toEqual({ sectionId: SECTION, anchor: button });
    expect(button.getAttribute('aria-expanded')).toBe('true');
    button.click();
    await view.settle();
    expect(view.store.settings()).toBeNull();
    view.editor.destroy();
  });

  it('says when a section has no settings on the server, and lets editors remove it, keeping the text', async () => {
    const view = await open(testSection({ id: 'another' }));
    expect(view.q('live-state')!.textContent).toContain('Not set up');
    expect(view.q('live-missing')).not.toBeNull();
    expect(view.q('live-update-now')).toBeNull();
    expect(view.q('live-settings')).toBeNull();

    view.q<HTMLButtonElement>('live-unwrap')!.focus();
    view.q<HTMLButtonElement>('live-unwrap')!.click();
    await view.settle();
    // The focus goes back to the text (not <body>), so Undo works at once.
    expect(document.activeElement).toBe(view.editor.view.dom);
    expect(view.editor.state.doc.child(0).type.name).toBe('paragraph');
    expect(view.editor.state.doc.textContent).toBe('Starter');
    expect(view.element.querySelector('app-live-section-view')).toBeNull();
    view.editor.destroy();
  });

  it('gives Viewers no way to remove a section the server doesn’t know', async () => {
    const view = await open(testSection({ id: 'another' }), {
      editable: false,
      workspace: { role: 'Viewer' },
      document: { access: 'View' },
    });
    expect(view.q('live-state')!.textContent).toContain('Not set up');
    expect(view.q('live-unwrap')).toBeNull();
    view.editor.destroy();
  });
});
