import type { CheckRequestOutcome } from '@/api/sources';
import type { CheckInterval, ConnectorType, Source } from '@/api/types';

/** The check intervals, shortest first, with their length in minutes (`null` for Manual: never on a schedule). */
export const CHECK_INTERVALS: readonly {
  value: CheckInterval;
  label: string;
  minutes: number | null;
}[] = [
  { value: 'Every15Minutes', label: $localize`Every 15 minutes`, minutes: 15 },
  { value: 'Hourly', label: $localize`Every hour`, minutes: 60 },
  { value: 'Every6Hours', label: $localize`Every 6 hours`, minutes: 360 },
  { value: 'Daily', label: $localize`Every day`, minutes: 1440 },
  { value: 'Weekly', label: $localize`Every week`, minutes: 10080 },
  { value: 'Manual', label: $localize`Only when asked`, minutes: null },
];

/** What the server uses when a source doesn't say (and what a new source gets unless the floor is longer). */
const DEFAULT_CHECK_INTERVAL: CheckInterval = 'Daily';

/**
 * Whether the workspace may use `interval`: at least `floorMinutes` (the `min_check_interval` limit; null means no
 * floor). Manual is always allowed. The server also has its own floor (`Sources:MinCheckInterval`, not in
 * `/api/config`), so a shorter one can still be refused with 422 `check-interval-too-short`.
 */
export function intervalAllowed(interval: CheckInterval, floorMinutes: number | null): boolean {
  const minutes = CHECK_INTERVALS.find((i) => i.value === interval)?.minutes ?? null;
  return minutes === null || floorMinutes === null || minutes >= floorMinutes;
}

/** The default interval, or the shortest one the floor allows when the default is too short. */
export function defaultInterval(floorMinutes: number | null): CheckInterval {
  if (intervalAllowed(DEFAULT_CHECK_INTERVAL, floorMinutes)) {
    return DEFAULT_CHECK_INTERVAL;
  }
  return CHECK_INTERVALS.find((i) => intervalAllowed(i.value, floorMinutes))?.value ?? 'Manual';
}

export function intervalLabel(interval: CheckInterval): string {
  return CHECK_INTERVALS.find((i) => i.value === interval)?.label ?? interval;
}

/** Whether the schedule checks this kind of source at all: notes and uploads only change when someone edits them. */
export function hasCheckInterval(type: ConnectorType): boolean {
  return type !== 'Manual' && type !== 'StaticDoc';
}

const CONNECTOR_LABELS: Record<ConnectorType, string> = {
  WebPage: $localize`Web page`,
  GitHub: 'GitHub',
  Rss: $localize`RSS feed`,
  Api: 'API',
  StaticDoc: $localize`Document`,
  Manual: $localize`Notes`,
  GoogleDrive: 'Google Drive',
  Notion: 'Notion',
  Slack: 'Slack',
  Jira: 'Jira',
  Linear: 'Linear',
  InboundEmail: $localize`Email`,
  Confluence: 'Confluence',
};

export function connectorLabel(type: ConnectorType): string {
  return CONNECTOR_LABELS[type] ?? type;
}

/**
 * The address a source reads (a page, feed, endpoint, repository, file, channel or query), for the second line of a
 * list. It never shows secrets: credentials in a URL (`user:pass@`) are dropped, and an API's query string (where keys
 * often go) too, as are a Drive or Notion URL's.
 */
export function sourceTarget(source: Source): string | null {
  if (source.connectorType === 'InboundEmail') {
    return source.inboundAddress ?? null;
  }
  if (!source.connectionConfig || source.connectorType === 'Manual') {
    return null;
  }
  let config: Record<string, unknown>;
  try {
    config = JSON.parse(source.connectionConfig) as Record<string, unknown>;
  } catch {
    return null;
  }
  const text = (key: string) => (typeof config[key] === 'string' ? (config[key] as string) : null);
  switch (source.connectorType) {
    case 'WebPage':
      return displayUrl(text('url'));
    case 'Api':
      return displayUrl(text('url'), { pathOnly: true });
    case 'Rss':
      return displayUrl(text('feedUrl'));
    case 'GitHub':
      return text('owner') && text('repo') ? `${text('owner')}/${text('repo')}` : null;
    case 'StaticDoc':
      return text('fileName');
    case 'GoogleDrive':
      return text('name');
    case 'Notion':
      return displayUrl(text('page') ?? text('database'), { pathOnly: true });
    case 'Confluence':
      return displayUrl(text('page'), { pathOnly: true });
    case 'Slack':
      return text('channel');
    case 'Jira':
      return text('jql');
    case 'Linear':
      return text('team');
    default:
      return null;
  }
}

/** A URL without credentials; with `pathOnly`, only its origin and path. */
export function displayUrl(value: string | null, { pathOnly = false } = {}): string | null {
  if (!value) {
    return null;
  }
  let url: URL;
  try {
    url = new URL(value.trim());
  } catch {
    // Not a URL the browser can parse: still never show what looks like credentials, or anything after a `?`.
    const bare = value.trim().replace(/^([a-z][a-z0-9+.-]*:\/\/)[^/?#]*@/i, '$1');
    return pathOnly ? bare.split(/[?#]/)[0] : bare;
  }
  if (pathOnly) {
    // `origin` is "null" for schemes without one; the scheme stands in.
    return (url.origin === 'null' ? url.protocol : url.origin) + url.pathname;
  }
  url.username = '';
  url.password = '';
  return url.toString();
}

const CHECK_MESSAGES: Record<CheckRequestOutcome, string> = {
  Queued: $localize`A check is on its way.`,
  Merged: $localize`A check was already waiting. It runs soon.`,
  AfterRunning: $localize`A check is running now; another one follows it.`,
  NotRead: $localize`No live section reads this source, so it isn't checked.`,
  BackingOff: $localize`The last check failed. The next try is a little later.`,
};

/** What to say after "Check now". */
export function checkMessage(outcome: CheckRequestOutcome): string {
  return CHECK_MESSAGES[outcome] ?? CHECK_MESSAGES.Queued;
}
