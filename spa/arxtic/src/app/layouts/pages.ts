import { Injectable, computed, inject } from '@angular/core';
import { Notifications } from '@jagveerllc/platform/notifications';
import { type NavItem, shownPages } from '@jagveerllc/platform/shell';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { withEnglish } from '@/features/palette/words';
import { ReviewStore } from '@/features/changes/review.store';

/** `key` is also the name of the page's icon in the sidebar. `keywords` are more words the search box finds it by. */
function page(key: string, label: string, link: string[], keywords?: string): NavItem {
  return {
    key,
    label,
    link,
    exact: key === 'home',
    keywords: withEnglish(key, keywords),
    testId: `nav-${key}`,
  };
}

/** The pages the person can open here: the sidebar shows them, and the search box (Mod+K) finds them. */
@Injectable({ providedIn: 'root' })
export class Pages {
  private readonly config = inject(APP_CONFIG);
  private readonly workspaces = inject(WorkspaceService);
  private readonly review = inject(ReviewStore);
  private readonly notifications = inject(Notifications);
  /** Where the current workspace's pages are. A guest may have no workspace. */
  private readonly base = computed(() => {
    const slug = this.workspaces.current()?.slug;
    return slug ? ['/w', slug] : null;
  });

  /** Questions about the workspace's documents (C49.7): with AI, for people who can edit. */
  readonly canAsk = computed(
    () => this.config.settings.answers && this.workspaces.aiAvailable() && this.workspaces.canEdit()
  );

  readonly main = computed(() => {
    const base = this.base();
    return shownPages(this.config, [
      ...(base
        ? [
            page('home', $localize`Home`, base, 'dashboard start recent'),
            ...(this.workspaces.canEdit()
              ? [
                  {
                    ...page(
                      'review',
                      $localize`Review`,
                      [...base, 'review'],
                      'changes suggestions waiting approve accept reject'
                    ),
                    badge: this.review.waiting(),
                    badgeLabel: $localize`:changes, after a number:waiting`,
                  },
                ]
              : []),
            ...(this.canAsk()
              ? [page('ask', $localize`Ask`, [...base, 'ask'], 'question answer ai assistant')]
              : []),
            page('search', $localize`Search`, [...base, 'search'], 'find'),
            page(
              'sources',
              $localize`Sources`,
              [...base, 'sources'],
              'connectors web pages github feeds'
            ),
            page('templates', $localize`Templates`, [...base, 'templates']),
            page('trash', $localize`Trash`, [...base, 'trash'], 'deleted restore'),
          ]
        : []),
      page('shared', $localize`Shared with me`, ['/shared'], 'guest'),
      {
        ...page('notifications', $localize`Notifications`, ['/notifications'], 'inbox mentions'),
        badge: this.notifications.count(),
        badgeLabel: $localize`:notifications, after a number:new`,
      },
    ]);
  });

  /** With the pages that the sidebar links to in its own way. The search box has the settings itself. */
  readonly all = computed(() => {
    const base = this.base();
    return [
      ...this.main(),
      ...(base ? [page('projects', $localize`Projects`, [...base, 'projects'], 'folders')] : []),
      ...(base && this.workspaces.canEdit()
        ? [
            page(
              'health',
              $localize`Health`,
              [...base, 'review', 'health'],
              'problems failing stale broken sources overdue'
            ),
          ]
        : []),
    ];
  });
}
