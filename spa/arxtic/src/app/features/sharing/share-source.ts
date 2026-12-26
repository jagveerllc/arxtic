import type {
  ShareAdded,
  ShareCandidate,
  ShareEntry,
  ShareLinkChange,
  ShareOption,
  ShareSource,
  Sharing as Shown,
} from '@jagveerllc/platform/sharing';
import { formatDate } from '@jagveerllc/platform/i18n';
import { signal } from '@angular/core';
import { roleName } from '@jagveerllc/platform/shell';
import { type Observable, catchError, forkJoin, map, of, shareReplay, tap } from 'rxjs';
import type { ShareAccess, Sharing } from '@/api/sharing';
import type { SharingApiService } from '@/core/services/sharing-api';
import { accessLabel } from './access-label';
import { inSentence } from '@/shared/utils/words';

type Entry = ShareEntry & { kind: 'person' | 'group' | 'invitation' };
type Found = ShareCandidate & { group?: boolean; member?: boolean; invite?: boolean };

const option = (id: ShareAccess): ShareOption => ({ id, label: accessLabel(id) });
/** What the server takes for an address: one @ with something on both sides. */
const ADDRESS = /^[^\s@]+@[^\s@]+$/;
/** What anyone can be given, and the link. */
const forAnyone = (['View', 'Comment', 'Suggest'] as const).map(option);

/**
 * One document for the share dialog: the people and groups it is shared with, who in the workspace can open it, and the
 * link for signed-in people. A share gives Edit only on a restricted document, to members: elsewhere their role does.
 */
export class DocumentShares implements ShareSource {
  /** Only people added to it, and Owners and Admins, open it (C16.9). */
  private readonly restricted = signal(false);
  readonly audiences: readonly ShareOption[] | undefined;
  readonly linkLevels = forAnyone;
  /** The workspace's groups, read once. */
  private readonly groups;

  constructor(
    private readonly api: SharingApiService,
    private readonly documentId: string,
    readonly title: string,
    private readonly workspace: string,
    /** Others can be in the workspace: it can be kept from them. */
    team: boolean,
    /** Gets who has access, each time it was read. */
    private readonly loaded: (sharing: Sharing) => void
  ) {
    if (team)
      this.audiences = [
        { id: 'workspace', label: $localize`Everyone in ${workspace}:workspace:` },
        {
          id: 'restricted',
          label: $localize`Only people added here`,
          detail: $localize`The link and a public page keep working. Live sections in other documents don't read from this one.`,
        },
      ];
    this.groups = api.groups().pipe(
      catchError(() => of([])),
      shareReplay(1)
    );
  }

  get description(): string {
    return this.restricted()
      ? $localize`Only the people and groups added here, and the Owners and Admins of ${this.workspace}:workspace:, can open this document.`
      : $localize`Everyone in ${this.workspace}:workspace: can read this document. Share it with others to let them view it, comment or suggest changes.`;
  }

  get levels(): readonly ShareOption[] {
    return this.restricted() ? [...forAnyone, option('Edit')] : forAnyone;
  }

  load(): Observable<Shown> {
    return this.api.sharing(this.documentId).pipe(
      tap((sharing) => {
        this.restricted.set(sharing.restricted);
        this.loaded(sharing);
      }),
      map(shown)
    );
  }

  setAudience(audience: string): Observable<unknown> {
    return this.api.setRestricted(this.documentId, audience === 'restricted');
  }

  /**
   * People in the workspace who can't edit it yet and groups by name, one person outside it by their exact email, or,
   * when nobody here has that email, an invitation to it.
   */
  find(query: string): Observable<Found[]> {
    const people = this.api.candidates(this.documentId, query).pipe(
      map((found) =>
        found.map((p): Found => {
          const who = p.isMember ? roleName(p.role ?? 'Member') : $localize`Guest`;
          return {
            id: p.userId,
            name: p.name,
            detail: p.currentAccess ? `${who}, ${inSentence(accessLabel(p.currentAccess))}` : who,
            member: p.isMember,
          };
        })
      )
    );
    const groups = this.groups.pipe(
      map((all) =>
        all
          .filter((g) => g.name.toLowerCase().includes(query.toLowerCase()))
          .map((g): Found => ({
            id: g.id,
            name: g.name,
            detail: groupDetail(g.memberCount),
            group: true,
          }))
      )
    );
    return forkJoin([people, groups]).pipe(
      map((found) => found.flat()),
      map((found) =>
        !found.length && ADDRESS.test(query)
          ? [{ id: query, name: query, detail: $localize`Invite by email`, invite: true }]
          : found
      )
    );
  }

