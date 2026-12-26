import type {
  ChangesMode,
  JobEvent,
  LiveSection,
  Rhythm,
  RhythmKind,
  RunTrigger,
  SectionInput,
  SectionMode,
  Weekday,
} from '@/api/sections';
import { region } from '@jagveerllc/platform/i18n';
import { counted } from '@/shared/utils/words';

/** A run this page started (Update now), followed over the job stream. */
export interface RunProgress {
  /** Null until `POST run` answers. */
  jobId: string | null;
  /** `starting` until the stream's first event. */
  event: JobEvent | 'starting';
  /** The run was already going: another one was recorded to follow it (C11 `followUp`). */
  followUp: boolean;
}

/**
 * How a run this page followed ended, shown in the header for a few seconds. `lost`: the job stream couldn't be
 * followed, so the run goes on without progress here (the section's state is polled).
 */
export interface RunOutcome {
  event: 'succeeded' | 'no_change' | 'skipped' | 'failed' | 'lost';
  message: string | null;
  suggestionId: string | null;
}

/** What the header shows, most pressing first. */
export type HeaderState =
  | 'loading'
  | 'missing'
  | 'detached'
  | 'running'
  | 'failing'
  | 'stale'
  | 'waiting'
  | 'cannotCheck'
  | 'paused'
  | 'notFilled'
  | 'due'
  | 'waitingOnInput'
  | 'kept'
  | 'upToDate';

export type Tone = 'neutral' | 'accent' | 'success' | 'warning' | 'danger' | 'info';

export interface HeaderStatus {
  state: HeaderState;
  label: string;
  tone: Tone;
}

export const MODE_LABELS: Record<SectionMode, string> = {
  KeepCurrent: $localize`Keep current`,
  AddItems: $localize`Add new items`,
  Watch: $localize`Watch`,
};

export const MODE_HINTS: Record<SectionMode, string> = {
  KeepCurrent: $localize`Rewrites the section so it stays true to its sources.`,
  AddItems: $localize`Adds new entries (feed items, releases, issues) and keeps the old ones.`,
  Watch: $localize`Never edits. Marks the section stale when its inputs change, so you can review what you wrote.`,
};

export const CHANGES_LABELS: Record<ChangesMode, string> = {
  AskFirst: $localize`Ask first`,
  ApplyAutomatically: $localize`Apply automatically`,
};

export const RHYTHM_LABELS: Record<RhythmKind, string> = {
  OnChange: $localize`On change`,
  Daily: $localize`Daily`,
  Weekly: $localize`Weekly`,
};

export const WEEKDAYS: Weekday[] = [
  'Monday',
  'Tuesday',
  'Wednesday',
  'Thursday',
  'Friday',
  'Saturday',
  'Sunday',
];

/** A day of the week in the reader's language. */
export function weekdayLabel(day: Weekday): string {
  // 1 January 2024 was a Monday.
  const date = Date.UTC(2024, 0, 1 + WEEKDAYS.indexOf(day));
  const format = { weekday: 'long', timeZone: 'UTC' } as const;
  return new Intl.DateTimeFormat(region().locale ?? 'en', format).format(date);
}

const PROGRESS_LABELS: Record<RunProgress['event'], string> = {
  starting: $localize`Starting an update…`,
  queued: $localize`Waiting to run…`,
  checking_sources: $localize`Checking sources…`,
  calling_llm: $localize`Writing the update…`,
  applying: $localize`Applying…`,
  running: $localize`Updating…`,
  succeeded: $localize`Updated`,
  no_change: $localize`No changes`,
  skipped: $localize`Skipped`,
  failed: $localize`Update failed`,
};

/** The job stream's phase, in words. */
export function progressLabel(progress: RunProgress): string {
  return PROGRESS_LABELS[progress.event];
}

/** How a followed run ended, in words. */
export function outcomeLabel(outcome: RunOutcome): string {
  switch (outcome.event) {
    case 'succeeded':
      return outcome.suggestionId ? $localize`Update ready to review` : $localize`Updated`;
    case 'no_change':
      return $localize`Checked: nothing changed`;
    case 'skipped':
      return outcome.message ? $localize`Skipped: ${outcome.message}:message:` : $localize`Skipped`;
    case 'failed':
      return outcome.message
        ? $localize`Update failed: ${outcome.message}:message:`
        : $localize`Update failed`;
    case 'lost':
      return $localize`Update queued. The section changes when it’s done.`;
  }
}

/**
 * Whether a run calls the model (as the API's `SectionRunPolicy.NeedsModel`): Keep current always; Add new items
 * only with an instruction; Watch only for "Suggest an update" (a manual run).
 */
export function needsModel(
  section: Pick<LiveSection, 'mode' | 'instruction'>,
  trigger: RunTrigger
): boolean {
  switch (section.mode) {
    case 'KeepCurrent':
      return true;
    case 'AddItems':
      return section.instruction.trim().length > 0;
    case 'Watch':
      return trigger === 'Manual';
  }
}

/** "in 20 minutes", "in 3 days"; null once the time has come. */
export function untilLabel(at: string, now: number = Date.now()): string | null {
  const ms = new Date(at).getTime() - now;
  if (!Number.isFinite(ms) || ms <= 60_000) return null;
  const until = new Intl.RelativeTimeFormat(region().locale ?? 'en');
  const minutes = Math.round(ms / 60_000);
  if (minutes < 60) return until.format(minutes, 'minute');
  const hours = Math.round(minutes / 60);
  return hours < 48 ? until.format(hours, 'hour') : until.format(Math.round(hours / 24), 'day');
}

