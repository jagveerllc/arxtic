import type { ArchiveView } from '@/api/archives';

/** A project export that has just been queued; override what the test needs. */
export function testArchive(overrides: Partial<ArchiveView> = {}): ArchiveView {
  return {
    id: 'archive-1',
    kind: 'Export',
    scope: 'Project',
    status: 'Queued',
    projectId: 'project-1',
    fileName: 'Handbook.zip',
    sizeBytes: 0,
    jobId: 'job-1',
    itemsDone: 0,
    itemsTotal: 0,
    report: null,
    error: null,
    createdAt: '2026-12-10T09:00:00Z',
    completedAt: null,
    expiresAt: '2026-12-11T09:00:00Z',
    downloadUrl: null,
    ...overrides,
  };
}
