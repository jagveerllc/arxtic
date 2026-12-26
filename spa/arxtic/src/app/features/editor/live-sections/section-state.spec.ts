import {
  headerStatus,
  inputSummary,
  needsModel,
  outcomeLabel,
  progressLabel,
  rhythmLabel,
  templateTimeZone,
  timeZoneOptions,
} from './section-state';
import { testSection } from './testing';

describe('section state', () => {
  it('puts a run this page follows first, then Detached, then the state, and Paused last', () => {
    expect(
      headerStatus(testSection({ state: 'Stale' }), true, {
        jobId: 'j',
        event: 'calling_llm',
        followUp: false,
      })
    ).toEqual({
      state: 'running',
      label: 'Writing the update…',
      tone: 'info',
    });
    expect(
      headerStatus(testSection({ status: 'Detached', state: 'Stale' }), true, null).state
    ).toBe('detached');
    expect(headerStatus(testSection({ state: 'Running' }), true, null).label).toBe('Updating…');
    expect(
      headerStatus(testSection({ state: 'Failing', status: 'Paused' }), true, null).state
    ).toBe('failing');
    expect(headerStatus(testSection({ state: 'Stale' }), true, null)).toEqual({
      state: 'stale',
      label: 'Stale',
      tone: 'warning',
    });
    expect(
      headerStatus(
        testSection({ state: 'ChangesWaiting', pendingSuggestionIds: ['a'] }),
        true,
        null
      ).label
    ).toBe('1 change waiting');
    expect(
      headerStatus(
        testSection({ state: 'ChangesWaiting', pendingSuggestionIds: ['a', 'b', 'c'] }),
        true,
        null
      ).label
    ).toBe('3 changes waiting');
    expect(headerStatus(testSection({ status: 'Paused' }), true, null).state).toBe('paused');
    // Paused hides an update that is due, never that nothing can be checked.
    expect(
      headerStatus(testSection({ status: 'Paused', state: 'UpdateDue' }), true, null).state
    ).toBe('paused');
    expect(
      headerStatus(testSection({ status: 'Paused', state: 'CannotCheck' }), true, null).label
    ).toBe('Can’t be checked');
    expect(headerStatus(testSection({ state: 'NotFilled' }), true, null).label).toBe(
      'Not filled yet'
    );
    expect(headerStatus(testSection({ state: 'KeptAsWritten' }), true, null).label).toBe(
      'Kept as written'
    );
    expect(headerStatus(testSection({ state: 'UpdateDue' }), true, null).label).toBe('Update due');
    const reads = (...names: string[]) =>
      names.map((name) => ({ kind: 'Section' as const, sectionId: name, name, enabled: true }));
    const waitingOn = (...names: string[]) =>
      headerStatus(testSection({ state: 'WaitingOnInput', inputs: reads(...names) }), true, null);
    expect(waitingOn('Prices').label).toBe('Waiting on Prices');
    expect(waitingOn('Prices', 'News').label).toBe('Waiting on another section');
    const soon = new Date(Date.now() + 5 * 3_600_000).toISOString();
    expect(
      headerStatus(testSection({ state: 'UpdateDue', nextRunAt: soon }), true, null).label
    ).toBe('Update due in 5 hours');
    expect(headerStatus(testSection(), true, null)).toEqual({
      state: 'upToDate',
      label: 'Up to date',
      tone: 'success',
    });
    expect(headerStatus(undefined, false, null).state).toBe('loading');
    expect(headerStatus(undefined, true, null).state).toBe('missing');
  });

  it('knows which runs need the model, as the API does', () => {
    expect(needsModel({ mode: 'KeepCurrent', instruction: '' }, 'Schedule')).toBe(true);
    expect(needsModel({ mode: 'AddItems', instruction: '  ' }, 'Manual')).toBe(false);
    expect(needsModel({ mode: 'AddItems', instruction: 'One line each' }, 'Manual')).toBe(true);
    expect(needsModel({ mode: 'Watch', instruction: '' }, 'SourceChange')).toBe(false);
    expect(needsModel({ mode: 'Watch', instruction: '' }, 'Manual')).toBe(true);
  });

  it('describes inputs, rhythms, progress and outcomes in words', () => {
    expect(inputSummary([])).toBe('No sources');
    expect(
      inputSummary([
        { kind: 'Source', sourceId: 'a', name: 'A', enabled: true },
        { kind: 'Source', sourceId: 'b', name: 'B', enabled: false },
        { kind: 'Section', sectionId: 'c', name: 'C', enabled: true },
      ])
    ).toBe('1 source, 1 section');
    expect(rhythmLabel({ kind: 'OnChange', timezone: 'UTC' })).toBe('When a source changes');
    expect(rhythmLabel({ kind: 'Daily', time: '09:00', timezone: 'Europe/Berlin' })).toBe(
      'Daily at 09:00 (Europe/Berlin)'
    );
    expect(rhythmLabel({ kind: 'Weekly', time: '08:30', weekday: 'Friday', timezone: 'UTC' })).toBe(
      'Weekly on Friday at 08:30 (UTC)'
    );
    expect(progressLabel({ jobId: null, event: 'starting', followUp: false })).toBe(
      'Starting an update…'
    );
    expect(outcomeLabel({ event: 'succeeded', message: null, suggestionId: null })).toBe('Updated');
    expect(
      outcomeLabel({ event: 'failed', message: 'Source unreachable', suggestionId: null })
    ).toBe('Update failed: Source unreachable');
    expect(outcomeLabel({ event: 'skipped', message: null, suggestionId: null })).toBe('Skipped');
  });

  it('sends a template’s time zone only when the server would take it (else it uses UTC)', () => {
    const supported = ['Europe/Berlin', 'America/New_York'];
    expect(templateTimeZone('Europe/Berlin', supported)).toBe('Europe/Berlin');
    expect(templateTimeZone('UTC', supported)).toBe('UTC');
    expect(templateTimeZone('Etc/Unknown', supported)).toBeNull();
    expect(templateTimeZone('', supported)).toBeNull();
    expect(templateTimeZone('  ', null)).toBeNull();
    expect(templateTimeZone('Mars/Olympus_Mons', supported)).toBeNull();
    // Without Intl.supportedValuesOf, any named zone goes.
    expect(templateTimeZone('Asia/Kolkata', null)).toBe('Asia/Kolkata');
    expect(templateTimeZone()).toBeTruthy();
  });

  it('keeps a section’s own time zone selectable even when the browser doesn’t list it', () => {
    expect(timeZoneOptions('UTC')[0]).toBe('UTC');
    expect(timeZoneOptions('Mars/Olympus_Mons')[0]).toBe('Mars/Olympus_Mons');
  });
});
