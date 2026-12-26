import { TestBed } from '@angular/core/testing';
import type { ConfigField } from '@/api/sources';
import {
  ConfigFieldsComponent,
  buildConfig,
  fieldShown,
  initialValues,
  type FieldValues,
} from './config-fields';

const field = (
  overrides: Partial<ConfigField> & Pick<ConfigField, 'key' | 'kind'>
): ConfigField => ({
  label: overrides.key.charAt(0).toUpperCase() + overrides.key.slice(1),
  required: false,
  ...overrides,
});

describe('buildConfig', () => {
  it('converts each kind of field', () => {
    const fields: ConfigField[] = [
      field({ key: 'name', kind: 'Text' }),
      field({ key: 'site', kind: 'Url' }),
      field({ key: 'notes', kind: 'Textarea' }),
      field({ key: 'maxItems', kind: 'Number' }),
      field({ key: 'mode', kind: 'Select', options: ['page', 'database'] }),
      field({ key: 'includeBots', kind: 'Boolean' }),
      field({ key: 'states', kind: 'StringList' }),
      field({ key: 'filter', kind: 'Json' }),
    ];
    const values: FieldValues = {
      name: '  Roadmap ',
      site: 'https://acme.example/jira',
      notes: 'line one\nline two',
      maxItems: '25',
      mode: 'database',
      includeBots: true,
      states: ' In Progress \n\nTodo\n',
      filter: '{"property": "Status", "status": {"equals": "Done"}}',
    };

    expect(buildConfig(fields, values)).toEqual({
      ok: true,
      config: {
        name: 'Roadmap',
        site: 'https://acme.example/jira',
        notes: 'line one\nline two',
        maxItems: 25,
        mode: 'database',
        includeBots: true,
        states: ['In Progress', 'Todo'],
        filter: { property: 'Status', status: { equals: 'Done' } },
      },
    });
  });

  it('leaves empty optional fields out, and sends an unticked box as false', () => {
    const fields = [
      field({ key: 'branch', kind: 'Text' }),
      field({ key: 'includeThreads', kind: 'Boolean' }),
    ];

    expect(buildConfig(fields, { branch: '  ', includeThreads: false })).toEqual({
      ok: true,
      config: { includeThreads: false },
    });
  });

  it('says what each field needs', () => {
    const fields: ConfigField[] = [
      field({ key: 'channel', label: 'Channel', kind: 'Text', required: true }),
      field({ key: 'mode', label: 'Mode', kind: 'Select', required: true, options: ['a', 'b'] }),
      field({ key: 'site', label: 'Site', kind: 'Url' }),
      field({ key: 'windowDays', label: 'Days', kind: 'Number', min: 1, max: 30 }),
      field({ key: 'maxMessages', label: 'Messages', kind: 'Number', min: 1 }),
      field({ key: 'jql', label: 'JQL', kind: 'Textarea', maxLength: 5 }),
      field({ key: 'labels', label: 'Labels', kind: 'StringList', max: 2, maxLength: 3 }),
      field({ key: 'states', label: 'States', kind: 'StringList', max: 1 }),
      field({ key: 'sorts', label: 'Sorts', kind: 'Json' }),
      field({ key: 'count', label: 'Count', kind: 'Number' }),
    ];
    const result = buildConfig(fields, {
      channel: '',
      mode: 'c',
      site: 'javascript:alert(1)',
      windowDays: '31',
      maxMessages: '0',
      jql: 'project = ENG',
      labels: 'a\nlonger',
      states: 'one\ntwo',
      sorts: '{not json',
      count: 'many',
    });

    expect(result).toEqual({
      ok: false,
      errors: {
        channel: 'Enter channel.',
        mode: 'Choose mode.',
        site: 'Enter site as an address starting with https:// or http://.',
        windowDays: 'Days is from 1 to 30.',
        maxMessages: 'Messages is at least 1.',
        jql: 'JQL is at most 5 characters.',
        labels: 'Each entry is at most 3 characters.',
        states: 'States holds at most 1 entries.',
        sorts: "Sorts isn't valid JSON.",
        count: 'Count must be a number.',
      },
    });
  });

  it('checks and sends only the fields shown, and keeps settings no field owns', () => {
    const fields: ConfigField[] = [
      field({ key: 'mode', kind: 'Select', required: true, options: ['page', 'database'] }),
      field({ key: 'page', kind: 'Text', required: true, showWhen: 'mode=page' }),
      field({ key: 'database', kind: 'Text', required: true, showWhen: 'mode=database' }),
    ];
    const base = { mode: 'page', page: 'old-page', sorts: [{ timestamp: 'created_time' }] };

    expect(
      buildConfig(fields, { mode: 'database', page: 'old-page', database: 'abc' }, base)
    ).toEqual({
      ok: true,
      config: { sorts: [{ timestamp: 'created_time' }], mode: 'database', database: 'abc' },
    });
  });
});

describe('fieldShown', () => {
  it('follows another field, with booleans compared as text', () => {
    expect(
      fieldShown(field({ key: 'a', kind: 'Text', showWhen: 'mode=database' }), { mode: 'database' })
    ).toBe(true);
    expect(
      fieldShown(field({ key: 'a', kind: 'Text', showWhen: 'mode=database' }), { mode: 'page' })
    ).toBe(false);
    expect(
      fieldShown(field({ key: 'a', kind: 'Text', showWhen: 'includeThreads=true' }), {
        includeThreads: true,
      })
    ).toBe(true);
    expect(fieldShown(field({ key: 'a', kind: 'Text', showWhen: 'nonsense' }), {})).toBe(true);
  });
});

