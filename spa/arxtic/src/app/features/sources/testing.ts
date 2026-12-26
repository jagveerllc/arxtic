/**
 * Test data for connectors, connected accounts and hooks, following CONTRACTS C31.4, C33.4 and C34.2. Not imported
 * by application code.
 */
import type { HttpTestingController } from '@angular/common/http/testing';
import type { ConnectorDescriptor, ProjectCredential, SourceHook } from '@/api/sources';
import type { ConnectorType } from '@/api/types';

export const CATALOG_URL = '/api/connectors';
export const PROJECT_URL = '/api/workspaces/acme/projects/project-1';
export const CREDENTIALS_URL = `${PROJECT_URL}/credentials`;
export const SOURCES_URL = `${PROJECT_URL}/sources`;

export function testDescriptor(
  overrides: Partial<ConnectorDescriptor> & { type: ConnectorType }
): ConnectorDescriptor {
  return {
    label: overrides.type,
    group: 'Web',
    credentialProvider: null,
    credential: 'None',
    credentialKinds: [],
    fields: [],
    hookModes: [],
    appHook: false,
    listsItems: false,
    defaultInterval: 'Daily',
    available: true,
    ...overrides,
  };
}

/**
 * A server with every connector: Google set up for OAuth, Notion for tokens, Linear for both, and Jira, Confluence,
 * Slack and inbound email not set up. The fields of the account-backed connectors and inbound email are those the
 * server describes.
 */
export function testCatalog(): ConnectorDescriptor[] {
  return [
    testDescriptor({
      type: 'StaticDoc',
      label: 'Document',
      group: 'Files',
      defaultInterval: 'Manual',
    }),
    testDescriptor({
      type: 'GitHub',
      label: 'GitHub',
      group: 'Code',
      credentialProvider: 'github',
      credential: 'Optional',
      credentialKinds: ['GitHubApp'],
      hookModes: ['GitHub'],
      appHook: true,
      listsItems: true,
    }),
    testDescriptor({ type: 'Api', label: 'API' }),
    testDescriptor({ type: 'Rss', label: 'RSS', listsItems: true }),
    testDescriptor({ type: 'Manual', label: 'Notes', group: 'Files', defaultInterval: 'Manual' }),
    testDescriptor({ type: 'WebPage', label: 'Web page' }),
    testDescriptor({
      type: 'GoogleDrive',
      label: 'Google Drive',
      group: 'Docs',
      credentialProvider: 'google',
      credential: 'Optional',
      fields: [
        { key: 'file', label: 'File', kind: 'Text', required: true, maxLength: 200 },
        { key: 'name', label: 'Name', kind: 'Text', required: false, maxLength: 200 },
        { key: 'sheet', label: 'Sheet', kind: 'Text', required: false, maxLength: 100 },
        {
          key: 'range',
          label: 'Range',
          kind: 'Text',
          required: false,
          maxLength: 40,
          help: 'Sheets only: an A1 range such as A1:F200.',
        },
      ],
    }),
    testDescriptor({
      type: 'Notion',
      label: 'Notion',
      group: 'Docs',
      credentialProvider: 'notion',
      credential: 'Required',
      credentialKinds: ['Token'],
      listsItems: true,
      fields: [
        {
          key: 'mode',
          label: 'Read',
          kind: 'Select',
          required: true,
          options: ['page', 'database'],
        },
        {
          key: 'page',
          label: 'Page',
          kind: 'Text',
          required: true,
          showWhen: 'mode=page',
          maxLength: 2000,
        },
        {
          key: 'database',
          label: 'Database',
          kind: 'Text',
          required: true,
          showWhen: 'mode=database',
          maxLength: 2000,
        },
        {
          key: 'filter',
          label: 'Filter',
          kind: 'Json',
          required: false,
          showWhen: 'mode=database',
        },
        { key: 'sorts', label: 'Sorts', kind: 'Json', required: false, showWhen: 'mode=database' },
        {
          key: 'maxItems',
          label: 'Most rows',
          kind: 'Number',
          required: false,
          min: 1,
          max: 100,
          showWhen: 'mode=database',
        },
      ],
    }),
    testDescriptor({
      type: 'Slack',
      label: 'Slack',
      group: 'Chat',
      credentialProvider: 'slack',
      credential: 'Required',
      credentialKinds: ['Token'],
      appHook: true,
      listsItems: true,
      fields: [
        { key: 'channel', label: 'Channel', kind: 'Text', required: true, maxLength: 300 },
        {
          key: 'windowDays',
          label: 'Days to read',
          kind: 'Number',
          required: false,
          min: 1,
          max: 30,
        },
        {
          key: 'maxMessages',
          label: 'Most messages',
          kind: 'Number',
          required: false,
          min: 1,
          max: 1000,
        },
        {
          key: 'includeThreads',
          label: 'Include thread replies',
          kind: 'Boolean',
          required: false,
        },
        { key: 'includeBots', label: 'Include bot messages', kind: 'Boolean', required: false },
      ],
      available: false,
    }),
    testDescriptor({
      type: 'Jira',
      label: 'Jira',
      group: 'Issues',
      credentialProvider: 'jira',
      credential: 'Required',
      credentialKinds: ['Token'],
      hookModes: ['Jira'],
      listsItems: true,
      defaultInterval: 'Hourly',
      fields: [
        { key: 'jql', label: 'JQL query', kind: 'Textarea', required: true, maxLength: 2000 },
        {
          key: 'maxItems',
          label: 'Most issues',
          kind: 'Number',
          required: false,
          min: 1,
          max: 100,
        },
        {
          key: 'fields',
          label: 'More fields',
          kind: 'StringList',
          required: false,
          maxLength: 64,
          max: 15,
        },
      ],
      available: false,
    }),
    testDescriptor({
      type: 'Confluence',
      label: 'Confluence',
      group: 'Docs',
      credentialProvider: 'confluence',
      credential: 'Required',
      credentialKinds: ['Token'],
      listsItems: true,
      defaultInterval: 'Hourly',
      fields: [
        { key: 'page', label: 'Page', kind: 'Text', required: true, maxLength: 2000 },
        { key: 'below', label: 'Also read the pages below it', kind: 'Boolean', required: false },
      ],
      available: false,
    }),
    testDescriptor({
      type: 'Linear',
      label: 'Linear',
      group: 'Issues',
      credentialProvider: 'linear',
      credential: 'Required',
      credentialKinds: ['Token', 'OAuth'],
      hookModes: ['Linear'],
      listsItems: true,
      defaultInterval: 'Hourly',
      fields: [
        { key: 'team', label: 'Team', kind: 'Text', required: false, maxLength: 100 },
        {
          key: 'states',
          label: 'States',
          kind: 'StringList',
          required: false,
          maxLength: 100,
          max: 20,
        },
        {
          key: 'labels',
          label: 'Labels',
          kind: 'StringList',
          required: false,
          maxLength: 100,
          max: 20,
        },
        { key: 'project', label: 'Project', kind: 'Text', required: false, maxLength: 100 },
        {
          key: 'assignee',
          label: 'Assignee',
          kind: 'Select',
          required: false,
          options: ['me'],
          placeholder: 'Anyone',
        },
        {
          key: 'maxItems',
          label: 'Most issues',
          kind: 'Number',
          required: false,
          min: 1,
          max: 100,
        },
      ],
    }),
    testDescriptor({
      type: 'InboundEmail',
      label: 'Email',
      group: 'Email',
      listsItems: true,
      fields: [
        {
          key: 'allowedSenders',
          label: 'Allowed senders',
          kind: 'StringList',
          required: false,
          maxLength: 254,
          max: 50,
        },
        {
          key: 'windowDays',
          label: 'Days of mail to read',
          kind: 'Number',
          required: false,
          min: 1,
          max: 365,
        },
        {
          key: 'maxMessages',
          label: 'Most messages to read',
          kind: 'Number',
          required: false,
          min: 1,
          max: 200,
        },
        { key: 'attachments', label: 'Read attachments', kind: 'Boolean', required: false },
      ],
      available: false,
    }),
  ];
}

