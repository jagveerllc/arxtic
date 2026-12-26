/**
 * Project and workspace archives (CONTRACTS C48): a zip export of a project or the whole workspace, or a zip import
 * into a project, run as a job (C11) with progress, then a report and, for an export, a signed download link.
 */

export type ArchiveKind = 'Export' | 'Import';
export type ArchiveScope = 'Project' | 'Workspace';
export type ArchiveStatus = 'Queued' | 'Running' | 'Succeeded' | 'Failed';

/** A document an import created, by its path in the zip. */
export interface ArchiveCreatedDocument {
  path: string;
  documentId: string;
  title: string;
}

/** An entry left out, and why (in plain words). */
export interface ArchiveSkip {
  path: string;
  reason: string;
}

/** What the job did. The lists hold at most 1,000 entries; the counts are complete. */
export interface ArchiveReport {
  documents: number;
  files: number;
  liveSections: number;
  sources: number;
  skippedCount: number;
  created: ArchiveCreatedDocument[];
  skipped: ArchiveSkip[];
}

export interface ArchiveView {
  id: string;
  kind: ArchiveKind;
  scope: ArchiveScope;
  status: ArchiveStatus;
  projectId: string | null;
  fileName: string;
  sizeBytes: number;
  jobId: string | null;
  itemsDone: number;
  itemsTotal: number;
  report: ArchiveReport | null;
  error: string | null;
  createdAt: string;
  completedAt: string | null;
  expiresAt: string;
  /** While an export's zip is ready: a link that downloads it without signing in, for ten minutes. */
  downloadUrl: string | null;
}

/** What the file picker offers for an import. */
export const ZIP_ACCEPT = '.zip,application/zip,application/x-zip-compressed';

export function isZipFile(file: File): boolean {
  return (
    /\.zip$/i.test(file.name) ||
    file.type === 'application/zip' ||
    file.type === 'application/x-zip-compressed'
  );
}

export function isFinished(archive: ArchiveView): boolean {
  return archive.status === 'Succeeded' || archive.status === 'Failed';
}
