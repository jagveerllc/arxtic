/**
 * Test data for documents, projects and sources. Not imported by application code.
 */
import type { DocumentDetail, DocumentSummary } from '@/api/documents';
import type { Project, Source } from '@/api/types';

export function testProject(overrides: Partial<Project> = {}): Project {
  return {
    id: 'project-1',
    workspaceId: 'ws-1',
    name: 'Payments',
    description: 'The payments platform',
    createdByUserId: 'user-1',
    createdAtUtc: '2026-10-01T00:00:00Z',
    updatedAtUtc: '2026-10-30T00:00:00Z',
    ...overrides,
  };
}

export function testDocument(overrides: Partial<DocumentSummary> = {}): DocumentSummary {
  return {
    id: 'doc-1',
    projectId: 'project-1',
    title: 'Pricing brief',
    updatedAt: '2026-10-31T10:00:00Z',
    lastEditedAt: '2026-10-31T10:00:00Z',
    lastEditedBy: { id: 'user-1', name: 'Ada Lovelace' },
    liveSectionCount: 0,
    changesWaiting: 0,
    staleSections: 0,
    deletedAt: null,
    templateKey: null,
    restricted: false,
    ...overrides,
  };
}

export function testDocumentDetail(overrides: Partial<DocumentDetail> = {}): DocumentDetail {
  return {
    ...testDocument(),
    brief: null,
    createdBy: { id: 'user-1', name: 'Ada Lovelace' },
    createdAt: '2026-10-30T10:00:00Z',
    access: 'Edit',
    ...overrides,
  };
}

export function testSource(overrides: Partial<Source> = {}): Source {
  return {
    id: 'source-1',
    projectId: 'project-1',
    connectorType: 'WebPage',
    name: 'Acme pricing',
    connectionConfig: JSON.stringify({ url: 'https://acme.example/pricing', selector: '#plans' }),
    hasToken: false,
    healthStatus: 'Healthy',
    lastFetchedAtUtc: '2026-10-31T09:00:00Z',
    createdAtUtc: '2026-10-01T00:00:00Z',
    updatedAtUtc: '2026-10-01T00:00:00Z',
    checkInterval: 'Daily',
    nextCheckAt: '2026-11-01T09:00:00Z',
    lastChangedAt: '2026-10-30T09:00:00Z',
    ...overrides,
  };
}
