import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testSource } from '@/features/projects/testing';
import type { ConnectorType, Source } from '@/api/types';
import type { ProjectCredential } from '@/api/sources';
import { ProjectCredentialsStore } from '../accounts/credentials.store';
import { CREDENTIALS_URL, testCatalog, testCredential, testGoogleAccount } from '../testing';
import { ConnectorFormHostComponent } from './connector-form-host';
import { connectorForm } from './index';
import { GenericConnectorFormComponent } from './generic-form';
import { GoogleDriveFormComponent } from './google-drive-form';
import { InboundEmailFormComponent } from './inbound-email-form';
import { NotionFormComponent, parseNotionId } from './notion-form';
import { SlackFormComponent, slackChannelProblem } from './slack-form';

async function render(
  type: ConnectorType,
  { source = null as Source | null, credentials = [] as ProjectCredential[] } = {}
) {
  TestBed.configureTestingModule({
    imports: [ConnectorFormHostComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  TestBed.inject(ProjectCredentialsStore).load('project-1');
  http.expectOne(CREDENTIALS_URL).flush(credentials);
  const fixture = TestBed.createComponent(ConnectorFormHostComponent);
  fixture.componentRef.setInput(
    'descriptor',
    testCatalog().find((d) => d.type === type)!
  );
  fixture.componentRef.setInput('projectId', 'project-1');
  fixture.componentRef.setInput('source', source);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const type_ = async (selector: string, value: string) => {
    const input = element.querySelector<HTMLInputElement | HTMLTextAreaElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await settle();
  };
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const value = () => fixture.componentInstance.value();
  const config = () => {
    const v = value();
    if (v.kind !== 'config') throw new Error(`not valid: ${JSON.stringify(v)}`);
    return JSON.parse(v.config!) as Record<string, unknown>;
  };
  return { fixture, element, settle, type: type_, find, value, config };
}

describe('the connector registry', () => {
  it('gives a connector that needs one a form of its own, and every other the generic form', () => {
    expect(connectorForm('GoogleDrive')).toBe(GoogleDriveFormComponent);
    expect(connectorForm('Notion')).toBe(NotionFormComponent);
    expect(connectorForm('Slack')).toBe(SlackFormComponent);
    expect(connectorForm('InboundEmail')).toBe(InboundEmailFormComponent);
    for (const type of ['Jira', 'Linear', 'Confluence', 'Wiki'] as ConnectorType[])
      expect(connectorForm(type)).toBe(GenericConnectorFormComponent);
  });
});

describe('GoogleDriveFormComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  const pick = async (view: Awaited<ReturnType<typeof render>>, value: string) => {
    const select = view.find<HTMLSelectElement>('drive-file')!;
    select.value = value;
    select.dispatchEvent(new Event('change'));
    await view.settle();
  };

  it('reads a chosen Sheet with its tab and range', async () => {
    const view = await render('GoogleDrive', {
      credentials: [testGoogleAccount({ Prices: 'spreadsheet', 'Travel policy': 'document' })],
    });
    await pick(view, 'file-prices');
    await view.type('#source-drive-sheet', ' List ');
    await view.type('#source-drive-range', 'Prices!A1:B2');
    expect(view.value()).toMatchObject({
      kind: 'invalid',
      error: 'Enter an A1 range, such as A1:F200, A:F or 2:500.',
    });
    await view.settle();
    expect(view.element.querySelector('#source-drive-range')!.getAttribute('aria-invalid')).toBe(
      'true'
    );

    await view.type('#source-drive-range', 'A1:F200');
    expect(view.config()).toEqual({
      file: 'file-prices',
      name: 'Prices',
      sheet: 'List',
      range: 'A1:F200',
    });
  });

  it('asks a Doc for nothing more', async () => {
    const view = await render('GoogleDrive', {
      credentials: [testGoogleAccount({ 'Travel policy': 'document' })],
    });
    await pick(view, 'file-travel-policy');

    expect(view.find('drive-sheet-fields')).toBeNull();
    expect(view.config()).toEqual({ file: 'file-travel-policy', name: 'Travel policy' });
  });

  it('needs a file, and has only the button before the first one', async () => {
    const view = await render('GoogleDrive');
    expect(view.find('drive-file')).toBeNull();
    expect(view.find('drive-choose')!.textContent).toContain('Choose in Google Drive');

    expect(view.value()).toMatchObject({
      kind: 'invalid',
      error: 'Choose a file in Google Drive.',
    });
    await view.settle();
    expect(view.find('drive-file-error')!.textContent).toContain('Choose a file in Google Drive.');
    expect(view.find('drive-choose')!.getAttribute('aria-invalid')).toBe('true');
  });

  it("keeps the file of a source, and says when the project can't open it anymore", async () => {
    const source = testSource({
      connectorType: 'GoogleDrive',
      connectionConfig: JSON.stringify({ file: 'file-gone', name: 'Old prices', range: 'A:F' }),
    });
    const view = await render('GoogleDrive', {
      source,
      credentials: [
        testGoogleAccount({ 'Old prices': 'spreadsheet' }, { status: 'NeedsReconnect' }),
      ],
    });

    expect(view.find<HTMLSelectElement>('drive-file')!.value).toBe('file-gone');
    expect(view.find('drive-file-unavailable')!.textContent).toContain('Old prices');
    expect(view.config()).toEqual({ file: 'file-gone', name: 'Old prices', range: 'A:F' });
  });
});

describe('the generic form of a connector that reads through an account', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('says which site a Jira source reads, and sends its settings', async () => {
    const view = await render('Jira', {
      credentials: [
        testCredential({
          provider: 'jira',
          label: 'Jira (acme.atlassian.net)',
          account: 'acme.atlassian.net',
        }),
      ],
    });
    expect(view.find('account-line')!.textContent).toContain(
      'Reads through Jira (acme.atlassian.net)'
    );
    expect(view.value()).toMatchObject({ kind: 'invalid', error: 'Enter JQL query.' });

    await view.type('#source-Jira-jql', 'project = ENG\nORDER BY updated DESC');
    await view.type('#source-Jira-maxItems', '25');
    await view.type('#source-Jira-fields', 'labels\ncustomfield_10016');
    expect(view.config()).toEqual({
      jql: 'project = ENG\nORDER BY updated DESC',
      maxItems: 25,
      fields: ['labels', 'customfield_10016'],
    });
  });

  it('narrows a Linear source, and opens it with its settings', async () => {
    const view = await render('Linear', {
      source: testSource({
        connectorType: 'Linear',
        connectionConfig: JSON.stringify({ team: 'ENG', assignee: 'me' }),
      }),
    });
    const assignee = view.element.querySelector<HTMLSelectElement>('#edit-source-Linear-assignee')!;
    expect([...assignee.options].map((o) => o.textContent!.trim())).toEqual([
      'Anyone',
      "The account's owner",
    ]);
    expect(view.config()).toEqual({ team: 'ENG', assignee: 'me' });

    assignee.value = '';
    assignee.dispatchEvent(new Event('change'));
    await view.settle();
    await view.type('#edit-source-Linear-states', 'In Progress\nTodo');
    expect(view.config()).toEqual({ team: 'ENG', states: ['In Progress', 'Todo'] });
  });

  it('takes a Confluence page, with the pages below it when ticked', async () => {
    const view = await render('Confluence');
    await view.type('#source-Confluence-page', '98316');
    expect(view.config()).toEqual({ page: '98316', below: false });

    view.element.querySelector<HTMLInputElement>('#source-Confluence-below')!.click();
    await view.settle();
    expect(view.config()).toEqual({ page: '98316', below: true });
  });
});

