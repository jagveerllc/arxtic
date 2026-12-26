import type { ActivityEntry, ActivityTarget } from '@/api/activity';
import type { CredentialProvider } from '@/api/sources';
import { PROVIDERS } from '@/features/sources/accounts/providers';

/** A piece of an activity sentence: plain text, a person's name, or what the entry is about. */
export type ActivityPart =
  | { kind: 'text'; text: string }
  | { kind: 'person'; name: string }
  | { kind: 'target'; target: ActivityTarget };

const LEVELS: Record<string, string> = {
  View: $localize`can view`,
  Comment: $localize`can comment`,
  Suggest: $localize`can suggest`,
  Edit: $localize`can edit`,
};

/** The provider's name as the Sources tab shows it ("GitHub"), else the slug as it is. */
export function providerName(slug: string): string {
  return PROVIDERS[slug as CredentialProvider]?.label ?? slug;
}

/** Where a sentence has the one who did it, the person it's about and its target: each is shown in its own way. */
const ACTOR = '\uE000';
const PERSON = '\uE001';
const TARGET = '\uE002';

/**
 * One entry as a sentence: who did what to whom (CONTRACTS C50.2). An erased actor is "A former member"; an action
 * this app doesn't know yet is shown by its name.
 */
export function activitySentence(entry: ActivityEntry): ActivityPart[] {
  const parts: Record<string, ActivityPart> = {
    [ACTOR]: { kind: 'person', name: entry.actor?.name ?? $localize`A former member` },
    [PERSON]: { kind: 'person', name: entry.person?.name ?? $localize`a former member` },
    [TARGET]: entry.target
      ? { kind: 'target', target: entry.target }
      : { kind: 'text', text: $localize`a document` },
  };
  return words(entry)
    .split(/([\uE000-\uE002])/)
    .filter(Boolean)
    .map((piece) => parts[piece] ?? { kind: 'text', text: piece });
}

function words(entry: ActivityEntry): string {
  const level = (value: string | null) => (value ? (LEVELS[value] ?? value) : $localize`no access`);
  const [from, to] = [level(entry.from), level(entry.to)];
  const group = entry.subject ?? '';
  const provider = providerName(entry.subject ?? '');
  // Which account it is ends the sentence, when the entry says: "…: GitHub (octocat)."
  const which = (sentence: string, name: string | null) =>
    provider ? `${sentence}: ${name ? `${provider} (${name})` : provider}.` : `${sentence}.`;
  switch (entry.action) {
    case 'share.added':
      return $localize`${ACTOR}:actor: shared ${TARGET}:document: with ${PERSON}:person: (${to}:access:).`;
    case 'share.changed':
      return $localize`${ACTOR}:actor: changed ${PERSON}:person:'s access to ${TARGET}:document: from ${from}:from: to ${to}:to:.`;
    case 'share.removed':
      return $localize`${ACTOR}:actor: stopped sharing ${TARGET}:document: with ${PERSON}:person:.`;
    case 'document.restricted':
      return $localize`${ACTOR}:actor: restricted ${TARGET}:document: to the people added to it.`;
    case 'document.opened':
      return $localize`${ACTOR}:actor: opened ${TARGET}:document: to everyone in the workspace.`;
    case 'link.created':
      return $localize`${ACTOR}:actor: turned on the link to ${TARGET}:document: (people with it ${to}:access:).`;
    case 'link.changed':
      return entry.from === entry.to
        ? $localize`${ACTOR}:actor: changed when the link to ${TARGET}:document: expires.`
        : $localize`${ACTOR}:actor: changed the link to ${TARGET}:document: from ${from}:from: to ${to}:to:.`;
    case 'link.revoked':
      return $localize`${ACTOR}:actor: turned off the link to ${TARGET}:document:.`;
    case 'link.redeemed':
      return $localize`${ACTOR}:actor: opened ${TARGET}:document: with its link (${to}:access:).`;
    case 'invitation.sent':
      return $localize`${ACTOR}:actor: invited someone by email to ${TARGET}:document: (${to}:access:).`;
    case 'invitation.withdrawn':
      return $localize`${ACTOR}:actor: withdrew an invitation to ${TARGET}:document:.`;
    case 'invitation.accepted':
      return $localize`${ACTOR}:actor: accepted an invitation to ${TARGET}:document: (${to}:access:).`;
    case 'group.created':
      return $localize`${ACTOR}:actor: created the group “${group}:group:”.`;
    case 'group.renamed':
      return $localize`${ACTOR}:actor: renamed the group “${entry.from}:from:” to “${entry.to}:to:”.`;
    case 'group.deleted':
      return $localize`${ACTOR}:actor: deleted the group “${group}:group:”.`;
    case 'group.member_added':
      return $localize`${ACTOR}:actor: added ${PERSON}:person: to the group “${group}:group:”.`;
    case 'group.member_removed':
      return $localize`${ACTOR}:actor: removed ${PERSON}:person: from the group “${group}:group:”.`;
    case 'group_share.added':
      return $localize`${ACTOR}:actor: shared ${TARGET}:document: with the group “${group}:group:” (${to}:access:).`;
    case 'group_share.changed':
      return $localize`${ACTOR}:actor: changed the group “${group}:group:”'s access to ${TARGET}:document: from ${from}:from: to ${to}:to:.`;
    case 'group_share.removed':
      return $localize`${ACTOR}:actor: stopped sharing ${TARGET}:document: with the group “${group}:group:”.`;
    case 'page.published':
      return $localize`${ACTOR}:actor: published ${TARGET}:document: as a public page.`;
    case 'page.changed':
      return $localize`${ACTOR}:actor: changed the public page of ${TARGET}:document:.`;
    case 'page.unpublished':
      return $localize`${ACTOR}:actor: unpublished the public page of ${TARGET}:document:.`;
    case 'account.connected':
      return which(
        $localize`${ACTOR}:actor: connected an account to the project ${TARGET}:project:`,
        entry.to
      );
    case 'account.disconnected':
      return which(
        entry.person
          ? $localize`${ACTOR}:actor: disconnected ${PERSON}:person:'s account from the project ${TARGET}:project:`
          : $localize`${ACTOR}:actor: disconnected an account from the project ${TARGET}:project:`,
        entry.from
      );
    case 'agent_token.created': {
      const key = $localize`${ACTOR}:actor: created the API key ${TARGET}:key:`;
      return `${key}${entry.to ? ` (${entry.to.split(' ').join(', ')})` : ''}.`;
    }
    case 'agent_token.revoked':
      return entry.person
        ? $localize`${ACTOR}:actor: revoked ${PERSON}:person:'s API key ${TARGET}:key:.`
        : $localize`${ACTOR}:actor: revoked the API key ${TARGET}:key:.`;
    case 'export.requested':
      return entry.target
        ? $localize`${ACTOR}:actor: exported the project ${TARGET}:project: as a zip.`
        : $localize`${ACTOR}:actor: exported the workspace as a zip.`;
    default:
      return `${ACTOR} ${entry.action}${entry.target ? ` ${TARGET}` : ''}.`;
  }
}
