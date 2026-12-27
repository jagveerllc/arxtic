import { Routes } from '@angular/router';
import { authGuard } from '@jagveerllc/platform/auth';
import {
  type NotificationFilter,
  NotificationSettings,
  NotificationsPage,
} from '@jagveerllc/platform/notifications';
import { filesPage, settingsPages, workspaceSettingsPages } from '@jagveerllc/platform/settings';
import {
  WorkspaceHomePage,
  WorkspaceShell,
  notFoundRoute,
  signInRoutes,
  workspaceGuard,
  workspaceHomeGuard,
} from '@jagveerllc/platform/shell';
import type { EditorPageComponent } from '@/features/editor/editor.page';
import { templateLinkGuard } from '@/features/templates/template-link.guard';
import { MainLayoutComponent } from '@/layouts';

export const routes: Routes = [
  ...signInRoutes($localize`Documents and diagrams that stay up to date with their sources.`),
  {
    // A public page (CONTRACTS C21): no sign-in and no app shell, in a chunk of its own.
    path: 'p/:token',
    title: () => $localize`Shared document`,
    loadComponent: () => import('@/features/public/public.page').then((m) => m.PublicPageComponent),
  },
  {
    // The end of a provider's sign-in, in the window it opened in (CONTRACTS C33.5).
    path: 'connected',
    title: () => $localize`Connected accounts`,
    loadComponent: () =>
      import('@/features/sources/accounts/connected.page').then((m) => m.ConnectedPageComponent),
  },
  {
    // Everything else needs a signed-in person. Checked on every navigation between pages, so a sign-out on any page
    // lands on /signin.
    path: '',
    component: MainLayoutComponent,
    canActivateChild: [authGuard],
    children: [
      {
        // The last workspace used, else the personal one. Stays here while a new account is set up.
        path: '',
        title: () => $localize`Workspaces`,
        pathMatch: 'full',
        canActivate: [workspaceHomeGuard],
        component: WorkspaceHomePage,
      },
      settingsPages([
        {
          path: 'settings/notifications',
          title: $localize`Notifications`,
          component: NotificationSettings,
        },
        {
          path: 'settings/api-keys',
          title: $localize`API keys`,
          data: { keywords: 'mcp tokens agents' },
          loadComponent: () =>
            import('@/features/api-keys/api-keys.page').then((m) => m.ApiKeysPage),
        },
        {
          path: 'connect',
          title: $localize`Connect an assistant`,
          data: { keywords: 'mcp agents' },
          loadComponent: () => import('@/features/connect/connect.page').then((m) => m.ConnectPage),
        },
      ]),
      {
        // The inbox across every workspace and the documents shared with the person (C23).
        path: 'notifications',
        title: () => $localize`Notifications`,
        component: NotificationsPage,
        data: {
          subtitle: $localize`Mentions, replies and shares, suggestions waiting, and live sections that need you.`,
          emptyText: $localize`When someone mentions you, replies or shares a document with you, or a live section needs you, you hear about it here.`,
          filters: [
            {
              id: 'comments',
              label: $localize`Comments and mentions`,
              kinds: ['Mention', 'CommentReply', 'CommentAdded', 'CommentAssigned'],
            },
            {
              id: 'changes',
              label: $localize`Changes and reviews`,
              kinds: [
                'ChangesWaiting',
                'SuggestionResolved',
                'ReviewRequested',
                'ReviewDue',
                'SectionStale',
                'SectionFailing',
                'SourceUnreadable',
                'WeeklyReport',
              ],
            },
          ] satisfies NotificationFilter[],
        },
      },
      {
        // "Shared with me": documents from workspaces the person isn't a member of (C16).
        path: 'shared',
        title: () => $localize`Shared with me`,
        pathMatch: 'full',
        loadComponent: () =>
          import('@/features/shared/shared.page').then((m) => m.SharedPageComponent),
      },
      {
        // A guest's document (C16.3): the editor on the /api/shared routes, with the whole area (as the editor).
        path: 'shared/d/:docId',
        title: () => $localize`Shared document`,
        data: { layout: 'full' },
        loadChildren: () =>
          import('@/features/shared/shared.routes').then((m) => m.SHARED_DOCUMENT_ROUTES),
      },
      {
        // A document's link for signed-in people. Signed out, the guard above sends them to sign in and back here.
        path: 'l/:token',
        title: () => $localize`Document link`,
        loadComponent: () => import('@/features/links/link.page').then((m) => m.LinkPageComponent),
      },
      {
        // What an invitation by email links to: the same page, for the address it was sent to.
        path: 'invited/:document',
        title: () => $localize`Invitation`,
        loadComponent: () => import('@/features/links/link.page').then((m) => m.LinkPageComponent),
      },
      {
        // A link to a template from anywhere: its form, in the workspace the person used last.
        path: 'templates/:key',
        canActivate: [templateLinkGuard],
        children: [],
      },
      {
        // Everything a workspace owns is under /w/:slug.
        path: 'w/:slug',
        canActivate: [workspaceGuard],
        component: WorkspaceShell,
        children: [
          {
            // Needs review, recent documents, templates.
            path: '',
            title: () => $localize`Home`,
            pathMatch: 'full',
            loadComponent: () =>
              import('@/features/home/home.page').then((m) => m.HomePageComponent),
          },
          {
            path: 'review',
            title: () => $localize`Review`,
            loadComponent: () =>
              import('@/features/changes/review.page').then((m) => m.ReviewPageComponent),
          },
          {
            path: 'review/health',
            title: () => $localize`Health`,
            loadComponent: () =>
              import('@/features/changes/health.page').then((m) => m.HealthPageComponent),
          },
          {
            path: 'search',
            title: () => $localize`Search`,
            loadComponent: () =>
              import('@/features/search/search.page').then((m) => m.SearchPageComponent),
          },
          {
            // Ask your workspace (C49.7): questions answered from the workspace's documents.
            path: 'ask',
            title: () => $localize`Ask`,
            data: { layout: 'full' },
            loadComponent: () => import('@/features/ask/ask.page').then((m) => m.AskPageComponent),
          },
          {
            path: 'sources',
            title: () => $localize`Sources`,
            loadComponent: () =>
              import('@/features/sources/sources.page').then((m) => m.SourcesPageComponent),
          },
          {
            path: 'templates',
            title: () => $localize`Templates`,
            loadComponent: () =>
              import('@/features/templates/templates.page').then((m) => m.TemplatesPageComponent),
          },
          {
            path: 'trash',
            title: () => $localize`Trash`,
            loadComponent: () =>
              import('@/features/trash/trash.page').then((m) => m.TrashPageComponent),
          },
          {
            path: 'projects',
            title: () => $localize`Projects`,
            pathMatch: 'full',
            loadComponent: () =>
              import('@/features/projects/projects.page').then((m) => m.ProjectsPageComponent),
          },
          {
            path: 'projects/:id',
            title: () => $localize`Project`,
            loadComponent: () =>
              import('@/features/projects/project-detail.page').then(
                (m) => m.ProjectDetailPageComponent
              ),
          },
          {
            // The editor (CONTRACTS C12, "SPA contract"): the whole area, the sidebar collapsed.
            path: 'd/:docId',
            title: () => $localize`Editor`,
            data: { layout: 'full' },
            canDeactivate: [(page: EditorPageComponent | null) => page?.canLeave() ?? true],
            loadComponent: () =>
              import('@/features/editor/editor.page').then((m) => m.EditorPageComponent),
          },
          workspaceSettingsPages([
            {
              // Groups for sharing (CONTRACTS C16.8): Owners and Admins manage them, Members see them.
              path: 'settings/groups',
              title: $localize`Groups`,
              data: { needs: 'Member', keywords: 'share people guests clients contractors team' },
              loadComponent: () =>
                import('@/features/workspaces/groups.page').then((m) => m.GroupsPageComponent),
            },
            filesPage(
              $localize`Both count the images and files in documents, not a document's own text. Storage also counts notes and documents kept as sources. Members' exports aren't downloads.`
            ),
            {
              // The activity log (CONTRACTS C50).
              path: 'settings/activity',
              title: $localize`Activity`,
              data: { needs: 'Admin', keywords: 'audit log history who shared published' },
              loadComponent: () =>
                import('@/features/workspaces/activity.page').then((m) => m.ActivityPageComponent),
            },
            {
              path: 'settings/export',
              title: $localize`Export`,
              data: { needs: 'Admin', keywords: 'zip download backup' },
              loadComponent: () =>
                import('@/features/workspaces/export.page').then((m) => m.ExportPageComponent),
            },
          ]),
        ],
      },
      notFoundRoute(),
    ],
  },
];
