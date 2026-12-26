import { Component, computed, effect, inject, signal, untracked, viewChild } from '@angular/core';
import { RegionDatePipe } from '@jagveerllc/platform/i18n';
import { RouterLink } from '@angular/router';
import { Observable, map } from 'rxjs';
import { SharingApiService } from '@/core/services/sharing-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { PeoplePicker, type ShareCandidate } from '@jagveerllc/platform/sharing';
import { roleName } from '@jagveerllc/platform/shell';
import { ConfirmDialogComponent, initial } from '@jagveerllc/platform/ui';
import type { ShareGroup, ShareGroupDetail, ShareGroupMember } from '@/api/sharing';
import { accessLabel } from '@/features/sharing/access-label';

/** A group's name: 1 to 64 characters on one line (C16.8). */
export const MAX_GROUP_NAME = 64;

function oneLine(name: string): string {
  return name.split(/\s+/).filter(Boolean).join(' ');
}

/**
 * `/w/:slug/settings/groups` (CONTRACTS C16.8): groups of people the workspace shares documents with at once, such as a
 * client's team, contractors or a board. Owners and Admins make, rename and delete groups and choose who is in them
 * (members and guests alike); Members see them, and share documents with them from the share dialog. A group's page
 * lists its people and the documents it's shared with.
 */
