import {
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { Router, RouterLink, RouterLinkActive } from '@angular/router';
import { AppLogo } from '@jagveerllc/platform/config';
import { Notifications } from '@jagveerllc/platform/notifications';
import { type NavItem, UserMenu, WorkspaceSwitcher } from '@jagveerllc/platform/shell';
import { initial } from '@jagveerllc/platform/ui';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { REVIEW_POLL_MS, ReviewStore } from '@/features/changes/review.store';
import { CreateProjectDialogComponent } from '@/features/projects/create-project-dialog';
import { ProjectsStore } from '@/features/projects/projects.store';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import type { Project } from '@/api/types';
import { Pages } from './pages';

/** Outline icons (24×24, stroke) by page, one or more paths each. */
const ICONS: Record<string, readonly string[]> = {
  home: [
    'M2.25 12l8.954-8.955c.44-.439 1.152-.439 1.591 0L21.75 12M4.5 9.75v10.125c0 .621.504 1.125 1.125 1.125H9.75v-4.875c0-.621.504-1.125 1.125-1.125h2.25c.621 0 1.125.504 1.125 1.125V21h4.125c.621 0 1.125-.504 1.125-1.125V9.75M8.25 21h8.25',
  ],
  ask: [
    'M9.813 15.904L9 18.75l-.813-2.846a4.5 4.5 0 00-3.09-3.09L2.25 12l2.846-.813a4.5 4.5 0 003.09-3.09L9 5.25l.813 2.846a4.5 4.5 0 003.09 3.09L15.75 12l-2.846.813a4.5 4.5 0 00-3.09 3.09zM18.259 8.715L18 9.75l-.259-1.035a3.375 3.375 0 00-2.455-2.456L14.25 6l1.036-.259a3.375 3.375 0 002.455-2.456L18 2.25l.259 1.035a3.375 3.375 0 002.456 2.456L21.75 6l-1.035.259a3.375 3.375 0 00-2.456 2.456z',
  ],
  search: ['M21 21l-5.197-5.197m0 0A7.5 7.5 0 105.196 5.196a7.5 7.5 0 0010.607 10.607z'],
  sources: [
    'M13.19 8.688a4.5 4.5 0 011.242 7.244l-4.5 4.5a4.5 4.5 0 01-6.364-6.364l1.757-1.757m13.35-.622l1.757-1.757a4.5 4.5 0 00-6.364-6.364l-4.5 4.5a4.5 4.5 0 001.242 7.244',
  ],
  templates: [
    'M6 6.878V6a2.25 2.25 0 012.25-2.25h7.5A2.25 2.25 0 0118 6v.878m-12 0c.235-.083.487-.128.75-.128h10.5c.263 0 .515.045.75.128m-12 0A2.25 2.25 0 004.5 9v.878m13.5-3A2.25 2.25 0 0119.5 9v.878m0 0a2.246 2.246 0 00-.75-.128H5.25c-.263 0-.515.045-.75.128m15 0A2.25 2.25 0 0121 12v6a2.25 2.25 0 01-2.25 2.25H5.25A2.25 2.25 0 013 18v-6c0-.98.626-1.813 1.5-2.122',
  ],
  trash: [
    'M14.74 9l-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 01-2.244 2.077H8.084a2.25 2.25 0 01-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 00-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 013.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 00-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 00-7.5 0',
  ],
  projects: [
    'M2.25 12.75V12A2.25 2.25 0 014.5 9.75h15A2.25 2.25 0 0121.75 12v.75m-8.69-6.44l-2.12-2.12a1.5 1.5 0 00-1.061-.44H4.5A2.25 2.25 0 002.25 6v12a2.25 2.25 0 002.25 2.25h15A2.25 2.25 0 0021.75 18V9a2.25 2.25 0 00-2.25-2.25h-5.379a1.5 1.5 0 01-1.06-.44z',
  ],
  shared: [
    'M18 18.72a9.094 9.094 0 003.741-.479 3 3 0 00-4.682-2.72m.94 3.198l.001.031c0 .225-.012.447-.037.666A11.944 11.944 0 0112 21c-2.17 0-4.207-.576-5.963-1.584A6.062 6.062 0 016 18.719m12 0a5.971 5.971 0 00-.941-3.197m0 0A5.995 5.995 0 0012 12.75a5.995 5.995 0 00-5.058 2.772m0 0a3 3 0 00-4.681 2.72 8.986 8.986 0 003.74.477m.94-3.197a5.971 5.971 0 00-.94 3.197M15 6.75a3 3 0 11-6 0 3 3 0 016 0zm6 3a2.25 2.25 0 11-4.5 0 2.25 2.25 0 014.5 0zm-13.5 0a2.25 2.25 0 11-4.5 0 2.25 2.25 0 014.5 0z',
  ],
  star: [
    'M11.48 3.499a.562.562 0 011.04 0l2.125 5.111a.563.563 0 00.475.345l5.518.442c.499.04.701.663.321.988l-4.204 3.602a.563.563 0 00-.182.557l1.285 5.385a.562.562 0 01-.84.61l-4.725-2.885a.563.563 0 00-.586 0L6.982 20.54a.562.562 0 01-.84-.61l1.285-5.386a.562.562 0 00-.182-.557l-4.204-3.602a.563.563 0 01.321-.988l5.518-.442a.563.563 0 00.475-.345L11.48 3.5z',
  ],
  review: ['M9 12.75L11.25 15 15 9.75M21 12a9 9 0 11-18 0 9 9 0 0118 0z'],
  notifications: [
    'M14.857 17.082a23.848 23.848 0 005.454-1.31A8.967 8.967 0 0118 9.75v-.7V9A6 6 0 006 9v.75a8.967 8.967 0 01-2.312 6.022c1.733.64 3.56 1.085 5.455 1.31m5.714 0a24.255 24.255 0 01-5.714 0m5.714 0a3 3 0 11-5.714 0',
  ],
};

/** How many starred documents the sidebar lists. */
const SIDEBAR_STARRED = 8;

/**
 * The left sidebar: product, workspace switcher, the workspace's pages (home, review, ask, search, sources, templates,
 * trash), "Shared with me" and the notifications inbox (with or without a workspace: a guest may have none), the
 * documents the person starred there, the workspace's projects, and the user menu, which leads to the settings. On wide screens it can collapse to a rail of icons; on phones the main layout shows it as a
 * drawer.
 */
@Component({
  selector: 'app-sidebar',
  standalone: true,
  imports: [
    NgTemplateOutlet,
    RouterLink,
    RouterLinkActive,
    AppLogo,
    WorkspaceSwitcher,
    UserMenu,
    CreateProjectDialogComponent,
  ],
  host: { class: 'contents', '(window:focus)': 'review.refreshCount()' },
  template: `
    <div
      class="flex shrink-0 items-center gap-2 px-3"
      [class]="collapsed() ? 'flex-col py-2' : 'h-14'"
    >
      <a routerLink="/" class="appbar-brand min-w-0" [attr.aria-label]="homeLabel">
        <app-logo class="size-7" />
        @if (!collapsed()) {
          <span class="truncate">{{ appName }}</span>
        }
      </a>
      @if (drawer()) {
        <button
          #closeButton
          type="button"
          (click)="closeDrawer.emit()"
          class="btn btn-ghost btn-icon btn-sm ml-auto"
          aria-label="Close menu"
          i18n-aria-label
          data-testid="close-drawer"
        >
          <svg
            fill="none"
            viewBox="0 0 24 24"
            stroke="currentColor"
            stroke-width="1.6"
            aria-hidden="true"
          >
            <path stroke-linecap="round" stroke-linejoin="round" d="M6 18L18 6M6 6l12 12" />
          </svg>
        </button>
      } @else {
        <button
          type="button"
          (click)="toggleCollapsed.emit()"
          class="btn btn-ghost btn-icon btn-sm hidden lg:inline-flex"
          [class.ml-auto]="!collapsed()"
          [attr.aria-label]="collapsed() ? text.expand : text.collapse"
          [attr.title]="collapsed() ? text.expand : text.collapse"
          [attr.aria-expanded]="!collapsed()"
          data-testid="toggle-sidebar"
        >
          <svg
            fill="none"
            viewBox="0 0 24 24"
            stroke="currentColor"
            stroke-width="1.6"
            aria-hidden="true"
          >
            @if (collapsed()) {
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M11.25 4.5l7.5 7.5-7.5 7.5m-6-15l7.5 7.5-7.5 7.5"
              />
            } @else {
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M18.75 19.5l-7.5-7.5 7.5-7.5m-6 15L5.25 12l7.5-7.5"
              />
            }
          </svg>
        </button>
      }
    </div>

    @if (!collapsed()) {
      <div class="shrink-0 px-2 pb-2">
        @if (workspaces.status() === 'error') {
          <button
            type="button"
            class="btn btn-ghost btn-sm"
            (click)="workspaces.reload()"
            data-testid="retry-workspaces"
            i18n
          >
            Try again
          </button>
        } @else if (workspaces.status() === 'loading' && !workspaces.current()) {
          <span role="status">
            <span class="spinner text-accent-fg" aria-hidden="true"></span>
            <span class="sr-only" i18n>Loading</span>
          </span>
        } @else {
          <app-workspace-switcher />
        }
      </div>
    } @else if (workspaces.current(); as workspace) {
      <button
        type="button"
        class="btn btn-secondary btn-icon btn-sm mx-auto mb-2 shrink-0"
        [attr.aria-label]="workspace.name + ' · ' + text.expand"
        [attr.title]="workspace.name"
        (click)="toggleCollapsed.emit()"
        data-testid="workspace-badge"
      >
        {{ workspaceInitial() }}
      </button>
    }

    <nav
      class="min-h-0 flex-1 overflow-y-auto px-2 pt-1 pb-4"
      aria-label="Workspace"
      i18n-aria-label
    >
      <ul class="space-y-0.5">
        @for (item of pages.main(); track item.key) {
          <li><ng-container [ngTemplateOutlet]="page" [ngTemplateOutletContext]="{ item }" /></li>
        }
      </ul>

      @if (workspaces.current(); as current) {
        @if (collapsed()) {
          <ul class="mt-4 space-y-0.5 border-t border-line pt-4">
            <li>
              <a
                [routerLink]="['/w', current.slug, 'projects']"
                routerLinkActive="nav-link-active"
                ariaCurrentWhenActive="page"
                class="nav-link flex w-full justify-center px-0 [&_svg]:size-4 [&_svg]:text-fg-3"
                title="Projects"
                i18n-title
                aria-label="Projects"
                i18n-aria-label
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
                    [attr.d]="icons['projects'][0]"
                  />
                </svg>
              </a>
            </li>
          </ul>
        } @else {
          @if (starredShown().length > 0) {
            <div class="mt-5">
              <p class="eyebrow pl-3" id="sidebar-starred-title" i18n>Starred</p>
              <ul
                class="mt-1.5 space-y-0.5"
                aria-labelledby="sidebar-starred-title"
                data-testid="sidebar-starred"
              >
                @for (document of starredShown(); track document.id) {
                  <li>
                    <a
                      [routerLink]="['/w', current.slug, 'd', document.id]"
                      routerLinkActive="nav-link-active"
                      ariaCurrentWhenActive="page"
                      class="nav-link flex w-full gap-2.5 [&_svg]:size-4 [&_svg]:shrink-0 [&_svg]:text-warning-fg"
                      [title]="document.title || text.untitled"
                    >
                      <svg
                        fill="currentColor"
                        viewBox="0 0 24 24"
                        stroke="currentColor"
                        stroke-width="1.6"
                        aria-hidden="true"
                      >
                        <path
                          stroke-linecap="round"
                          stroke-linejoin="round"
                          [attr.d]="icons['star'][0]"
                        />
                      </svg>
                      <span class="truncate">{{ document.title || text.untitled }}</span>
                    </a>
                  </li>
                }
                @if (starred.documents().length > starredShown().length) {
                  <li>
                    <a
                      [routerLink]="['/w', current.slug]"
                      class="nav-link flex w-full pl-9 text-xs text-fg-3"
                      data-testid="sidebar-starred-more"
                      i18n
                    >
                      {{ starred.documents().length - starredShown().length }} more on Home
                    </a>
                  </li>
                }
              </ul>
            </div>
          }
          <div class="mt-5">
            <div class="flex items-center justify-between gap-2 pr-1 pl-3">
              <a
                [routerLink]="['/w', current.slug, 'projects']"
                class="eyebrow transition-colors hover:text-fg"
                data-testid="all-projects"
                i18n
                >Projects</a
              >
              @if (workspaces.canEdit()) {
                <button
                  type="button"
                  (click)="showCreateProject.set(true)"
                  class="btn btn-ghost btn-icon h-6 w-6 rounded-md [&_svg]:size-3.5"
                  aria-label="New project"
                  i18n-aria-label
                  title="New project"
                  i18n-title
                  data-testid="sidebar-create-project"
                >
                  <svg
                    fill="none"
                    viewBox="0 0 24 24"
                    stroke="currentColor"
                    stroke-width="2"
                    aria-hidden="true"
                  >
                    <path
                      stroke-linecap="round"
                      stroke-linejoin="round"
                      d="M12 4.5v15m7.5-7.5h-15"
                    />
                  </svg>
                </button>
              }
            </div>
            <ul class="mt-1.5 space-y-0.5" data-testid="sidebar-projects">
              @for (project of projects.active(); track project.id) {
                <li>
                  <a
                    [routerLink]="['/w', current.slug, 'projects', project.id]"
                    routerLinkActive="nav-link-active"
                    ariaCurrentWhenActive="page"
                    class="nav-link flex w-full gap-2.5 [&_svg]:size-4 [&_svg]:shrink-0 [&_svg]:text-fg-4"
                    [title]="project.name"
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
                        [attr.d]="icons['projects'][0]"
                      />
                    </svg>
                    <span class="truncate">{{ project.name }}</span>
                  </a>
                </li>
              } @empty {
                @if (projects.loading()) {
                  <li class="space-y-2 px-3 py-1.5" aria-hidden="true">
                    <div class="skeleton h-3.5 w-28"></div>
                    <div class="skeleton h-3.5 w-20"></div>
                  </li>
                } @else if (projects.status() === 'error') {
                  <li class="px-3 py-1.5 text-xs text-fg-3">
                    <ng-container i18n>Projects couldn’t be loaded.</ng-container>&ngsp;
                    <button i18n type="button" class="link" (click)="projects.reload()">
                      Try again
                    </button>
                  </li>
                } @else {
                  <li class="px-3 py-1.5 text-xs text-fg-3" i18n>No projects yet</li>
                }
              }
            </ul>
          </div>
        }
      }
    </nav>

    <ng-template #page let-item="item">
      <a
        [routerLink]="item.link"
        routerLinkActive="nav-link-active"
        ariaCurrentWhenActive="page"
        [routerLinkActiveOptions]="{ exact: !!item.exact }"
        class="nav-link relative flex w-full gap-2.5 [&_svg]:size-4 [&_svg]:shrink-0 [&_svg]:text-fg-3"
        [class.justify-center]="collapsed()"
        [class.px-0]="collapsed()"
        [attr.title]="collapsed() ? nameOf(item) : null"
        [attr.aria-label]="collapsed() ? nameOf(item) : null"
        [attr.data-testid]="item.testId"
      >
        <svg
          fill="none"
          viewBox="0 0 24 24"
          stroke="currentColor"
          stroke-width="1.6"
          aria-hidden="true"
        >
          @for (d of icons[item.key!]; track $index) {
            <path stroke-linecap="round" stroke-linejoin="round" [attr.d]="d" />
          }
        </svg>
        @if (!collapsed()) {
          <span class="truncate">{{ item.label }}</span>
        }
        @if (item.badge) {
          @if (collapsed()) {
            <span
              class="absolute top-1 right-3 size-2 rounded-full bg-accent-fg"
              aria-hidden="true"
            ></span>
          } @else {
            <!-- Named by what it shows (WCAG 2.5.3): "Notifications 2 new". -->
            <span
              class="badge badge-accent ml-auto px-1.5"
              [attr.data-testid]="item.testId + '-count'"
              >{{ item.badge > 99 ? '99+' : item.badge
              }}<span class="sr-only"> {{ item.badgeLabel }}</span></span
            >
          }
        }
      </a>
    </ng-template>

    <div class="shrink-0 border-t border-line p-2">
      <app-user-menu
        placement="above"
        [nameClass]="collapsed() ? 'hidden' : 'min-w-0 flex-1 truncate text-left'"
        [(open)]="userMenuOpen"
      />
    </div>

    @if (showCreateProject()) {
      <app-create-project-dialog
        (close)="showCreateProject.set(false)"
        (created)="onProjectCreated($event)"
      />
    }
  `,
})
export class SidebarComponent {
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  readonly starred = inject(StarredDocumentsStore);
  readonly pages = inject(Pages);
  protected readonly review = inject(ReviewStore);
  private readonly router = inject(Router);
  private readonly closeButton = viewChild<ElementRef<HTMLButtonElement>>('closeButton');

  /** A rail of icons (wide screens). */
  readonly collapsed = input(false);
  /** Shown as the phone drawer: a close button instead of the collapse toggle. */
  readonly drawer = input(false);
  readonly toggleCollapsed = output<void>();
  readonly closeDrawer = output<void>();

  readonly appName = inject(APP_CONFIG).app.name;
  readonly homeLabel = $localize`${this.appName}:appName: home`;
  readonly text = {
    expand: $localize`Expand sidebar`,
    collapse: $localize`Collapse sidebar`,
    untitled: $localize`Untitled`,
  };
  readonly icons = ICONS;
  readonly userMenuOpen = signal(false);
  readonly showCreateProject = signal(false);

  readonly workspaceInitial = computed(() => initial(this.workspaces.current()?.name));
  /** The latest stars; home lists them all. */
  readonly starredShown = computed(() => this.starred.documents().slice(0, SIDEBAR_STARRED));

  constructor() {
    inject(Notifications).watch();
    const timer = setInterval(() => {
      if (globalThis.document?.visibilityState !== 'hidden') void this.review.refreshCount();
    }, inject(REVIEW_POLL_MS));
    // Stopped with the sidebar, which goes when the person signs out.
    inject(DestroyRef).onDestroy(() => clearInterval(timer));
    // The current workspace's projects and the person's starred documents, loaded again when the workspace changes.
    effect(() => {
      if (this.workspaces.current()?.slug && this.workspaces.included()) {
        untracked(() => {
          this.projects.ensureLoaded();
          this.starred.ensureLoaded();
          void this.review.refreshCount();
        });
      }
    });
  }

  /** The page's name in the rail of icons, with its number. */
  nameOf(item: NavItem): string {
    return item.badge ? `${item.label}, ${item.badge} ${item.badgeLabel}` : item.label;
  }

  closeMenus(): void {
    this.userMenuOpen.set(false);
  }

  /** Focus to the drawer's close button, when the drawer opens. */
  focusClose(): void {
    this.closeButton()?.nativeElement.focus();
  }

  onProjectCreated(project: Project): void {
    this.showCreateProject.set(false);
    this.projects.upsert(project);
    void this.router.navigate(['/w', this.workspaces.current()!.slug, 'projects', project.id]);
  }
}