/**
 * The header's state. A run this page follows wins; then the section's own status (Detached, Paused) and state.
 * Paused shows only when nothing else needs attention.
 */
export function headerStatus(
  section: LiveSection | undefined,
  loaded: boolean,
  progress: RunProgress | null
): HeaderStatus {
  if (progress) return { state: 'running', label: progressLabel(progress), tone: 'info' };
  if (!section) {
    return loaded
      ? { state: 'missing', label: $localize`Not set up`, tone: 'neutral' }
      : { state: 'loading', label: '', tone: 'neutral' };
  }
  if (section.status === 'Detached')
    return { state: 'detached', label: $localize`Detached`, tone: 'neutral' };
  switch (section.state) {
    case 'Running':
      return { state: 'running', label: $localize`Updating…`, tone: 'info' };
    case 'Failing':
      return { state: 'failing', label: $localize`Failing`, tone: 'danger' };
    case 'Stale':
      return { state: 'stale', label: $localize`Stale`, tone: 'warning' };
    case 'ChangesWaiting': {
      const count = Math.max(1, section.pendingSuggestionIds.length);
      return { state: 'waiting', label: counted.changesWaiting(count), tone: 'accent' };
    }
    case 'CannotCheck':
      return { state: 'cannotCheck', label: $localize`Can’t be checked`, tone: 'warning' };
  }
  if (section.status === 'Paused')
    return { state: 'paused', label: $localize`Paused`, tone: 'neutral' };
  switch (section.state) {
    case 'NotFilled':
      return { state: 'notFilled', label: $localize`Not filled yet`, tone: 'neutral' };
    case 'UpdateDue': {
      const until = section.nextRunAt && untilLabel(section.nextRunAt);
      return {
        state: 'due',
        label: until ? $localize`Update due ${until}:until:` : $localize`Update due`,
        tone: 'info',
      };
    }
    case 'WaitingOnInput': {
      const read = section.inputs.filter((i) => i.enabled && i.kind === 'Section');
      const name = read.length === 1 ? read[0].name : $localize`another section`;
      return {
        state: 'waitingOnInput',
        label: $localize`Waiting on ${name}:name:`,
        tone: 'warning',
      };
    }
    case 'KeptAsWritten':
      return { state: 'kept', label: $localize`Kept as written`, tone: 'neutral' };
  }
  return { state: 'upToDate', label: $localize`Up to date`, tone: 'success' };
}

/** "2 sources", "1 source, 1 section", or "No sources". Disabled inputs don't count. */
export function inputSummary(inputs: SectionInput[]): string {
  const sources = inputs.filter((i) => i.enabled && i.kind === 'Source').length;
  const sections = inputs.filter((i) => i.enabled && i.kind === 'Section').length;
  const parts = [
    sources ? counted.sources(sources) : '',
    sections ? counted.sections(sections) : '',
  ].filter(Boolean);
  return parts.length ? parts.join(', ') : $localize`No sources`;
}

/** "On change", "Daily at 09:00 (Europe/Berlin)", "Weekly on Monday at 09:00 (UTC)". */
export function rhythmLabel(rhythm: Rhythm): string {
  if (rhythm.kind === 'OnChange') return $localize`When a source changes`;
  const day = weekdayLabel(rhythm.weekday ?? 'Monday');
  return [
    rhythm.kind === 'Daily' ? $localize`Daily` : $localize`Weekly on ${day}:weekday:`,
    rhythm.time && $localize`:a time of day:at ${rhythm.time}:time:`,
    rhythm.timezone && `(${rhythm.timezone})`,
  ]
    .filter(Boolean)
    .join(' ');
}

/** The browser's IANA time zone, else UTC. */
export function localTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  } catch {
    return 'UTC';
  }
}

/**
 * The reader's time zone for a create-from-template request, or null to leave it out (the server then uses UTC):
 * an empty zone, `Etc/Unknown`, or one the browser's own list doesn't have would be refused (400), and the
 * document couldn't be created at all (C14).
 */
export function templateTimeZone(
  zone: string = reportedTimeZone(),
  supported: string[] | null = supportedTimeZones()
): string | null {
  const value = zone.trim();
  if (!value || value === 'Etc/Unknown') return null;
  if (supported && value !== 'UTC' && !supported.includes(value)) return null;
  return value;
}

function reportedTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone ?? '';
  } catch {
    return '';
  }
}

/** `Intl.supportedValuesOf('timeZone')`, or null where the browser doesn't have it. */
function supportedTimeZones(): string[] | null {
  try {
    const intl = Intl as unknown as { supportedValuesOf?: (key: string) => string[] };
    return intl.supportedValuesOf ? intl.supportedValuesOf('timeZone') : null;
  } catch {
    return null;
  }
}

let zones: string[] | null = null;

/** Every IANA time zone the browser knows, UTC first. */
export function timeZones(): string[] {
  if (!zones) {
    let list: string[];
    try {
      const intl = Intl as unknown as { supportedValuesOf?: (key: string) => string[] };
      list = intl.supportedValuesOf?.('timeZone') ?? [];
    } catch {
      list = [];
    }
    zones = ['UTC', ...list.filter((z) => z !== 'UTC')];
  }
  return zones;
}

/** A section's time zone may be one the browser doesn't list (another device chose it): keep it selectable. */
export function timeZoneOptions(current: string): string[] {
  const list = timeZones();
  return current && !list.includes(current) ? [current, ...list] : list;
}
