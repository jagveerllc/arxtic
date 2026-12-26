import { Component, afterNextRender } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { InstanceLink } from '@jagveerllc/platform/config';
import { provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { REVIEW_POLL_MS } from '@/features/changes/review.store';
import { testDocument, testProject } from '@/features/projects/testing';
import type { Workspace } from '@jagveerllc/platform/shell';
import { MainLayoutComponent } from './main-layout';

@Component({ standalone: true, template: '<p data-testid="page">page</p>' })
class PageStub {}

/** A page that puts focus somewhere itself once it's shown (like a search box). */
@Component({ standalone: true, template: '<input data-testid="page-input" />' })
class FocusingPageStub {
  constructor() {
    afterNextRender(() =>
      (document.querySelector('[data-testid="page-input"]') as HTMLInputElement).focus()
    );
  }
}

const PROJECTS_URL = '/api/workspaces/acme/projects';

interface Options {
  signedIn?: boolean;
  links?: InstanceLink[];
  workspace?: Partial<Workspace>;
  /** No workspace at all (a guest whose only access is shares). */
  noWorkspaces?: boolean;
  pollMs?: number;
}

async function render({
  signedIn = true,
  links = [],
  workspace = {},
  noWorkspaces = false,
  pollMs = 60_000,
}: Options = {}) {
  const stub = new StubAuthProvider();
  if (signedIn) {
    stub.signIn({ name: 'Ada Lovelace' });
  }
  TestBed.configureTestingModule({
    imports: [MainLayoutComponent],
    providers: [
      provideRouter([
        {
          path: 'w/:slug',
          children: [
            { path: '', component: PageStub },
            { path: 'd/:docId', component: PageStub, data: { layout: 'full' } },
            { path: 'search', component: FocusingPageStub },
          ],
        },
      ]),
      provideSettings({}, {}, links),
      provideStubAuth(stub),
      provideHttpClient(),
      provideHttpClientTesting(),
      { provide: REVIEW_POLL_MS, useValue: pollMs },
      provideTestWorkspaces(
        noWorkspaces
          ? []
          : [
              testWorkspace({ slug: 'ada', name: 'Ada', kind: 'Personal' }),
              testWorkspace({ externalId: 'ws_acme', ...workspace }),
            ],
        noWorkspaces ? undefined : 'acme'
      ),
    ],
  });
  const fixture = TestBed.createComponent(MainLayoutComponent);
  fixture.detectChanges();
  await fixture.whenStable();
  const element = fixture.nativeElement as HTMLElement;
  const http = TestBed.inject(HttpTestingController);

  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const buttonWithText = (text: string) =>
    Array.from(element.querySelectorAll('button')).find((b) => b.textContent?.includes(text));
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };

  return {
    fixture,
    component: fixture.componentInstance,
    element,
    http,
    find,
    buttonWithText,
    settle,
    /** Answers the sidebar's project list. */
    flushProjects: async (projects = [testProject()]) => {
      http.expectOne(PROJECTS_URL).flush(projects);
      await settle();
    },
    openUserMenu: async () => {
      find<HTMLButtonElement>('user-menu')!.click();
      await settle();
    },
    navigate: async (url: string) => {
      await TestBed.inject(Router).navigateByUrl(url);
      await settle();
    },
  };
}