describe('parseNotionId', () => {
  it('reads a page or database ID as the server does', () => {
    const id = '01234567-89ab-cdef-0123-456789abcdef';
    expect(parseNotionId('0123456789abcdef0123456789abcdef')).toBe(id);
    expect(parseNotionId(id)).toBe(id);
    expect(
      parseNotionId('https://www.notion.so/acme/Roadmap-0123456789ABCDEF0123456789abcdef?pvs=4')
    ).toBe(id);
    expect(
      parseNotionId(
        'https://www.notion.so/acme/Board-ffffffffffffffffffffffffffffffff?p=0123456789abcdef0123456789abcdef'
      )
    ).toBe(id);
    for (const value of [
      '',
      'Roadmap',
      '0123-456789abcdef0123456789abcdef',
      'https://www.notion.so/acme/Roadmap',
      'ftp://x/0123456789abcdef0123456789abcdef',
    ]) {
      expect(parseNotionId(value)).toBeNull();
    }
  });
});

describe('NotionFormComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('sends a page with its mode, and leaves the database settings out', async () => {
    const view = await render('Notion', { credentials: [testCredential()] });
    expect(view.find('account-line')!.textContent).toContain('Reads through Notion (Acme)');
    expect(view.element.querySelector('#source-notion-maxItems')).toBeNull();

    await view.type(
      '#source-notion-ref',
      'https://www.notion.so/acme/Roadmap-0123456789abcdef0123456789abcdef'
    );
    expect(view.config()).toEqual({
      mode: 'page',
      page: 'https://www.notion.so/acme/Roadmap-0123456789abcdef0123456789abcdef',
    });
  });

  it('sends a database with its filter, sorts and most rows', async () => {
    const view = await render('Notion');
    view.find<HTMLButtonElement>('notion-kind-database')!.click();
    await view.settle();
    expect(view.element.querySelector('label[for="source-notion-ref"]')!.textContent).toContain(
      'Database'
    );
    await view.type('#source-notion-ref', '0123456789abcdef0123456789abcdef');
    await view.type(
      '#source-notion-filter',
      '{"property": "Status", "status": {"equals": "Done"}}'
    );
    await view.type(
      '#source-notion-sorts',
      '[{"timestamp": "created_time", "direction": "descending"}]'
    );
    await view.type('#source-notion-maxItems', '20');

    expect(view.config()).toEqual({
      mode: 'database',
      database: '0123456789abcdef0123456789abcdef',
      filter: { property: 'Status', status: { equals: 'Done' } },
      sorts: [{ timestamp: 'created_time', direction: 'descending' }],
      maxItems: 20,
    });
  });

  it('says what a page or database must be, and opens a database source on its settings', async () => {
    const view = await render('Notion');
    expect(view.value()).toMatchObject({
      kind: 'invalid',
      error: 'Enter its link or ID from Notion.',
    });
    await view.type('#source-notion-ref', 'https://www.notion.so/acme/Roadmap');
    expect(view.value()).toMatchObject({
      kind: 'invalid',
      error: 'Enter its Notion link, or its ID (32 letters and digits).',
    });
    await view.settle();
    expect(view.find('notion-ref')!.getAttribute('aria-invalid')).toBe('true');
    TestBed.resetTestingModule();

    const source = testSource({
      connectorType: 'Notion',
      connectionConfig: JSON.stringify({
        mode: 'database',
        database: '0123456789abcdef0123456789abcdef',
        maxItems: 10,
      }),
    });
    const edit = await render('Notion', { source });
    expect(edit.find('notion-kind-database')!.getAttribute('aria-pressed')).toBe('true');
    expect(
      edit.element.querySelector<HTMLInputElement>('#edit-source-notion-maxItems')!.value
    ).toBe('10');
    edit.find<HTMLButtonElement>('notion-kind-page')!.click();
    await edit.settle();
    await edit.type('#edit-source-notion-ref', '0123456789abcdef0123456789abcdef');
    expect(edit.config()).toEqual({ mode: 'page', page: '0123456789abcdef0123456789abcdef' });
  });
});

