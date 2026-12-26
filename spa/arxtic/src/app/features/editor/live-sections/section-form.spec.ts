import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testSource } from '@/features/projects/testing';
import {
  SectionFormComponent,
  createRequestOf,
  formProblem,
  formValueOf,
  newFormValue,
  rebase,
  updateRequestOf,
  type SectionFormValue,
  type UpstreamOption,
} from './section-form';
import { SECTION, SECTION_2, testSection } from './testing';
import { flushSourcesSetup } from '@/features/sources/testing';
import type { Source } from '@/api/types';

describe('section settings', () => {
  it('starts a new section as Keep current, Ask first, on change, in the reader’s time zone (Watch without AI)', () => {
    const value = newFormValue('Pricing', true);
    expect(value).toMatchObject({
      title: 'Pricing',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythmKind: 'OnChange',
      inputs: [],
    });
    expect(value.timezone).toBeTruthy();
    expect(newFormValue('', false).mode).toBe('Watch');
  });

  it('builds the create request', () => {
    const value: SectionFormValue = {
      ...newFormValue('  ', true),
      instruction: ' A table of plans ',
      rhythmKind: 'Weekly',
      time: '08:30',
      weekday: 'Friday',
      timezone: 'Europe/Berlin',
      inputs: ['source:s1', `section:${SECTION_2}`],
    };
    expect(createRequestOf(value, true)).toEqual({
      instruction: 'A table of plans',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      rhythm: { kind: 'Weekly', time: '08:30', weekday: 'Friday', timezone: 'Europe/Berlin' },
      addPosition: 'Top',
      inputs: [
        { kind: 'Source', sourceId: 's1' },
        { kind: 'Section', sectionId: SECTION_2 },
      ],
    });
  });

  it('sends only what changed, since a changed instruction, input or mode runs the section', () => {
    const section = testSection({
      inputs: [
        { kind: 'Source', sourceId: 'source-1', name: 'Acme pricing', enabled: true },
        { kind: 'Source', sourceId: 'source-off', name: 'Old page', enabled: false },
      ],
    });
    const base = formValueOf(section);
    expect(base.inputs).toEqual(['source:source-1']);
    expect(updateRequestOf(base, base, section)).toBeNull();
    expect(updateRequestOf(base, { ...base, title: '  ' }, section)).toBeNull();

    expect(
      updateRequestOf(
        base,
        { ...base, changes: 'ApplyAutomatically', rhythmKind: 'Daily' },
        section
      )
    ).toEqual({
      changes: 'ApplyAutomatically',
      rhythm: { kind: 'Daily', time: '09:00', weekday: null, timezone: 'UTC' },
    });
    // `inputs` replaces the list: disabled inputs are sent back as they were.
    expect(
      updateRequestOf(base, { ...base, inputs: ['source:source-1', 'source:source-2'] }, section)
    ).toEqual({
      inputs: [
        { kind: 'Source', sourceId: 'source-1' },
        { kind: 'Source', sourceId: 'source-2' },
        { kind: 'Source', sourceId: 'source-off', enabled: false },
      ],
    });
    // Their order says which one counts when they disagree.
    const both = { ...base, inputs: ['source:source-1', 'source:source-2'] };
    expect(
      updateRequestOf(both, { ...both, inputs: ['source:source-2', 'source:source-1'] }, section)
        ?.inputs?.[0]
    ).toEqual({ kind: 'Source', sourceId: 'source-2' });
    expect(updateRequestOf(base, { ...base, instruction: 'Only the plans' }, section)).toEqual({
      instruction: 'Only the plans',
    });
  });

  it('keeps the section’s own AI model, and an empty one goes back to the default (C51)', () => {
    expect(
      createRequestOf({ ...newFormValue('Plans', true), model: 'gemini-4-neon' }, true)
    ).toMatchObject({ model: 'gemini-4-neon' });
    expect(createRequestOf(newFormValue('Plans', true), true)).not.toHaveProperty('model');

    const section = testSection({ model: 'gemini-4-neon' });
    const base = formValueOf(section);
    expect(base.model).toBe('gemini-4-neon');
    expect(updateRequestOf(base, { ...base, model: '' }, section)).toEqual({ model: '' });
    expect(formValueOf(testSection()).model).toBe('');
  });

  it("never sends back another member's change (compared with the snapshot, not the polled section)", () => {
    const opened = testSection({ instruction: 'Old instruction' });
    const base = formValueOf(opened);
    // Someone else changes the instruction; this reader changes only the rhythm.
    const polled = testSection({ instruction: 'Their new instruction' });
    const mine = { ...base, rhythmKind: 'Daily' as const };
    expect(updateRequestOf(base, mine, polled)).toEqual({
      rhythm: { kind: 'Daily', time: '09:00', weekday: null, timezone: 'UTC' },
    });

    // After the poll, untouched fields show the new values and the touched one keeps the reader's.
    const next = rebase(base, mine, polled);
    expect(next.value.instruction).toBe('Their new instruction');
    expect(next.value.rhythmKind).toBe('Daily');
    expect(updateRequestOf(next.base, next.value, polled)).toEqual({
      rhythm: { kind: 'Daily', time: '09:00', weekday: null, timezone: 'UTC' },
    });
    // Nothing touched: nothing to save, however the section changed.
    const untouched = rebase(base, base, polled);
    expect(updateRequestOf(untouched.base, untouched.value, polled)).toBeNull();
  });

  it("without AI, never sends an Add new items section an instruction (it couldn't run)", () => {
    const value = {
      ...newFormValue('', false),
      instruction: 'One line each',
      mode: 'AddItems' as const,
    };
    expect(createRequestOf(value, false)).not.toHaveProperty('instruction');
    expect(createRequestOf(value, true)).toMatchObject({ instruction: 'One line each' });
    expect(createRequestOf({ ...value, mode: 'Watch' }, false)).toMatchObject({
      instruction: 'One line each',
    });

    const section = testSection({ mode: 'Watch', instruction: '' });
    const base = formValueOf(section);
    expect(
      updateRequestOf(
        base,
        { ...base, mode: 'AddItems', instruction: 'Typed in Watch' },
        section,
        false
      )
    ).toEqual({ mode: 'AddItems' });

    // A section that holds an instruction, switched to Add new items without AI, loses it so it can run.
    const watching = testSection({ mode: 'Watch', instruction: 'Suggest something' });
    const opened = formValueOf(watching);
    expect(updateRequestOf(opened, { ...opened, mode: 'AddItems' }, watching, false)).toEqual({
      mode: 'AddItems',
      instruction: '',
    });
    // With AI it keeps it; and without AI, saving something else never clears an Add new items section's instruction.
    expect(updateRequestOf(opened, { ...opened, mode: 'AddItems' }, watching, true)).toEqual({
      mode: 'AddItems',
    });
    const items = testSection({ mode: 'AddItems', instruction: 'One line each' });
    const itemsBase = formValueOf(items);
    expect(
      updateRequestOf(itemsBase, { ...itemsBase, addPosition: 'Bottom' }, items, false)
    ).toEqual({ addPosition: 'Bottom' });
  });

  it('finds what would be refused', () => {
    const value = newFormValue('', true);
    expect(formProblem(value)).toBeNull();
    expect(formProblem({ ...value, instruction: 'x'.repeat(2001) })).toContain('2,000');
    expect(formProblem({ ...value, rhythmKind: 'Daily', time: '25:00' })).toContain('time');
    expect(
      formProblem({ ...value, inputs: Array.from({ length: 21 }, (_, i) => `source:${i}`) })
    ).toContain('20');
  });
});