describe('MainLayoutComponent', () => {
  beforeEach(() => localStorage.removeItem('arxtic.sidebarCollapsed'));

  describe('sidebar', () => {
    it("says that the projects couldn't be loaded, and tries again", async () => {
      const view = await render();
      view.http.expectOne(PROJECTS_URL).flush(null, { status: 503, statusText: 'Unavailable' });
      await view.settle();
      expect(view.element.textContent).toContain('Projects couldn’t be loaded.');
      expect(view.element.textContent).not.toContain('No projects yet');

      view.buttonWithText('Try again')!.click();
      await view.flushProjects([testProject({ name: 'Payments' })]);
      expect(view.element.textContent).toContain('Payments');
      expect(view.element.textContent).not.toContain('couldn’t be loaded');
    });

    it("shows the workspace switcher and the current workspace's pages", async () => {
      const view = await render();
      await view.flushProjects();

      expect(
        view.element.querySelector('[data-testid="current-workspace"]')?.textContent
      ).toContain('Acme');
      for (const page of [
        '/w/acme',
        '/w/acme/ask',
        '/w/acme/search',
        '/w/acme/sources',
        '/w/acme/templates',
        '/w/acme/trash',
        '/w/acme/projects',
      ]) {
        expect(view.element.querySelectorAll(`a[href="${page}"]`).length, page).toBe(1);
      }
    });

    it('has Shared with me and the inbox across workspaces', async () => {
      const view = await render();
      await view.flushProjects();

      expect(view.find('nav-shared')!.getAttribute('href')).toBe('/shared');
      expect(view.find('nav-notifications')!.getAttribute('href')).toBe('/notifications');
    });

    it('keeps Shared with me and the inbox for a guest with no workspace', async () => {
      const view = await render({ noWorkspaces: true });

      expect(view.find('nav-shared')).not.toBeNull();
      expect(view.find('nav-notifications')).not.toBeNull();
      expect(view.find('nav-home')).toBeNull();
      expect(view.find('all-projects')).toBeNull();
    });

    describe('numbers', () => {
      const REVIEW_URL = '/api/workspaces/acme/review';
      /** Answers every open request for the sidebar's numbers. */
      const answer = (http: HttpTestingController, count: number, waiting: number | null) => {
        for (const request of http.match('/api/notifications/count')) request.flush({ count });
        for (const request of http.match((r) => r.url === REVIEW_URL)) {
          expect(request.request.params.get('limit')).toBe('0');
          if (waiting === null) request.flush({}, { status: 500, statusText: 'Server Error' });
          else request.flush({ total: waiting, changes: [] });
        }
      };

      it('shows how many changes wait, read again every minute, and how many notifications are new', async () => {
        const view = await render({ pollMs: 100 });
        answer(view.http, 2, 120);
        await view.settle();
        const link = view.find('nav-notifications')!;
        // Named by what it shows: the label and the number, then "new" for screen readers.
        expect(link.getAttribute('aria-label')).toBeNull();
        expect(link.querySelector('.sr-only')!.textContent!.trim()).toBe('new');
        expect(view.find('nav-notifications-count')!.textContent).toContain('2');
        expect(view.find('nav-review')!.getAttribute('href')).toBe('/w/acme/review');
        expect(view.find('nav-review-count')!.textContent).toContain('99+');

        await new Promise((r) => setTimeout(r, 250));
        // A failed one keeps the last number.
        answer(view.http, 2, null);
        await view.settle();
        expect(view.find('nav-review-count')!.textContent).toContain('99+');
        await new Promise((r) => setTimeout(r, 150));
        answer(view.http, 2, 0);
        await view.settle();
        expect(view.find('nav-review-count')).toBeNull();
        view.fixture.destroy();
        view.http.match(() => true);
        await new Promise((r) => setTimeout(r, 250));
        view.http.expectNone((r) => r.url === REVIEW_URL);
      });

      it('shows them as dots in the collapsed rail', async () => {
        localStorage.setItem('arxtic.sidebarCollapsed', '1');
        const view = await render();
        answer(view.http, 1, 3);
        await view.settle();
        expect(view.find('nav-notifications')!.textContent!.trim()).toBe('');
        expect(view.find('nav-notifications')!.getAttribute('title')).toBe('Notifications, 1 new');
        expect(view.find('nav-review')!.getAttribute('aria-label')).toBe('Review, 3 waiting');
      });

      it('has no Review for people who only read', async () => {
        const view = await render({ workspace: { role: 'Viewer' } });
        expect(view.find('nav-review')).toBeNull();
        view.http.expectNone((r) => r.url === REVIEW_URL);
      });
    });

    it("lists the workspace's active projects by name", async () => {
      const view = await render();
      await view.flushProjects([
        testProject({ id: 'p-z', name: 'Zeta' }),
        testProject({ id: 'p-a', name: 'alpha' }),
        testProject({ id: 'p-old', name: 'Old', archivedAt: '2026-10-01T00:00:00Z' }),
      ]);

      const links = Array.from(view.find('sidebar-projects')!.querySelectorAll('a'));
      expect(links.map((a) => a.textContent?.trim())).toEqual(['alpha', 'Zeta']);
      expect(links[0].getAttribute('href')).toBe('/w/acme/projects/p-a');
    });

    it('offers New project to Members and above, not to Viewers', async () => {
      const owner = await render();
      await owner.flushProjects();
      expect(owner.find('sidebar-create-project')).not.toBeNull();
      TestBed.resetTestingModule();

      const viewer = await render({ workspace: { role: 'Viewer' } });
      await viewer.flushProjects();
      expect(viewer.find('sidebar-create-project')).toBeNull();
    });

    it("lists the person's starred documents, eight at most, the rest on Home", async () => {
      const view = await render();
      await view.flushProjects();
      const starred = Array.from({ length: 10 }, (_, i) =>
        testDocument({ id: `s${i}`, title: i === 1 ? '' : `Starred ${i}` })
      );
      view.http.expectOne('/api/workspaces/acme/documents/starred').flush(starred);
      await view.settle();

      const links = Array.from(
        view.find('sidebar-starred')!.querySelectorAll<HTMLAnchorElement>('a')
      );
      expect(links.slice(0, 2).map((a) => a.textContent?.trim())).toEqual([
        'Starred 0',
        'Untitled',
      ]);
      expect(links[0].getAttribute('href')).toBe('/w/acme/d/s0');
      expect(
        view.find('sidebar-starred')!.querySelectorAll('li a[href^="/w/acme/d/"]').length
      ).toBe(8);
      const more = view.find('sidebar-starred-more')!;
      expect(more.textContent).toContain('2 more on Home');
      expect(more.getAttribute('href')).toBe('/w/acme');
    });

    it('has no Starred group until something is starred', async () => {
      const view = await render();
      await view.flushProjects();
      view.http.expectOne('/api/workspaces/acme/documents/starred').flush([]);
      await view.settle();

      expect(view.find('sidebar-starred')).toBeNull();
      expect(view.find('sidebar-projects')).not.toBeNull();
    });

    it("doesn't load projects when the workspace's plan doesn't include the app", async () => {
      const view = await render({
        workspace: { entitlements: { tier: 'free', features: [], limits: {}, included: false } },
      });

      view.http.expectNone(PROJECTS_URL);
      view.http.expectNone('/api/workspaces/acme/documents/starred');
      expect(view.find('sidebar-projects')?.textContent).toContain('No projects yet');
    });
  });

  describe('collapsing', () => {
    it('collapses to a rail of icons and remembers it', async () => {
      const view = await render();
      await view.flushProjects();

      view.find<HTMLButtonElement>('toggle-sidebar')!.click();
      await view.settle();

      expect(view.find('sidebar')!.getAttribute('data-collapsed')).toBe('true');
      expect(view.find('sidebar')!.className).toContain('lg:w-16');
      expect(view.find('nav-home')!.getAttribute('aria-label')).toBe('Home');
      expect(view.find('nav-home')!.textContent?.trim()).toBe('');
      expect(view.find('current-workspace')).toBeNull();
      expect(view.find('workspace-badge')?.getAttribute('title')).toBe('Acme');
      expect(localStorage.getItem('arxtic.sidebarCollapsed')).toBe('1');
    });

    it('starts collapsed when it was left collapsed', async () => {
      localStorage.setItem('arxtic.sidebarCollapsed', '1');
      const view = await render();
      await view.flushProjects();

      expect(view.find('sidebar')!.getAttribute('data-collapsed')).toBe('true');
    });
  });

  describe('full layout', () => {
    it('collapses the sidebar and drops the footer on a full-layout page, and restores both after', async () => {
      const view = await render();
      await view.flushProjects();

      await view.navigate('/w/acme/d/doc-1');
      expect(view.element.querySelector('main')!.getAttribute('data-layout')).toBe('full');
      expect(view.find('sidebar')!.getAttribute('data-collapsed')).toBe('true');
      expect(view.element.querySelector('footer')).toBeNull();
      expect(view.find('page')).not.toBeNull();

      await view.navigate('/w/acme');
      expect(view.element.querySelector('main')!.getAttribute('data-layout')).toBe('page');
      expect(view.find('sidebar')!.getAttribute('data-collapsed')).toBe('false');
      expect(view.element.querySelector('footer')).not.toBeNull();
    });

    it('expands there on request without changing the remembered choice', async () => {
      const view = await render();
      await view.flushProjects();
      await view.navigate('/w/acme/d/doc-1');

      view.find<HTMLButtonElement>('toggle-sidebar')!.click();
      await view.settle();

      expect(view.find('sidebar')!.getAttribute('data-collapsed')).toBe('false');
      expect(localStorage.getItem('arxtic.sidebarCollapsed')).toBeNull();
    });
  });

  describe('phone drawer', () => {
    it('opens search and commands from the top bar', async () => {
      const view = await render();
      await view.flushProjects();

      const button = view.find<HTMLButtonElement>('open-palette')!;
      expect(button.getAttribute('aria-label')).toBe('Search and commands');
      button.click();
      await view.settle();
      view.http.expectOne((r) => r.url === '/api/workspaces/acme/documents/recent').flush([]);
      view.http.expectOne('/api/workspaces/acme/documents/starred').flush([]);
      await view.settle();
      expect(view.find('command-palette')).not.toBeNull();
      view
        .find<HTMLInputElement>('palette-input')!
        .dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await view.settle();
      expect(view.find('command-palette')).toBeNull();
    });

    it('opens from the top bar and closes on the backdrop, Escape and navigation', async () => {
      const view = await render();
      await view.flushProjects();

      expect(view.find('sidebar')!.className).toContain('-translate-x-full');
      view.find<HTMLButtonElement>('open-drawer')!.click();
      await view.settle();
      expect(view.component.drawerOpen()).toBe(true);
      expect(view.find('sidebar')!.className).toContain('translate-none');

      view.find<HTMLElement>('drawer-backdrop')!.click();
      await view.settle();
      expect(view.component.drawerOpen()).toBe(false);

      view.component.drawerOpen.set(true);
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
      await view.settle();
      expect(view.component.drawerOpen()).toBe(false);

      view.component.drawerOpen.set(true);
      await view.navigate('/w/acme/d/doc-2');
      expect(view.component.drawerOpen()).toBe(false);
    });

    it('is a modal dialog while open on a narrow screen, with the page behind it inert', async () => {
      const view = await render();
      await view.flushProjects();
      view.component.wide.set(false);
      await view.settle();

      const sidebar = view.find('sidebar')!;
      expect(sidebar.getAttribute('role')).toBeNull();
      expect(view.find('content')!.hasAttribute('inert')).toBe(false);

      view.find<HTMLButtonElement>('open-drawer')!.click();
      await view.settle();
      expect(sidebar.getAttribute('role')).toBe('dialog');
      expect(sidebar.getAttribute('aria-modal')).toBe('true');
      expect(sidebar.getAttribute('aria-label')).toBe('Menu');
      expect(sidebar.hasAttribute('inert')).toBe(false);
      expect(view.find('content')!.hasAttribute('inert')).toBe(true);

      view.find<HTMLButtonElement>('close-drawer')!.click();
      await view.settle();
      expect(sidebar.getAttribute('role')).toBeNull();
      expect(sidebar.getAttribute('aria-label')).toBe('Sidebar');
      expect(view.find('content')!.hasAttribute('inert')).toBe(false);
    });

    it('is no dialog on a wide screen, and leaves the page alone', async () => {
      const view = await render();
      await view.flushProjects();
      view.component.drawerOpen.set(true);
      await view.settle();

      expect(view.find('sidebar')!.getAttribute('role')).toBeNull();
      expect(view.find('content')!.hasAttribute('inert')).toBe(false);
    });

    it('moves focus to its close button when it opens', async () => {
      const view = await render();
      await view.flushProjects();
      view.component.wide.set(false);
      await view.settle();

      view.find<HTMLButtonElement>('open-drawer')!.focus();
      view.find<HTMLButtonElement>('open-drawer')!.click();
      await view.settle();

      expect(document.activeElement).toBe(view.find('close-drawer'));
    });

    for (const [how, close] of [
      [
        'the close button',
        (view: Awaited<ReturnType<typeof render>>) =>
          view.find<HTMLButtonElement>('close-drawer')!.click(),
      ],
      [
        'the backdrop',
        (view: Awaited<ReturnType<typeof render>>) =>
          view.find<HTMLElement>('drawer-backdrop')!.click(),
      ],
      ['Escape', () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))],
    ] as const) {
      it(`gives focus back to the menu button when closed with ${how}`, async () => {
        const view = await render();
        await view.flushProjects();
        view.component.wide.set(false);
        await view.settle();
        view.find<HTMLButtonElement>('open-drawer')!.click();
        await view.settle();
        expect(document.activeElement).toBe(view.find('close-drawer'));

        close(view);
        await view.settle();

        expect(view.component.drawerOpen()).toBe(false);
        expect(document.activeElement).toBe(view.find('open-drawer'));
      });
    }

    it('gives focus back to the menu button after following a link in it', async () => {
      const view = await render();
      await view.flushProjects();
      view.component.wide.set(false);
      await view.settle();
      view.find<HTMLButtonElement>('open-drawer')!.click();
      await view.settle();

      view.find<HTMLAnchorElement>('nav-templates')!.focus();
      await view.navigate('/w/acme/d/doc-1');
      await view.settle();

      expect(view.component.drawerOpen()).toBe(false);
      expect(document.activeElement).toBe(view.find('open-drawer'));
    });

    it('leaves focus where the new page put it after a navigation', async () => {
      const view = await render();
      await view.flushProjects();
      view.component.wide.set(false);
      await view.settle();
      view.find<HTMLButtonElement>('open-drawer')!.click();
      await view.settle();

      view.find<HTMLAnchorElement>('nav-search')!.focus();
      await view.navigate('/w/acme/search');
      await view.settle();

      expect(document.activeElement).toBe(view.find('page-input'));
    });

    it("doesn't move focus on Escape when the drawer is closed", async () => {
      const view = await render();
      await view.flushProjects();
      view.component.wide.set(false);
      await view.settle();
      const elsewhere = view.element.querySelector<HTMLAnchorElement>('header a')!;
      elsewhere.focus();

      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
      await view.settle();

      expect(document.activeElement).toBe(elsewhere);
    });

    it('is inert while closed on a narrow screen', async () => {
      const view = await render();
      await view.flushProjects();
      view.component.wide.set(false);
      await view.settle();

      expect(view.find('sidebar')!.hasAttribute('inert')).toBe(true);
      expect(view.find('close-drawer')).not.toBeNull();

      view.component.drawerOpen.set(true);
      await view.settle();
      expect(view.find('sidebar')!.hasAttribute('inert')).toBe(false);
    });
  });

  describe('signed out', () => {
    it('shows no sidebar', async () => {
      const view = await render({ signedIn: false });

      expect(view.find('sidebar')).toBeNull();
      expect(view.find('open-drawer')).toBeNull();
    });
  });

  describe('footer', () => {
    it("has the instance's links", async () => {
      const view = await render({
        links: [{ label: 'Privacy', url: 'https://example.com/privacy', key: 'privacy' }],
      });
      await view.flushProjects();
      const footer = view.element.querySelector('footer')!;

      expect(footer.querySelector('a[href="https://example.com/privacy"]')!.textContent).toContain(
        'Privacy'
      );
    });
  });
});
