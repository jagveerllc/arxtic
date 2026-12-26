import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Palette } from '@jagveerllc/platform/palette';
import { provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import type { AppSettings } from '@/core/config';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocument, testProject } from '@/features/projects/testing';
import type { Workspace } from '@jagveerllc/platform/shell';
import type { SearchHit } from '@/api/documents';
import { clearTranslations } from '@angular/localize';
import { startLanguage } from '@jagveerllc/platform/i18n';
import { testConfig } from '@jagveerllc/platform/testing';
import { PaletteComponent, looksLikeQuestion } from './palette';

@Component({ standalone: true, template: '<p>page</p>' })
class PageStub {}

const BASE = '/api/workspaces/acme';

interface Options {
  workspace?: Partial<Workspace>;
  settings?: Partial<AppSettings>;
}

async function render({ workspace = {}, settings }: Options = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([{ path: '**', component: PageStub }]),
      provideSettings(settings),
      provideStubAuth(new StubAuthProvider().signIn()),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideTestWorkspaces(
        [
          testWorkspace(workspace),
          testWorkspace({ id: 'ws-2', slug: 'ada', name: 'Ada', kind: 'Personal' }),
        ],
        'acme'
      ),
    ],
  });
  const fixture = TestBed.createComponent(PaletteComponent);
  const http = TestBed.inject(HttpTestingController);
  const router = TestBed.inject(Router);
  const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
  const sidebar = vi.fn();
  fixture.componentInstance.toggleSidebar.subscribe(sidebar);
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();

  const find = <T extends HTMLElement = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const input = () => find<HTMLInputElement>('palette-input')!;
  const options = () =>
    Array.from(element.querySelectorAll<HTMLElement>('[data-testid="palette-option"]'));
  const labels = () => options().map((o) => o.querySelector('span')!.textContent!.trim());
  const groups = () =>
    Array.from(element.querySelectorAll('[role="group"] > .menu-label')).map((g) =>
      g.textContent!.trim()
    );
  const active = () => {
    const id = input().getAttribute('aria-activedescendant');
    return id ? element.querySelector<HTMLElement>(`#${id}`) : null;
  };
  const press = async (
    key: string,
    init: KeyboardEventInit = {},
    target: EventTarget = document.body
  ) => {
    target.dispatchEvent(
      new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init })
    );
    await settle();
  };
  const type = async (text: string) => {
    input().value = text;
    input().dispatchEvent(new Event('input'));
    await settle();
    await new Promise((resolve) => setTimeout(resolve, 200));
    await settle();
  };
  /** Opens with Ctrl+K and answers what opening asks for. */
  const open = async (recent = [testDocument({ id: 'd1', title: 'Pricing brief' })]) => {
    await press('k', { ctrlKey: true });
    http.expectOne((r) => r.url === `${BASE}/documents/recent`).flush(recent);
    // Projects and stars load once; the documents opened last on every opening.
    for (const request of http.match(`${BASE}/projects`))
      request.flush([testProject({ id: 'project-1', name: 'Payments' })]);
    for (const request of http.match(`${BASE}/documents/starred`)) request.flush([]);
    await settle();
  };
  /** Answers the title and text lookups for a query. */
  const answer = async (query: string, titles = [testDocument()], text: SearchHit[] = []) => {
    const list = http.expectOne(
      (r) =>
        r.url === `${BASE}/documents` &&
        r.params.get('q') === query &&
        r.params.get('limit') === '200'
    );
    const search = http.expectOne((r) => r.url === `${BASE}/search` && r.params.get('q') === query);
    list.flush(titles);
    search.flush({ hits: text, corrected: null });
    await settle();
  };

  return {
    fixture,
    element,
    http,
    navigate,
    sidebar,
    settle,
    find,
    input,
    options,
    labels,
    groups,
    active,
    press,
    type,
    open,
    answer,
  };
}

