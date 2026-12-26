import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { ActivityApiService } from '@/core/services/activity-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import {
  ACTIVITY_CATEGORIES,
  type ActivityCategory,
  type ActivityEntry,
  type ActivityTarget,
} from '@/api/activity';
import { RegionDatePipe } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { initial } from '@jagveerllc/platform/ui';
import { activitySentence, type ActivityPart } from './activity-sentence';

interface Row {
  entry: ActivityEntry;
  parts: ActivityPart[];
}

interface Day {
  key: string;
  /** "Today", "Yesterday", else null (the date is shown). */
  label: string | null;
  at: string;
  rows: Row[];
}

function dayKey(date: Date): string {
  return `${date.getFullYear()}-${date.getMonth()}-${date.getDate()}`;
}

/**
 * `/w/:slug/settings/activity` (CONTRACTS C50): the workspace's activity log for its Owners and Admins, newest first and by day:
 * documents shared and linked, public pages, connected accounts, API keys and exports. One category at a time or
 * everything; older entries page in. Entries are kept for a year. Who joins and leaves is in the account center.
 */
@Component({
  selector: 'app-activity-page',
  standalone: true,
  imports: [LoadMore, RegionDatePipe, RouterLink],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 i18n class="page-title">Activity</h1>
          <p i18n class="page-subtitle">
            {{ workspaces.current()?.name }} · who shared, published, connected and changed what
          </p>
        </div>
      </div>

      <div class="mb-4 flex items-center gap-2">
        <label i18n class="label !mb-0" for="activity-category">Show</label>
        <select
          id="activity-category"
          class="select w-auto min-w-48"
          (change)="setCategory($any($event.target).value)"
          data-testid="activity-category"
        >
          <option i18n value="" [selected]="category() === null">Everything</option>
          @for (c of categories; track c.key) {
            <option [value]="c.key" [selected]="c.key === category()">{{ c.label }}</option>
          }
        </select>
      </div>

      @if (list.loading()) {
        <div class="flex justify-center py-12" role="status">
          <div class="spinner text-accent-fg" aria-hidden="true"></div>
          <span i18n class="sr-only">Loading activity</span>
        </div>
      } @else if (list.error()) {
        <p class="notice notice-danger" role="alert" data-testid="activity-error">
          <ng-container i18n>Activity couldn't be loaded.</ng-container>&ngsp;
          <button i18n type="button" class="link" (click)="list.load()">Try again</button>
        </p>
      } @else if (days().length === 0) {
        <div class="panel empty-state" data-testid="activity-empty">
          <div class="empty-icon">
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.5"
              aria-hidden="true"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M12 6v6h4.5m4.5 0a9 9 0 11-18 0 9 9 0 0118 0z"
              />
            </svg>
          </div>
          <h2 class="empty-title">
            {{ category() ? text.noneOfKind : text.none }}
          </h2>
          <p i18n class="empty-text">
            Sharing, public pages, connected accounts, API keys and exports show up here as they
            happen.
          </p>
        </div>
      } @else {
        <div #shown class="space-y-6" data-testid="activity">
          @for (day of days(); track day.key) {
            <section [attr.aria-labelledby]="'activity-day-' + day.key">
              <h2 class="section-title mb-2" [id]="'activity-day-' + day.key">
                {{ day.label ?? (day.at | regionDate: longDay) }}
              </h2>
              <ul class="card-flush">
                @for (row of day.rows; track row.entry.id) {
                  <li
                    class="list-row items-start gap-3 py-3"
                    data-testid="activity-entry"
                    [attr.data-action]="row.entry.action"
                  >
                    <span class="avatar mt-0.5 size-7 text-xs" aria-hidden="true">{{
                      avatar(row.entry)
                    }}</span>
                    <p
                      class="min-w-0 flex-1 text-sm text-fg-2 [overflow-wrap:anywhere]"
                      data-testid="activity-text"
                    >
                      <!-- Each piece is its own element: the spaces are in the text pieces, never between elements. -->
                      @for (part of row.parts; track $index) {
                        @switch (part.kind) {
                          @case ('person') {
                            <span class="font-medium text-fg">{{ part.name }}</span>
                          }
                          @case ('target') {
                            @if (targetLink(part.target); as link) {
                              <a
                                class="link underline"
                                [routerLink]="link"
                                data-testid="activity-target"
                                >{{ part.target.label || text.untitled }}</a
                              >
                            } @else {
                              <span class="font-medium text-fg"
                                >“{{ part.target.label || text.untitled }}”</span
                              >
                            }
                          }
                          @default {
                            <span>{{ part.text }}</span>
                          }
                        }
                      }
                    </p>
                    <time
                      class="mt-0.5 shrink-0 text-xs text-fg-3 tabular-nums"
                      [attr.datetime]="row.entry.at"
                      [title]="row.entry.at | regionDate: 'dateTime'"
                    >
                      {{ row.entry.at | regionDate: 'time' }}
                    </time>
                  </li>
                }
              </ul>
            </section>
          }
        </div>

        <app-load-more
          [list]="list"
          [within]="shown"
          [label]="text.older"
          data-testid="activity-older"
        />
      }

      <p class="mt-6 text-xs text-fg-3">
        <ng-container i18n>Activity is kept for a year.</ng-container>
        @if (workspaces.accountUrl('manageWorkspace'); as href) {
          &ngsp;<ng-container i18n
            >Changes to members and roles are
            <a class="link" [href]="href" data-testid="activity-account">in your account</a
            >.</ng-container
          >
        }
      </p>
    </div>
  `,
})
export class ActivityPageComponent {
  readonly longDay = { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' } as const;
  /** Words the template chooses between. */
  readonly text = {
    noneOfKind: $localize`Nothing of this kind yet`,
    none: $localize`No activity yet`,
    untitled: $localize`Untitled`,
    older: $localize`Show older`,
  };
  readonly workspaces = inject(WorkspaceService);
  private readonly api = inject(ActivityApiService);

  readonly category = signal<ActivityCategory | null>(null);
  readonly list = pagedList<ActivityEntry>({
    fetch: (cursor) => firstValueFrom(this.api.list({ cursor, category: this.category() })),
    noun: [$localize`entry`, $localize`entries`],
    key: (entry) => String(entry.id),
  });

  readonly categories = ACTIVITY_CATEGORIES;

  readonly days = computed<Day[]>(() => {
    const today = new Date();
    const yesterday = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 1);
    const names = new Map([
      [dayKey(today), $localize`Today`],
      [dayKey(yesterday), $localize`Yesterday`],
    ]);
    const days: Day[] = [];
    for (const entry of this.list.items()) {
      const key = dayKey(new Date(entry.at));
      let day = days.at(-1);
      if (day?.key !== key) {
        day = { key, label: names.get(key) ?? null, at: entry.at, rows: [] };
        days.push(day);
      }
      day.rows.push({ entry, parts: activitySentence(entry) });
    }
    return days;
  });

  constructor() {
    effect(() => {
      const slug = this.workspaces.current()?.slug;
      if (slug) {
        untracked(() => void this.list.load());
      }
    });
  }

  setCategory(value: string): void {
    this.category.set((value || null) as ActivityCategory | null);
    void this.list.load();
  }

  /** Documents and projects that are still in the workspace open; API keys and gone ones are named only. */
  targetLink(target: ActivityTarget): unknown[] | null {
    const slug = this.workspaces.current()?.slug;
    if (!slug || !target.exists) return null;
    switch (target.kind) {
      case 'document':
        return ['/w', slug, 'd', target.id];
      case 'project':
        return ['/w', slug, 'projects', target.id];
      default:
        return null;
    }
  }

  avatar(entry: ActivityEntry): string {
    return entry.actor ? initial(entry.actor.name) : '?';
  }
}