@Component({
  selector: 'app-form-host',
  standalone: true,
  imports: [SectionFormComponent],
  template: `<app-section-form
    [(value)]="value"
    projectId="project-1"
    [sectionId]="sectionId"
    [current]="current()"
    [upstream]="upstream"
  />`,
})
class FormHostComponent {
  readonly value = signal<SectionFormValue>(newFormValue('Pricing', true));
  sectionId: string | null = SECTION;
  readonly current = signal(
    testSection({
      inputs: [
        { kind: 'Source', sourceId: 'source-1', name: 'Acme pricing', enabled: true },
        { kind: 'Source', sourceId: 'elsewhere', name: 'Other project page', enabled: true },
      ],
    }).inputs
  );
  upstream: UpstreamOption[] = [
    { id: SECTION, title: 'Pricing' },
    { id: SECTION_2, title: 'Shipped' },
  ];
}

describe('SectionFormComponent', () => {
  const SOURCES_URL = '/api/workspaces/acme/projects/project-1/sources';

  async function render(ai = true, limits: Record<string, number | null> = {}) {
    TestBed.configureTestingModule({
      imports: [FormHostComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideTestWorkspaces([
          testWorkspace({
            entitlements: { tier: 't', features: ai ? ['ai'] : [], limits, included: true },
          }),
        ]),
      ],
    });
    const fixture = TestBed.createComponent(FormHostComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const settle = async () => {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };
    const element = fixture.nativeElement as HTMLElement;
    const q = <T extends Element = HTMLElement>(id: string) =>
      element.querySelector<T>(`[data-testid="${id}"]`);
    return { fixture, http, settle, element, q, host: fixture.componentInstance };
  }

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("offers the project's sources, the section's others, and the document's other sections", async () => {
    const view = await render();
    view.http
      .expectOne(SOURCES_URL)
      .flush([
        testSource({ id: 'source-1', name: 'Acme pricing' }),
        testSource({ id: 'source-2', name: 'Changelog', connectorType: 'Rss' }),
      ]);
    await view.settle();
    const sources = view.q('section-sources')!.textContent!;
    expect(sources).toContain('Acme pricing');
    expect(sources).toContain('Changelog');
    expect(sources).toContain('Other project page');
    const upstream = view.q('section-upstream')!.textContent!;
    expect(upstream).toContain('Shipped');
    expect(upstream).not.toContain('Pricing');

    view.q<HTMLInputElement>('section-input-source:source-2')!.click();
    view.q<HTMLInputElement>(`section-input-section:${SECTION_2}`)!.click();
    await view.settle();
    expect(view.host.value().inputs).toEqual(['source:source-2', `section:${SECTION_2}`]);
    expect(view.q('section-first-source')).toBeNull();

    // With two sources, one of them counts when they disagree: the first chosen, until someone says otherwise.
    view.q<HTMLInputElement>('section-input-source:source-1')!.click();
    await view.settle();
    const first = view.q<HTMLSelectElement>('section-first-source')!;
    expect([...first.options].map((o) => o.text)).toEqual(['Changelog', 'Acme pricing']);
    expect(first.value).toBe('source:source-2');
    first.value = 'source:source-1';
    first.dispatchEvent(new Event('change'));
    await view.settle();
    expect(first.value).toBe('source:source-1');
    expect(view.host.value().inputs).toEqual([
      'source:source-1',
      'source:source-2',
      `section:${SECTION_2}`,
    ]);

    view.q<HTMLInputElement>('section-input-source:source-1')!.click();
    view.q<HTMLInputElement>('section-input-source:source-2')!.click();
    await view.settle();
    expect(view.host.value().inputs).toEqual([`section:${SECTION_2}`]);
  });

  it('turns a pasted address into a web page source that the section reads', async () => {
    const view = await render(true, { min_check_interval: 60 });
    view.host.current.set([]);
    view.http.expectOne(SOURCES_URL).flush([]);
    await view.settle();
    expect(view.q('section-no-sources')).not.toBeNull();

    const url = view.q<HTMLInputElement>('section-url')!;
    url.value = 'ftp://acme.example';
    url.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('section-add-url')!.click();
    await view.settle();
    expect(view.q('section-url-error')!.textContent).toContain('https://');

    url.value = 'https://acme.example/pricing';
    url.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('section-add-url')!.click();
    await view.settle();
    const request = view.http.expectOne({ method: 'POST', url: SOURCES_URL });
    expect(request.request.body).toEqual({
      connectorType: 'WebPage',
      name: 'acme.example/pricing',
      connectionConfig: JSON.stringify({ url: 'https://acme.example/pricing' }),
      checkInterval: 'Daily',
    });
    request.flush(testSource({ id: 'new-page', name: 'acme.example/pricing' }));
    await view.settle();
    expect(view.host.value().inputs).toEqual(['source:new-page']);
    expect(view.q('section-source-added')!.textContent).toContain('Added acme.example/pricing.');
    expect(view.q('section-sources')!.textContent).toContain('acme.example/pricing');
    // It is read at once: how it starts, or why it can't be read, shows before the section is made.
    view.http.expectOne({ method: 'POST', url: `${SOURCES_URL}/new-page/check` }).flush({});
    const answer = async (source: Partial<Source>) => {
      const one = await vi.waitFor(() => view.http.expectOne(`${SOURCES_URL}/new-page`), 4000);
      one.flush(testSource({ id: 'new-page', name: 'acme.example/pricing', ...source }));
      await view.settle();
      return view.q('section-source-added')!.textContent!;
    };
    expect(await answer({ lastFetchedAtUtc: null })).toContain('Reading it…');
    expect(await answer({ preview: 'Team costs $15.' })).toContain('Team costs $15.');
    view.http.verify();
  });

  it('picks an existing web page source instead of adding the same address twice', async () => {
    const view = await render();
    view.http.expectOne(SOURCES_URL).flush([
      testSource({
        id: 'page',
        connectionConfig: JSON.stringify({ url: 'https://acme.example/pricing' }),
      }),
    ]);
    await view.settle();
    const url = view.q<HTMLInputElement>('section-url')!;
    url.value = 'https://acme.example/pricing';
    url.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('section-add-url')!.click();
    await view.settle();
    view.http.expectNone({ method: 'POST', url: SOURCES_URL });
    expect(view.host.value().inputs).toEqual(['source:page']);
  });

  it('opens the full add-source form for other kinds of source, with the focus in it; Escape closes only it', async () => {
    const view = await render();
    view.http.expectOne(SOURCES_URL).flush([]);
    await view.settle();
    view.q<HTMLButtonElement>('section-more-sources')!.click();
    await view.settle();
    // The add-source form reads the connector catalog and the project's connected accounts.
    flushSourcesSetup(view.http);
    await view.settle();
    await new Promise((r) => setTimeout(r, 0));
    const dialog = view.q('section-source-dialog')!;
    expect(dialog.querySelector('app-add-source-form')).not.toBeNull();
    expect(dialog.contains(document.activeElement)).toBe(true);

    const escape = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    document.activeElement!.dispatchEvent(escape);
    await view.settle();
    expect(view.q('section-source-dialog')).toBeNull();
    // The popover or dialog under it leaves a key alone that was used.
    expect(escape.defaultPrevented).toBe(true);
  });

  it('changes mode, changes, rhythm and where new items go', async () => {
    const view = await render();
    view.http.expectOne(SOURCES_URL).flush([]);
    await view.settle();
    expect(view.q('section-position-Top')).toBeNull();
    view.q<HTMLButtonElement>('section-mode-AddItems')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('section-position-Bottom')!.click();
    view.q<HTMLButtonElement>('section-changes-ApplyAutomatically')!.click();
    view.q<HTMLButtonElement>('section-rhythm-Weekly')!.click();
    await view.settle();
    const weekday = view.q<HTMLSelectElement>('rhythm-weekday')!;
    weekday.value = 'Friday';
    weekday.dispatchEvent(new Event('change'));
    const time = view.q<HTMLInputElement>('rhythm-time')!;
    time.value = '07:15';
    time.dispatchEvent(new Event('input'));
    const zone = view.q<HTMLSelectElement>('rhythm-timezone')!;
    zone.value = 'UTC';
    zone.dispatchEvent(new Event('change'));
    await view.settle();
    expect(view.host.value()).toMatchObject({
      mode: 'AddItems',
      addPosition: 'Bottom',
      changes: 'ApplyAutomatically',
      rhythmKind: 'Weekly',
      weekday: 'Friday',
      time: '07:15',
      timezone: 'UTC',
    });

    // Watch never edits, so it has no changes setting.
    view.q<HTMLButtonElement>('section-mode-Watch')!.click();
    await view.settle();
    expect(view.q('section-changes-AskFirst')).toBeNull();
  });

  it('turns Keep current off without AI', async () => {
    const view = await render(false);
    view.http.expectOne(SOURCES_URL).flush([]);
    await view.settle();
    expect(view.q<HTMLButtonElement>('section-mode-KeepCurrent')!.disabled).toBe(true);
    expect(view.q('section-no-ai')).not.toBeNull();
  });

  it('says when the sources can’t be loaded, in place only (no toast)', async () => {
    const view = await render();
    const request = view.http.expectOne(SOURCES_URL);
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush({}, { status: 500, statusText: 'Server Error' });
    await view.settle();
    expect(view.q('section-sources-error')).not.toBeNull();
  });
});