describe('PaletteComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    TestBed.inject(Palette).close();
  });

  it('shows the documents opened last, what the person can do, and the pages', async () => {
    const view = await render();
    await view.open();

    expect(view.groups()).toEqual(['Recent', 'Actions', 'Go to', 'Help']);
    expect(view.labels()).toEqual([
      'Pricing brief',
      'New document',
      'Import a document',
      'New project',
      'Toggle sidebar',
      'Home',
      'Review',
      'Ask',
      'Search',
      'Sources',
      'Templates',
      'Trash',
      'Shared with me',
      'Notifications',
      'Projects',
      'Health',
      'Keyboard shortcuts',
    ]);
    view.options()[0].click();
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'd1'], {
      queryParams: undefined,
    });
  });

  it('finds documents by title and by text, projects and pages', async () => {
    const view = await render();
    await view.open();

    await view.type('pa');
    await view.answer(
      'pa',
      [
        testDocument({ id: 'd2', title: 'Old notes on pay' }),
        testDocument({ id: 'd3', title: 'Payment terms' }),
      ],
      [
        {
          documentId: 'd3',
          projectId: 'project-1',
          title: 'Payment terms',
          snippetHtml: 'x',
          updatedAt: '2026-10-31T00:00:00Z',
        },
        {
          documentId: 'd4',
          projectId: 'project-1',
          title: 'Launch plan',
          snippetHtml: 'We <mark>pa</mark>use in May',
          updatedAt: '2026-10-31T00:00:00Z',
        },
      ]
    );

    // "pa" is also in Sources' "pages", "workspace" (Settings), New document's "page" and the sidebar's "expand".
    expect(view.groups()).toEqual([
      'Documents',
      'Projects',
      'Actions',
      'Go to',
      'Mentioned in',
      'More',
    ]);
    // A title that starts with the query comes first; a document found by its title isn't listed again.
    expect(view.labels().slice(0, 2)).toEqual(['Payment terms', 'Old notes on pay']);
    expect(view.labels()).toContain('Payments');
    expect(view.labels().filter((l) => l === 'Payment terms').length).toBe(1);
    const mention = view.options().find((o) => o.dataset['key'] === 'text:d4')!;
    expect(mention.textContent).toContain('We pause in May');
    expect(view.labels()).toContain('Search documents for “pa”');

    await view.type('trash');
    await view.answer('trash', []);
    expect(view.labels()[0]).toBe('Trash');
    await view.press('Enter', {}, view.input());
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'trash'], {
      queryParams: undefined,
    });
  });

  it('puts Ask your workspace first for a question, and asks it on the Ask page', async () => {
    const view = await render();
    await view.open();

    await view.type('how do refunds work?');
    await view.answer('how do refunds work?', []);
    expect(view.groups()[0]).toBe('Ask');
    expect(view.active()!.textContent).toContain('Ask your workspace: “how do refunds work?”');
    await view.press('Enter', {}, view.input());
    expect(view.navigate).toHaveBeenCalledWith(['/w', 'acme', 'ask'], {
      queryParams: { q: 'how do refunds work?', ask: '1' },
    });
  });

  it('offers Ask last for a plain search, and not at all when answers are off', async () => {
    const view = await render({ settings: { answers: false } });
    await view.open();
    expect(view.labels()).not.toContain('Ask');

    await view.type('pricing');
    await view.answer('pricing', []);
    expect(view.options().some((o) => o.dataset['key'] === 'ask')).toBe(false);
    expect(view.labels().at(-1)).toBe('Search documents for “pricing”');
  });

  it('leaves Viewers the pages and documents, without New, Import or Ask', async () => {
    const view = await render({ workspace: { role: 'Viewer' } });
    await view.open();

    expect(view.labels()).not.toContain('New document');
    expect(view.labels()).not.toContain('Import a document');
    expect(view.labels()).not.toContain('New project');
    expect(view.labels()).not.toContain('Ask');
    expect(view.labels()).toContain('Pricing brief');
    expect(view.labels()).toContain('Keyboard shortcuts');
  });

  it('shows the starred documents when nothing was opened yet', async () => {
    const view = await render();
    await view.press('k', { ctrlKey: true });
    view.http.expectOne((r) => r.url === `${BASE}/documents/recent`).flush([]);
    view.http.expectOne(`${BASE}/projects`).flush([testProject()]);
    view.http
      .expectOne(`${BASE}/documents/starred`)
      .flush([testDocument({ id: 's1', title: 'Starred plan' })]);
    await view.settle();

    expect(view.groups()[0]).toBe('Starred');
    expect(view.labels()[0]).toBe('Starred plan');
  });

  it('opens New document in a dialog of its own', async () => {
    const view = await render();
    await view.open();

    view
      .options()
      .find((o) => o.dataset['key'] === 'new-document')!
      .click();
    await view.settle();
    await view.settle();
    expect(view.find('command-palette')).toBeNull();
    expect(view.element.querySelector('[role="dialog"] h2')!.textContent).toContain('New document');
  });

  it('toggles the sidebar and shows the shortcuts', async () => {
    const view = await render();
    await view.open();
    view
      .options()
      .find((o) => o.dataset['key'] === 'toggle-sidebar')!
      .click();
    await view.settle();
    expect(view.sidebar).toHaveBeenCalledTimes(1);

    await view.open();
    view
      .options()
      .find((o) => o.dataset['key'] === 'shortcuts')!
      .click();
    await view.settle();
    expect(view.find('shortcuts-dialog')).not.toBeNull();
  });

  it('says when a kind of result could not be loaded', async () => {
    const view = await render();
    await view.open();

    await view.type('zzqx');
    view.http
      .expectOne((r) => r.url === `${BASE}/documents` && r.params.get('q') === 'zzqx')
      .flush('no', { status: 500, statusText: 'Error' });
    view.http.expectOne((r) => r.url === `${BASE}/search`).flush({ hits: [], corrected: null });
    await view.settle();

    expect(view.labels()).toEqual(['Search documents for “zzqx”', 'Ask your workspace: “zzqx”']);
    expect(view.element.textContent).toContain("Some results couldn't be loaded.");
  });

  it('in German, shows German names and still finds pages and actions by their English ones', async () => {
    const instance = { ...testConfig().customization.instance, supportedLocales: ['de'] };
    await startLanguage({ instance }, { de: () => import('../../../locale/messages.de.json') });
    try {
      const view = await render();
      await view.open();
      expect(view.groups()).toEqual(['Zuletzt geöffnet', 'Aktionen', 'Gehe zu', 'Hilfe']);
      expect(view.labels()).toEqual(
        expect.arrayContaining(['Neues Dokument', 'Papierkorb', 'Startseite'])
      );

      await view.type('trash');
      await view.answer('trash', []);
      expect(view.labels()[0]).toBe('Papierkorb');

      await view.type('papier');
      await view.answer('papier', []);
      expect(view.labels()[0]).toBe('Papierkorb');
      expect(view.labels()).toContain('Dokumente nach „papier“ durchsuchen');
    } finally {
      clearTranslations();
      await startLanguage({ instance: { ...instance, supportedLocales: [] } }, {});
    }
  });
});

describe('looksLikeQuestion', () => {
  it.each([
    ['how do refunds work', true],
    ['What did we decide about pricing', true],
    ['pricing?', true],
    ['?', false],
    ['how to', false],
    ['pricing', false],
    ['roadmap q3', false],
    ['showcase ideas', false],
  ])('reads %j as a question: %s', (query, question) => {
    expect(looksLikeQuestion(query)).toBe(question);
  });
});