export function testCredential(overrides: Partial<ProjectCredential> = {}): ProjectCredential {
  return {
    id: 'account-1',
    provider: 'notion',
    kind: 'Token',
    label: 'Notion (Acme)',
    account: 'Acme',
    status: 'Active',
    connectedBy: { id: 'user-1', name: 'Ada Lovelace' },
    connectedAt: new Date(Date.now() - 2 * 24 * 3600_000).toISOString(),
    canDisconnect: true,
    ...overrides,
  };
}

/** A project's Google account with files chosen for it, the newest first. */
export function testGoogleAccount(
  names: Record<string, string> = {},
  overrides: Partial<ProjectCredential> = {}
): ProjectCredential {
  const files = Object.entries(names).map(([name, kind], i) => ({
    id: `file-${name.toLowerCase().replace(/\W+/g, '-')}`,
    name,
    mimeType: `application/vnd.google-apps.${kind}`,
    pickedAt: new Date(Date.now() - i * 3600_000).toISOString(),
  }));
  return testCredential({
    id: 'account-google',
    provider: 'google',
    kind: 'OAuth',
    label: 'Google (Ada)',
    account: null,
    files,
    ...overrides,
  });
}

export function testHook(overrides: Partial<SourceHook> = {}): SourceHook {
  return {
    mode: 'Token',
    enabled: true,
    url: 'https://arxtic.example/api/hooks/s/AbCdEfGhIjKlMnOpQrStUv',
    urlWithToken: 'https://arxtic.example/api/hooks/s/AbCdEfGhIjKlMnOpQrStUv/s3cr3t-hook-secret',
    secret: 's3cr3t-hook-secret',
    instructions: 'header',
    lastReceivedAt: null,
    lastAcceptedAt: null,
    rotatedAt: '2026-11-20T10:00:00Z',
    ...overrides,
  };
}

/** Answers the catalog and the project's accounts, which the sources UI asks for when it opens. */
export function flushSourcesSetup(
  http: HttpTestingController,
  { catalog = testCatalog(), credentials = [] as ProjectCredential[] } = {}
): void {
  for (const request of http.match({ method: 'GET', url: CATALOG_URL })) request.flush(catalog);
  for (const request of http.match({ method: 'GET', url: CREDENTIALS_URL }))
    request.flush(credentials);
}