describe('initialValues', () => {
  it('fills the inputs from stored settings, and starts a required choice on its first option', () => {
    const fields: ConfigField[] = [
      field({ key: 'mode', kind: 'Select', required: true, options: ['page', 'database'] }),
      field({ key: 'flavor', kind: 'Select', options: ['cloud', 'datacenter'] }),
      field({ key: 'maxItems', kind: 'Number' }),
      field({ key: 'includeBots', kind: 'Boolean' }),
      field({ key: 'states', kind: 'StringList' }),
      field({ key: 'filter', kind: 'Json' }),
    ];

    expect(
      initialValues(fields, {
        maxItems: 20,
        includeBots: true,
        states: ['Todo', 'Done'],
        filter: { a: 1 },
      })
    ).toEqual({
      mode: 'page',
      flavor: '',
      maxItems: '20',
      includeBots: true,
      states: 'Todo\nDone',
      filter: '{\n  "a": 1\n}',
    });
  });
});

describe('ConfigFieldsComponent', () => {
  function render(fields: ConfigField[], values: FieldValues, errors: Record<string, string> = {}) {
    const fixture = TestBed.createComponent(ConfigFieldsComponent);
    fixture.componentRef.setInput('fields', fields);
    fixture.componentRef.setInput('idPrefix', 'test');
    fixture.componentRef.setInput('values', values);
    fixture.componentRef.setInput('errors', errors);
    fixture.detectChanges();
    return { fixture, element: fixture.nativeElement as HTMLElement };
  }

  it('labels every input, marks optional fields and ties help and errors to the input', () => {
    const { element } = render(
      [
        field({
          key: 'channel',
          label: 'Channel',
          kind: 'Text',
          required: true,
          help: 'An ID or #name.',
        }),
        field({ key: 'windowDays', label: 'Days', kind: 'Number', min: 1, max: 30 }),
      ],
      { channel: '', windowDays: '' },
      { channel: 'Enter channel.' }
    );

    const channel = element.querySelector<HTMLInputElement>('#test-channel')!;
    expect(element.querySelector('label[for="test-channel"]')!.textContent).toContain('Channel');
    expect(element.querySelector('label[for="test-channel"]')!.textContent).not.toContain(
      'optional'
    );
    expect(element.querySelector('label[for="test-windowDays"]')!.textContent).toContain(
      '(optional)'
    );
    expect(channel.getAttribute('aria-invalid')).toBe('true');
    expect(channel.getAttribute('aria-describedby')).toBe('test-channel-help test-channel-error');
    expect(element.querySelector('#test-windowDays')!.getAttribute('type')).toBe('number');
    expect(element.querySelector('#test-windowDays')!.getAttribute('max')).toBe('30');
  });

  it("hides a field's message once it's changed, until the next check", async () => {
    const { fixture, element } = render(
      [
        field({ key: 'channel', label: 'Channel', kind: 'Text', required: true }),
        field({ key: 'team', kind: 'Text', required: true }),
      ],
      { channel: '', team: '' },
      { channel: 'Enter channel.', team: 'Enter team.' }
    );
    const channel = element.querySelector<HTMLInputElement>('#test-channel')!;
    channel.value = 'C0123';
    channel.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(element.querySelector('[data-testid="field-error-channel"]')).toBeNull();
    expect(channel.getAttribute('aria-invalid')).toBeNull();
    expect(element.querySelector('[data-testid="field-error-team"]')!.textContent.trim()).toBe(
      'Enter team.'
    );

    fixture.componentRef.setInput('errors', { channel: 'Channel is unknown.' });
    fixture.detectChanges();
    expect(element.querySelector('[data-testid="field-error-channel"]')!.textContent.trim()).toBe(
      'Channel is unknown.'
    );
  });

  it('shows and hides fields as the field they depend on changes', async () => {
    const { fixture, element } = render(
      [
        field({
          key: 'mode',
          label: 'Read',
          kind: 'Select',
          required: true,
          options: ['page', 'database'],
        }),
        field({
          key: 'database',
          label: 'Database',
          kind: 'Text',
          required: true,
          showWhen: 'mode=database',
        }),
      ],
      { mode: 'page', database: '' }
    );
    expect(element.querySelector('#test-database')).toBeNull();

    const select = element.querySelector<HTMLSelectElement>('#test-mode')!;
    select.value = 'database';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(element.querySelector('#test-database')).not.toBeNull();
    expect(fixture.componentInstance.values()['mode']).toBe('database');
  });

  it('shows a list field as a textarea with one entry per line, and a box as a labelled checkbox', () => {
    const { element } = render(
      [
        field({ key: 'labels', label: 'Labels', kind: 'StringList' }),
        field({ key: 'includeBots', label: 'Include bots', kind: 'Boolean' }),
      ],
      { labels: 'a\nb', includeBots: true }
    );

    expect(element.querySelector('#test-labels')!.tagName).toBe('TEXTAREA');
    expect(element.textContent).toContain('One per line.');
    const box = element.querySelector<HTMLInputElement>('#test-includeBots')!;
    expect(box.type).toBe('checkbox');
    expect(box.closest('label')!.textContent).toContain('Include bots');
  });
});