describe('slackChannelProblem', () => {
  it('takes an ID, a link to one, or a #name in lower case', () => {
    for (const ok of [
      'C0123ABCD',
      'G0123ABCDEF',
      'https://acme.slack.com/archives/C0123ABCD',
      '#general',
      '#eng-releases',
    ]) {
      expect(slackChannelProblem(ok)).toBeNull();
    }
    expect(slackChannelProblem('')).toContain('Enter the channel');
    expect(slackChannelProblem('#General')).toBe('Slack channel names are lower case: #general.');
    expect(slackChannelProblem('general')).toBe("Start a channel's name with #: #general.");
    expect(slackChannelProblem('http://acme.slack.com/archives/C0123ABCD')).toContain(
      'isn’t to a Slack channel'
    );
    expect(slackChannelProblem('https://acme.slack.com/team/U0123')).toContain(
      'isn’t to a Slack channel'
    );
    expect(slackChannelProblem('#')).toBe('That isn’t a Slack channel name.');
  });
});

describe('SlackFormComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('sends the channel with the window and the boxes', async () => {
    const view = await render('Slack', {
      credentials: [testCredential({ provider: 'slack', label: 'Slack (acme)', account: 'acme' })],
    });
    expect(view.find('account-line')!.textContent).toContain('invite its bot to the channel first');

    await view.type('#source-slack-channel', ' #releases ');
    await view.type('#source-slack-windowDays', '14');
    const threads = view.element.querySelector<HTMLInputElement>('#source-slack-includeThreads')!;
    threads.checked = true;
    threads.dispatchEvent(new Event('change'));
    await view.settle();

    expect(view.config()).toEqual({
      channel: '#releases',
      windowDays: 14,
      includeThreads: true,
      includeBots: false,
    });
  });

  it('marks a channel the server would refuse', async () => {
    const view = await render('Slack');
    await view.type('#source-slack-channel', '#Releases');

    expect(view.value()).toMatchObject({
      kind: 'invalid',
      error: 'Slack channel names are lower case: #releases.',
    });
    await view.settle();
    expect(view.find('slack-channel-error')!.textContent).toContain('lower case');
    await view.type('#source-slack-channel', '#releases');
    expect(view.find('slack-channel-error')).toBeNull();
  });
});

describe('InboundEmailFormComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('starts with attachments read, as the server does, and says the address comes once it is added', async () => {
    const view = await render('InboundEmail');
    expect(view.find('inbound-address-later')).not.toBeNull();
    expect(
      view.element.querySelector<HTMLInputElement>('#source-inbound-attachments')!.checked
    ).toBe(true);

    await view.type('#source-inbound-allowedSenders', 'alice@example.org\n@example.org');
    expect(view.config()).toEqual({
      allowedSenders: ['alice@example.org', '@example.org'],
      attachments: true,
    });
  });

  it('opens a source with its settings, keeping attachments off when they are off', async () => {
    const source = testSource({
      connectorType: 'InboundEmail',
      connectionConfig: JSON.stringify({
        allowedSenders: ['@example.org'],
        attachments: false,
        windowDays: 7,
      }),
      inboundAddress: 'arxtic+abc@in.example.org',
    });
    const view = await render('InboundEmail', { source });

    expect(view.find('inbound-address-later')).toBeNull();
    expect(
      view.element.querySelector<HTMLInputElement>('#edit-source-inbound-attachments')!.checked
    ).toBe(false);
    expect(view.config()).toEqual({
      allowedSenders: ['@example.org'],
      attachments: false,
      windowDays: 7,
    });
  });
});
