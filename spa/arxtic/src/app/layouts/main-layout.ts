import {
  Component,
  DOCUMENT,
  DestroyRef,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  effect,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router, RouterLink, RouterOutlet } from '@angular/router';
import { AuthService } from '@jagveerllc/platform/auth';
import { AppLogo } from '@jagveerllc/platform/config';
import { Palette, PaletteButton } from '@jagveerllc/platform/palette';
import {
  HomeScreenSuggestion,
  InstanceFooter,
  keepWorkspace,
  pageLayout,
} from '@jagveerllc/platform/shell';
import { filter } from 'rxjs';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { PaletteComponent } from '@/features/palette/palette';
import { SidebarComponent } from './sidebar';

const COLLAPSED_KEY = 'arxtic.sidebarCollapsed';
/** Tailwind's `lg`: the sidebar is a column from here up and a drawer below. */
const WIDE_QUERY = '(min-width: 64rem)';

/**
 * The app shell: a left sidebar (collapsible to a rail of icons; a drawer on phones, opened from a top bar), the page
 * and a one-line footer. Pages bring their own padding (`.page`). A route with `data: { layout: 'full' }` (the
 * editor) gets the whole area: the sidebar starts collapsed and there is no footer.
 *
 * The open phone drawer is modal: a labelled dialog, with the rest of the page inert. Opening it focuses its close
 * button; closing it gives focus back to the menu button that opened it.
 */
@Component({
  selector: 'app-main-layout',
  standalone: true,
  imports: [
    AppLogo,
    HomeScreenSuggestion,
    InstanceFooter,
    RouterOutlet,
    RouterLink,
    SidebarComponent,
    PaletteButton,
    PaletteComponent,
  ],
  host: {
    class: 'flex min-h-screen',
    '(document:keydown.escape)': 'closeMenus()',
  },
  template: `
    <a
      href="#main-content"
      class="skip-link btn btn-primary"
      (click)="$event.preventDefault(); main.focus()"
      [attr.inert]="drawerModal() ? '' : null"
      i18n
      >Skip to content</a
    >
    @if (auth.isAuthenticated()) {
      @if (drawerOpen()) {
        <div
          class="fixed inset-0 z-50 animate-fade bg-black/60 lg:hidden"
          (click)="closeDrawer()"
          aria-hidden="true"
          data-testid="drawer-backdrop"
        ></div>
      }
      <aside
        #aside
        id="app-sidebar"
        class="fixed inset-y-0 left-0 z-50 flex w-72 max-w-[85vw] flex-col border-r border-line bg-canvas transition-[translate,width] duration-200 ease-out lg:sticky lg:top-0 lg:z-30 lg:h-screen lg:max-w-none lg:translate-none"
        [class]="asideState()"
        [attr.inert]="!wide() && !drawerOpen() ? '' : null"
        [attr.role]="drawerModal() ? 'dialog' : null"
        [attr.aria-modal]="drawerModal() ? 'true' : null"
        [attr.aria-label]="drawerModal() ? text.menu : text.sidebar"
        data-testid="sidebar"
        [attr.data-collapsed]="collapsed()"
      >
        <app-sidebar
          [collapsed]="collapsed() && wide()"
          [drawer]="!wide()"
          (toggleCollapsed)="toggleCollapsed()"
          (closeDrawer)="closeDrawer()"
        />
      </aside>
      <app-palette (toggleSidebar)="paletteToggledSidebar()" />
    }

    <!-- Behind the open phone drawer, the page can't be reached (Tab, a screen reader's cursor). -->
    <div
      class="flex min-w-0 flex-1 flex-col"
      [attr.inert]="drawerModal() ? '' : null"
      data-testid="content"
    >
      <header class="appbar lg:hidden">
        <div class="appbar-inner">
          @if (auth.isAuthenticated()) {
            <button
              #openButton
              type="button"
              (click)="openDrawer()"
              class="btn btn-ghost btn-icon -ml-2"
              aria-label="Open menu"
              i18n-aria-label
              aria-controls="app-sidebar"
              [attr.aria-expanded]="drawerOpen()"
              data-testid="open-drawer"
            >
              <svg
                fill="none"
                viewBox="0 0 24 24"
                stroke="currentColor"
                stroke-width="1.6"
                aria-hidden="true"
              >
                <path
                  stroke-linecap="round"
                  stroke-linejoin="round"
                  d="M3.75 6.75h16.5M3.75 12h16.5m-16.5 5.25h16.5"
                />
              </svg>
            </button>
          }
          <a routerLink="/" class="appbar-brand" [attr.aria-label]="text.home">
            <app-logo class="size-7" />
            <span>{{ app.name }}</span>
          </a>
          @if (workspaces.current(); as current) {
            <span class="ml-auto truncate text-[13px] text-fg-3" data-testid="topbar-workspace">{{
              current.name
            }}</span>
          }
          <app-palette-button class="-mr-2 shrink-0" [class.ml-auto]="!workspaces.current()" />
        </div>
      </header>
      @if (layout() !== 'full') {
        <app-home-screen-suggestion />
      }

      <main
        #main
        id="main-content"
        tabindex="-1"
        class="min-w-0 flex-1"
        [attr.data-layout]="layout()"
      >
        <router-outlet />
      </main>

      @if (layout() !== 'full') {
        <footer class="app-footer w-full">
          <span>{{ app.name }} · v{{ app.version }}</span>
          <app-instance-footer />
        </footer>
      }
    </div>
  `,
})
export class MainLayoutComponent {
  readonly auth = inject(AuthService);
  readonly workspaces = inject(WorkspaceService);
  private readonly palette = inject(Palette);
  private readonly document = inject(DOCUMENT);
  private readonly router = inject(Router);
  private readonly injector = inject(Injector);
  private readonly sidebar = viewChild(SidebarComponent);
  private readonly aside = viewChild<ElementRef<HTMLElement>>('aside');
  private readonly openButton = viewChild<ElementRef<HTMLButtonElement>>('openButton');