  add(to: Found, level: string): Observable<ShareAdded | unknown> {
    const { group, member, invite, id, name } = to;
    if (invite) return this.invite(id, (level === 'Edit' ? 'Suggest' : level) as ShareAccess);
    if (group) return this.api.shareWithGroup(this.documentId, id, level as ShareAccess);
    const share = (access: ShareAccess, why: string) =>
      this.api.share(this.documentId, id, access).pipe(
        map(() => ({
          note: $localize`Shared with ${name}:name: (${accessLabel(access)}:access:): ${why}:reason:`,
        }))
      );
    if (!member && level === 'Edit')
      return share('Suggest', $localize`only people in ${this.workspace}:workspace: can edit.`);
    // A Viewer reads every document already, so a share can only let them comment.
    if (member && level === 'View' && !this.restricted())
      return share('Comment', $localize`they can already view it through their workspace role.`);
    return this.api.share(this.documentId, id, level as ShareAccess);
  }

  /** Accounts sends the email. When it couldn't, the dialog shows the link to pass on. */
  private invite(address: string, access: ShareAccess): Observable<ShareAdded> {
    return this.api.invite(this.documentId, address, access).pipe(
      map(({ sent, url }) =>
        sent
          ? {
              note: $localize`Invitation sent to ${address}:address:. It opens when they sign in with that address.`,
            }
          : { link: url }
      )
    );
  }

  setLevel({ id, kind }: Entry, level: string): Observable<unknown> {
    const access = level as ShareAccess;
    return kind === 'group'
      ? this.api.updateGroupShare(id, access)
      : this.api.updateShare(id, access);
  }

  remove({ id, kind }: Entry): Observable<unknown> {
    if (kind === 'invitation') return this.api.withdrawInvitation(id);
    return kind === 'group' ? this.api.removeGroupShare(id) : this.api.removeShare(id);
  }

  setLink(link: ShareLinkChange | null): Observable<unknown> {
    if (!link) return this.api.revokeLink(this.documentId);
    return this.api.setLink(this.documentId, {
      access: link.level as ShareAccess,
      expiresAt: link.expiresAt,
      rotate: link.renew,
    });
  }
}

function shown({
  restricted,
  canManage,
  shares,
  groups,
  invitations,
  link,
  guests,
}: Sharing): Shown {
  const people = shares.map((share): Entry => {
    const byLink = share.source === 'Link';
    const name = share.user.name;
    return {
      id: share.id,
      name,
      detail: [!share.isMember && $localize`Guest`, byLink && $localize`opened the link`]
        .filter(Boolean)
        .join(', '),
      level: share.access,
      levels: share.isMember ? undefined : forAnyone,
      fixed: byLink,
      removal: byLink
        ? $localize`${name}:name: opened the link. Removing them closes the document for them; they can open the link again while it's on.`
        : undefined,
      kind: 'person',
    };
  });
  const teams = groups.map(({ id, group, access }): Entry => ({
    id,
    name: group.name,
    detail: groupDetail(group.memberCount),
    level: access,
    removal: $localize`Everyone in ${group.name}:name: loses the access this group gave them, at once. Their own shares stay.`,
    kind: 'group',
  }));
  const invited = invitations.map(({ id, address, access, expiresAt }): Entry => ({
    id,
    name: address,
    detail: $localize`Invited, until ${formatDate(expiresAt)}:date:`,
    level: access,
    fixed: true,
    removal: $localize`The invitation to ${address}:address: stops working.`,
    kind: 'invitation',
  }));
  const count = guests.count === 1 ? $localize`1 guest` : $localize`${guests.count}:count: guests`;
  const used =
    guests.limit === null ? count : $localize`${count}:guests: of ${guests.limit}:limit:`;
  return {
    canManage,
    audience: restricted ? 'restricted' : 'workspace',
    entries: [...people, ...teams, ...invited],
    link: link && {
      url: link.url,
      level: link.access,
      expiresAt: link.expiresAt,
      opened: link.redemptions,
    },
    note: $localize`${used}:guests: in this workspace. Guests are people outside it, and never take a seat.`,
  };
}

function groupDetail(members: number): string {
  return members === 1 ? $localize`Group, 1 person` : $localize`Group, ${members}:members: people`;
}