@Component({
  selector: 'app-groups-page',
  standalone: true,
  imports: [RegionDatePipe, RouterLink, ConfirmDialogComponent, PeoplePicker],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 class="page-title" i18n>Groups</h1>
          <p class="page-subtitle" i18n>
            {{
              workspaces.current()?.name // i18n(ph="workspace")
            }}
            · share documents with several people at once
          </p>
        </div>
      </div>

      @if (workspaces.canManage()) {
        <form
          class="card mb-6 flex flex-wrap items-end gap-3"
          (submit)="$event.preventDefault(); create()"
          data-testid="group-create-form"
        >
          <div class="min-w-[12rem] max-w-xl flex-1">
            <label class="label" for="group-new-name" i18n>New group</label>
            <input
              id="group-new-name"
              class="input"
              type="text"
              autocomplete="off"
              [maxLength]="maxName"
              placeholder="Client team, contractors, the board"
              i18n-placeholder
              [value]="newName()"
              (input)="newName.set($any($event.target).value)"
              data-testid="group-new-name"
            />
          </div>
          <button
            type="submit"
            class="btn btn-primary"
            [disabled]="busy() || !oneLine(newName())"
            data-testid="group-create"
            i18n
          >
            Create group
          </button>
        </form>
      } @else {
        <p class="notice notice-info mb-6" data-testid="groups-read-only" i18n>
          Owners and Admins make groups and choose who is in them. Share a document with one from
          its Share dialog.
        </p>
      }

      @if (status() === 'loading') {
        <div class="flex justify-center py-12" role="status">
          <div class="spinner text-accent-fg" aria-hidden="true"></div>
          <span class="sr-only" i18n>Loading groups</span>
        </div>
      } @else if (status() === 'error') {
        <p class="notice notice-danger" role="alert" data-testid="groups-error">
          <span i18n>The groups couldn't be loaded.</span>
          <button type="button" class="link" (click)="reload()" i18n>Try again</button>
        </p>
      } @else if (groups().length === 0) {
        <div class="panel empty-state" data-testid="groups-empty">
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
                d="M18 18.72a9.094 9.094 0 003.741-.479 3 3 0 00-4.682-2.72m.94 3.198l.001.031c0 .225-.012.447-.037.666A11.944 11.944 0 0112 21c-2.17 0-4.207-.576-5.963-1.584A6.062 6.062 0 016 18.719m12 0a5.971 5.971 0 00-.941-3.197m0 0A5.995 5.995 0 0012 12.75a5.995 5.995 0 00-5.058 2.772m0 0a3 3 0 00-4.681 2.72 8.986 8.986 0 003.74.477m.94-3.197a5.971 5.971 0 00-.94 3.197M15 6.75a3 3 0 11-6 0 3 3 0 016 0zm6 3a2.25 2.25 0 11-4.5 0 2.25 2.25 0 014.5 0zm-13.5 0a2.25 2.25 0 11-4.5 0 2.25 2.25 0 014.5 0z"
              />
            </svg>
          </div>
          <h2 class="empty-title" i18n>No groups yet</h2>
          <p class="empty-text" i18n>
            A group shares documents with several people at once. People who join it later get the
            same access, and people who leave lose it.
          </p>
        </div>
      } @else {
        <ul class="card-flush" aria-label="Groups" i18n-aria-label data-testid="groups">
          @for (group of groups(); track group.id) {
            <li class="list-row gap-3" data-testid="group-row">
              <span class="avatar size-8" aria-hidden="true">{{ avatar(group.name) }}</span>
              <div class="min-w-0 flex-1">
                <button
                  type="button"
                  class="link block max-w-full truncate text-left text-sm font-medium"
                  [attr.aria-expanded]="selectedId() === group.id"
                  [attr.aria-controls]="selectedId() === group.id ? 'group-detail' : null"
                  (click)="select(group)"
                  data-testid="group-open"
                >
                  {{ group.name }}
                </button>
                <p class="text-xs text-fg-3">
                  {{ peopleCount(group.memberCount) }} ·
                  {{ documentCount(group.documentCount) }}
                </p>
              </div>
            </li>
          }
        </ul>
      }

      @if (selectedId()) {
        <section
          id="group-detail"
          class="mt-8"
          [attr.aria-label]="detail()?.name ?? text.group"
          data-testid="group-detail"
        >
          @if (detailStatus() === 'error') {
            <p class="notice notice-danger" role="alert" data-testid="group-error">
              <span i18n>The group couldn't be loaded.</span>
              <button type="button" class="link" (click)="loadDetail()" i18n>Try again</button>
            </p>
          } @else if (!detail()) {
            <div class="flex justify-center py-8" role="status">
              <div class="spinner text-accent-fg" aria-hidden="true"></div>
              <span class="sr-only" i18n>Loading the group</span>
            </div>
          } @else if (detail(); as d) {
            <div class="flex flex-wrap items-start justify-between gap-3">
              @if (renaming()) {
                <form
                  class="flex flex-1 flex-wrap items-end gap-2"
                  (submit)="$event.preventDefault(); rename(d)"
                  data-testid="group-rename-form"
                >
                  <div class="min-w-[12rem] flex-1">
                    <label class="label" for="group-rename" i18n>Group name</label>
                    <input
                      id="group-rename"
                      class="input"
                      type="text"
                      autocomplete="off"
                      [maxLength]="maxName"
                      [value]="renameValue()"
                      (input)="renameValue.set($any($event.target).value)"
                      (keydown.escape)="$event.stopPropagation(); renaming.set(false)"
                      data-testid="group-rename-input"
                    />
                  </div>
                  <button
                    type="submit"
                    class="btn btn-primary btn-sm"
                    [disabled]="busy() || !oneLine(renameValue())"
                    data-testid="group-rename-save"
                    i18n
                  >
                    Save
                  </button>
                  <button
                    type="button"
                    class="btn btn-ghost btn-sm"
                    (click)="renaming.set(false)"
                    i18n
                  >
                    Cancel
                  </button>
                </form>
              } @else {
                <div class="min-w-0">
                  <h2 class="section-title truncate text-base" data-testid="group-title">
                    {{ d.name }}
                  </h2>
                  <p class="text-xs text-fg-3" i18n>
                    Made by
                    {{
                      d.createdBy.name // i18n(ph="name")
                    }}
                    on
                    {{
                      d.createdAt | regionDate: 'longDate' // i18n(ph="date")
                    }}
                  </p>
                </div>
                @if (d.canManage) {
                  <div class="flex gap-2">
                    <button
                      type="button"
                      class="btn btn-ghost btn-sm"
                      (click)="startRename(d)"
                      [disabled]="busy()"
                      data-testid="group-rename"
                      i18n
                    >
                      Rename
                    </button>
                    <button
                      type="button"
                      class="btn btn-danger-subtle btn-sm"
                      (click)="confirmDelete.set(true)"
                      [disabled]="busy()"
                      data-testid="group-delete"
                      i18n
                    >
                      Delete group
                    </button>
                  </div>
                }
              }
            </div>

            <h3 class="section-title mt-6 text-sm" id="group-people-title" i18n>People</h3>
            @if (d.canManage) {
              <app-people-picker class="mt-2 max-w-xl" [find]="find" (picked)="add(d, $event)" />
            }
            <ul
              class="card-flush mt-3"
              aria-labelledby="group-people-title"
              data-testid="group-members"
            >
              @for (member of d.members; track member.user.id) {
                <li class="list-row gap-3" data-testid="group-member">
                  <span class="avatar size-7 text-xs" aria-hidden="true">{{
                    avatar(member.user.name)
                  }}</span>
                  <div class="min-w-0 flex-1">
                    <p class="flex min-w-0 items-center gap-1.5 text-sm text-fg">
                      <span class="truncate">{{ member.user.name }}</span>
                      <span class="badge shrink-0">{{
                        member.isMember && member.role ? roleName(member.role) : text.guest
                      }}</span>
                    </p>
                  </div>
                  @if (d.canManage) {
                    <button
                      type="button"
                      class="btn btn-ghost btn-sm shrink-0"
                      (click)="remove(d, member)"
                      [disabled]="busy()"
                      data-testid="group-member-remove"
                      i18n
                    >
                      Remove<span class="sr-only">
                        {{
                          member.user.name // i18n(ph="name")
                        }}</span
                      >
                    </button>
                  }
                </li>
              } @empty {
                <li class="list-row text-sm text-fg-3" data-testid="group-members-none">
                  <ng-container i18n>Nobody yet.</ng-container>
                  @if (d.canManage) {
                    &ngsp;<ng-container i18n>Find people by name or email above.</ng-container>
                  }
                </li>
              }
            </ul>

            <h3 class="section-title mt-6 text-sm" id="group-documents-title" i18n>
              Shared with this group
            </h3>
            <ul
              class="card-flush mt-2"
              aria-labelledby="group-documents-title"
              data-testid="group-documents"
            >
              @for (doc of d.documents; track doc.shareId) {
                <li class="list-row gap-3" data-testid="group-document">
                  <div class="min-w-0 flex-1">
                    @if (doc.isTrashed) {
                      <p class="truncate text-sm text-fg-2">
                        {{ doc.title || text.untitled }}
                        <span class="badge" i18n>In the trash</span>
                      </p>
                    } @else {
                      <a
                        class="link block truncate text-sm underline"
                        [routerLink]="['/w', slug(), 'd', doc.documentId]"
                        >{{ doc.title || text.untitled }}</a
                      >
                    }
                  </div>
                  <span class="shrink-0 text-xs text-fg-3">{{ accessLabel(doc.access) }}</span>
                </li>
              } @empty {
                <li class="list-row text-sm text-fg-3" data-testid="group-documents-none" i18n>
                  No documents yet. Share one with this group from its Share dialog.
                </li>
              }
            </ul>
            @if (d.documentCount > d.documents.length) {
              <p class="hint" i18n>
                The newest
                {{
                  d.documents.length // i18n(ph="shown")
                }}
                of
                {{
                  d.documentCount // i18n(ph="total")
                }}
                documents.
              </p>
            }
          }
        </section>
      }
      <p class="sr-only" role="status" aria-live="polite" data-testid="groups-status">
        {{ announcement() }}
      </p>
    </div>

    @if (confirmDelete() && detail(); as d) {
      <app-confirm-dialog
        [title]="text.deleteTitle"
        [message]="deleteMessage(d)"
        [confirmLabel]="text.deleteGroup"
        [busy]="busy()"
        (confirmed)="delete(d)"
        (cancelled)="confirmDelete.set(false)"
      />
    }
  `,
})
export class GroupsPageComponent {
  readonly workspaces = inject(WorkspaceService);
  private readonly api = inject(SharingApiService);
  private readonly picker = viewChild(PeoplePicker);

  readonly maxName = MAX_GROUP_NAME;
  readonly oneLine = oneLine;

  readonly groups = signal<ShareGroup[]>([]);
  readonly status = signal<'loading' | 'ready' | 'error'>('loading');
  readonly selectedId = signal<string | null>(null);
  readonly detail = signal<ShareGroupDetail | null>(null);
  readonly detailStatus = signal<'loading' | 'ready' | 'error'>('loading');
  readonly busy = signal(false);
  readonly newName = signal('');
  readonly renaming = signal(false);
  readonly renameValue = signal('');
  readonly confirmDelete = signal(false);
  readonly announcement = signal('');

  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  /** Answers to an older request (another workspace or group) are dropped. */
  private request = 0;
  private detailRequest = 0;

  constructor() {
    effect(() => {
      const slug = this.workspaces.current()?.slug;
      if (slug) {
        untracked(() => {
          this.selectedId.set(null);
          this.detail.set(null);
          this.reload();
        });
      }
    });
  }

  readonly roleName = roleName;
  readonly accessLabel = accessLabel;
  readonly text = {
    group: $localize`Group`,
    guest: $localize`Guest`,
    untitled: $localize`Untitled`,
    deleteTitle: $localize`Delete this group?`,
    deleteGroup: $localize`Delete group`,
  };

  avatar(name: string): string {
    return initial(name);
  }

  peopleCount(count: number): string {
    return count === 1 ? $localize`1 person` : $localize`${count}:count: people`;
  }

  documentCount(count: number): string {
    return count === 0
      ? $localize`not shared yet`
      : count === 1
        ? $localize`shared with 1 document`
        : $localize`shared with ${count}:count: documents`;
  }

  deleteMessage(d: ShareGroupDetail): string {
    const documents =
      d.documentCount === 1
        ? $localize`1 document`
        : $localize`${d.documentCount}:count: documents`;
    return d.documentCount === 0
      ? $localize`“${d.name}:group:” goes for good. It isn't shared with any document.`
      : $localize`“${d.name}:group:” goes for good. Everyone in it (${this.peopleCount(d.members.length)}:people:) loses the access it gave them to ${documents}:documents: at once. Their own shares stay.`;
  }

  reload(): void {
    const request = ++this.request;
    this.status.set('loading');
    this.api.groups().subscribe({
      next: (groups) => {
        if (request !== this.request) return;
        this.groups.set(groups);
        this.status.set('ready');
      },
      error: () => {
        if (request === this.request) this.status.set('error');
      },
    });
  }

  select(group: ShareGroup): void {
    if (this.selectedId() === group.id) {
      this.selectedId.set(null);
      this.detail.set(null);
      return;
    }
    this.selectedId.set(group.id);
    this.detail.set(null);
    this.renaming.set(false);
    this.loadDetail();
  }

  /** Reads the selected group again; the page keeps showing what it has meanwhile, so the people field keeps focus. */
  loadDetail(): void {
    const id = this.selectedId();
    if (!id) return;
    const request = ++this.detailRequest;
    this.detailStatus.set('loading');
    this.api.group(id).subscribe({
      next: (detail) => {
        if (request !== this.detailRequest) return;
        this.detail.set(detail);
        this.detailStatus.set('ready');
      },
      error: () => {
        if (request === this.detailRequest) this.detailStatus.set('error');
      },
    });
  }

  create(): void {
    const name = oneLine(this.newName());
    if (!name) return;
    this.run(this.api.createGroup(name), (group) => {
      this.newName.set('');
      this.selectedId.set(group.id);
      this.detail.set(null);
      this.loadDetail();
      return $localize`Group ${group.name}:group: made. Add people to it next.`;
    });
  }

  startRename(d: ShareGroupDetail): void {
    this.renameValue.set(d.name);
    this.renaming.set(true);
  }

  rename(d: ShareGroupDetail): void {
    const name = oneLine(this.renameValue());
    if (!name) return;
    this.run(this.api.renameGroup(d.id, name), (group) => {
      this.renaming.set(false);
      this.loadDetail();
      return $localize`Renamed to ${group.name}:group:.`;
    });
  }

  delete(d: ShareGroupDetail): void {
    this.run(this.api.deleteGroup(d.id), () => {
      this.confirmDelete.set(false);
      this.selectedId.set(null);
      this.detail.set(null);
      return $localize`Group ${d.name}:group: deleted.`;
    });
  }

  /** Members and guests by name, or anyone with an account by their exact email. */
  readonly find = (query: string): Observable<ShareCandidate[]> =>
    this.api.groupCandidates(this.detail()!.id, query).pipe(
      map((found) =>
        found.map((p) => ({
          id: p.userId,
          name: p.name,
          detail: p.isMember && p.role ? this.roleName(p.role) : this.text.guest,
        }))
      )
    );

  add(d: ShareGroupDetail, candidate: ShareCandidate): void {
    this.run(this.api.addGroupMember(d.id, candidate.id), () => {
      this.picker()?.clear();
      this.loadDetail();
      return $localize`${candidate.name}:name: added to ${d.name}:group:.`;
    });
  }

  remove(d: ShareGroupDetail, member: ShareGroupMember): void {
    this.run(this.api.removeGroupMember(d.id, member.user.id), () => {
      this.loadDetail();
      return $localize`${member.user.name}:name: removed from ${d.name}:group:.`;
    });
  }

  /**
   * Runs a change, then reads the groups again (counts follow). The error interceptor says what went wrong (a name
   * taken, a limit with its Upgrade link): here only the state is reset.
   */
  private run<T>(request: Observable<T>, done: (result: T) => string): void {
    if (this.busy()) return;
    this.busy.set(true);
    request.subscribe({
      next: (result) => {
        this.busy.set(false);
        this.announcement.set(done(result));
        this.reload();
      },
      error: () => {
        this.busy.set(false);
        this.confirmDelete.set(false);
      },
    });
  }
}
