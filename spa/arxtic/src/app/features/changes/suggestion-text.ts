import type { Citation, Suggestion, SuggestionEdit } from '@/api/sections';

/** Why an edit was flagged (C8 verdicts, and the automatic mode's guardrails), in words. */
export function reasonLabel(reason: string): string {
  switch (reason) {
    case 'NoCitation':
      return $localize`No source is cited for it.`;
    case 'CitationNotFound':
      return $localize`A quote it cites wasn't found in the source.`;
    case 'UnsupportedNumber':
      return $localize`It has a figure the sources don't show.`;
    case 'HiddenCharacters':
      return $localize`It has characters that don't show, which can change how it reads.`;
    case 'UnsupportedLink':
      return $localize`It has a link the sources don't show.`;
    case 'SourcesDisagree':
      return $localize`The sources disagree on this. Check what the other one says.`;
    case 'LargeDeletion':
      return $localize`It removes much of the section.`;
    case 'CumulativeDeletion':
      return $localize`Together with the updates since someone last reviewed this section, it removes much of it.`;
    case 'OutsideScope':
      return $localize`It changes text outside what it was allowed to change.`;
    case 'SectionNode':
      return $localize`It replaces or removes a live section itself.`;
    case 'PersonEdited':
    case 'EditedDuringRun':
      return $localize`Someone edited this part while the update was being written.`;
  }
  const words = reason.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase();
  return words
    ? `${words.charAt(0).toUpperCase()}${words.slice(1)}.`
    : $localize`:a suggested change:Flagged.`;
}

/** Why an edit couldn't be applied to the document (C3's conflict reasons), in words. */
export function conflictLabel(reason: string | null): string {
  switch (reason) {
    case 'hash-mismatch':
      return $localize`The text changed while the update was being written.`;
    case 'pending-suggestion':
      return $localize`That text already has a suggestion waiting.`;
    case 'section-node':
      return reasonLabel('SectionNode');
    case 'invalid-markdown':
      return $localize`Its text can't be shown in that place.`;
    default:
      return $localize`The text it changes isn't there any more.`;
  }
}

/** Who suggested it: the section ("Live section · Pricing"), the assistant, an agent or a person. */
export function authorLabel(
  suggestion: Suggestion,
  sectionTitle: string | null,
  userId: string | null = null
): string {
  if (suggestion.author.kind === 'Section')
    return sectionTitle
      ? $localize`Live section · ${sectionTitle}:title:`
      : $localize`Live section`;
  const name = suggestion.author.name || $localize`Someone`;
  return isOwnSuggestion(suggestion, userId) ? $localize`${name}:name: (you)` : name;
}

/**
 * What `action` did to a suggestion, in words: a person's suggestion that its author rejected was withdrawn (C20.4).
 * One that still waits was resolved in part.
 */
export function resolvedLabel(suggestion: Suggestion, action: 'accept' | 'reject'): string {
  const own = isOwnSuggestion(suggestion, suggestion.resolvedBy?.id ?? null);
  if (suggestion.status === 'Rejected' && own) return $localize`:a suggested change:Withdrawn`;
  return action === 'accept'
    ? $localize`:a suggested change:Accepted`
    : $localize`:a suggested change:Rejected`;
}

/** A person's suggestion made by `userId` (suggesting mode, C20): they can withdraw it. */
export function isOwnSuggestion(suggestion: Suggestion, userId: string | null): boolean {
  return suggestion.author.kind === 'Person' && !!userId && suggestion.author.userId === userId;
}

/** A citation's link, only when it's a web address: anything else (`javascript:`, data) is never a link. */
export function citationHref(citation: Citation): string | null {
  if (!citation.url) return null;
  try {
    const url = new URL(citation.url);
    return url.protocol === 'https:' || url.protocol === 'http:' ? url.href : null;
  } catch {
    return null;
  }
}

/** A source that edits cite, with every quote from it. */
export interface CitedSource {
  source: Citation;
  quotes: string[];
}

/**
 * What the edits cite, one entry for each source however many of its lines they rest on. Quotes that were found in it
 * stay apart from those that weren't. A quoted table row loses its outer bars.
 */
export function citedSources(edits: SuggestionEdit[]): CitedSource[] {
  const cited = new Map<string, CitedSource>();
  for (const source of edits.flatMap((edit) => edit.citations)) {
    const { sourceId, sectionId, name, verified, disagrees = false } = source;
    const key = JSON.stringify([sourceId ?? sectionId ?? name, verified, disagrees]);
    const { quotes } = cited.get(key) ?? cited.set(key, { source, quotes: [] }).get(key)!;
    const quote = source.quote.replace(/^\|\s*|\s*\|$/g, '');
    if (quote && !quotes.includes(quote)) quotes.push(quote);
  }
  return [...cited.values()];
}

/** Edits that couldn't be applied, such as when the block changed before the update reached the document. */
export function conflicts(suggestion: Suggestion): SuggestionEdit[] {
  return suggestion.edits.filter((e) => e.status === 'Conflict');
}