  readonly app = inject(APP_CONFIG).app;
  readonly text = {
    menu: $localize`Menu`,
    sidebar: $localize`Sidebar`,
    home: $localize`${this.app.name}:appName: home`,
  };

  /** The phone drawer. */
  readonly drawerOpen = signal(false);
  /** Wide screen: the sidebar is a column, not a drawer. Without matchMedia (tests), wide. */
  readonly wide = signal(true);
  /** The drawer is open over the page (a narrow screen), so it's modal. */
  readonly drawerModal = computed(() => this.drawerOpen() && !this.wide());
  readonly layout = pageLayout();
  /** The user's choice for normal pages, remembered in this browser. */
  private readonly preferCollapsed = signal(this.readPreference());
  /** A full-layout page starts collapsed; this is the user expanding it there. */
  private readonly expandedInFull = signal(false);

  readonly collapsed = computed(() =>
    this.layout() === 'full' ? !this.expandedInFull() : this.preferCollapsed()
  );

  /** Drawer in or out (phones), and the column's width (wide screens). */
  readonly asideState = computed(
    () =>
      (this.drawerOpen() ? 'translate-none' : '-translate-x-full max-lg:invisible') +
      (this.collapsed() ? ' lg:w-16' : ' lg:w-60')
  );

  constructor() {
    keepWorkspace();

    // The palette opens over everything: the phone's menu closes first.
    effect(() => {
      if (this.palette.view()) {
        untracked(() => this.closeDrawer('navigation'));
      }
    });

    this.router.events
      .pipe(
        filter((e) => e instanceof NavigationEnd),
        takeUntilDestroyed()
      )
      .subscribe(() => {
        this.expandedInFull.set(false);
        this.closeDrawer('navigation');
        this.sidebar()?.closeMenus();
      });

    const query = this.document.defaultView?.matchMedia?.(WIDE_QUERY);
    if (query) {
      this.wide.set(query.matches);
      const onChange = (e: MediaQueryListEvent) => {
        this.wide.set(e.matches);
        if (e.matches) {
          this.drawerOpen.set(false);
        }
      };
      query.addEventListener('change', onChange);
      inject(DestroyRef).onDestroy(() => query.removeEventListener('change', onChange));
    }
  }

  toggleCollapsed(): void {
    if (this.layout() === 'full') {
      this.expandedInFull.update((v) => !v);
      return;
    }
    const next = !this.preferCollapsed();
    this.preferCollapsed.set(next);
    try {
      this.document.defaultView?.localStorage.setItem(COLLAPSED_KEY, next ? '1' : '0');
    } catch {
      // Storage can be unavailable (private mode); remembering is a convenience.
    }
  }

  /** Opens the phone drawer and moves focus into it, to its close button. */
  openDrawer(): void {
    this.drawerOpen.set(true);
    afterNextRender(() => this.sidebar()?.focusClose(), { injector: this.injector });
  }

  /**
   * Closes the phone drawer and gives focus back to the menu button that opened it. After a navigation, focus stays
   * where the new page put it, if it put it anywhere (outside the closed drawer, and not on the body).
   */
  closeDrawer(reason: 'user' | 'navigation' = 'user'): void {
    if (!this.drawerOpen()) {
      return;
    }
    this.drawerOpen.set(false);
    if (this.wide()) {
      return;
    }
    afterNextRender(
      () => {
        const active = this.document.activeElement;
        const movedOn =
          !!active &&
          active !== this.document.body &&
          !this.aside()?.nativeElement.contains(active);
        if (reason === 'navigation' && movedOn) {
          return;
        }
        this.openButton()?.nativeElement.focus();
      },
      { injector: this.injector }
    );
  }

  /** The palette's "Toggle sidebar": the column on wide screens, the menu on phones. */
  paletteToggledSidebar(): void {
    if (this.wide()) {
      this.toggleCollapsed();
    } else {
      this.openDrawer();
    }
  }

  /** Escape: the drawer and the user menu. */
  closeMenus(): void {
    this.closeDrawer();
    this.sidebar()?.closeMenus();
  }

  private readPreference(): boolean {
    try {
      return this.document.defaultView?.localStorage.getItem(COLLAPSED_KEY) === '1';
    } catch {
      return false;
    }
  }
}
