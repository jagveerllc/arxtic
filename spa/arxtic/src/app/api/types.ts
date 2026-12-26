/**
 * Arxtic API Types
 *
 * Type definitions for backend API responses and requests.
 * These map to the .NET backend DTOs exactly.
 */

import type { ApiProblem } from '@jagveerllc/platform/http';
import type { Workspace, WorkspaceRole } from '@jagveerllc/platform/shell';
import type { SectionPlace } from './sections';

// =============================================================================
// WORKSPACE TYPES
// =============================================================================

export interface WorkspaceMember {
  userId: string;
  name?: string;
  email?: string;
  pictureUrl?: string;
  role: WorkspaceRole;
  joinedAtUtc: string;
}

/** `GET /api/workspaces/{slug}`. */
export interface WorkspaceDetail {
  workspace: Workspace;
  members: WorkspaceMember[];
}

/** 400 `secret-required` of a source: the secret settings to send again (or send empty to remove). */
export interface SecretsProblem extends ApiProblem {
  keys?: string[];
}

// =============================================================================
// PROJECT TYPES
// =============================================================================

/**
 * A project entity.
 */
export interface Project {
  id: string;
  workspaceId: string;
  name: string;
  description?: string;
  createdByUserId: string;
  createdAtUtc: string;
  updatedAtUtc: string;
  archivedAt?: string;
}

// =============================================================================
// SOURCE TYPES
// =============================================================================

/**
 * The kinds of source. `WebPage` reads a public page's main text, or the part a CSS selector picks. The last six
 * (CONTRACTS C31.1) read through a connected account or, for `InboundEmail`, mail sent to the source's address; the
 * catalog (`GET /api/connectors`) says which ones this server has set up.
 */
export type ConnectorType =
  | 'StaticDoc'
  | 'GitHub'
  | 'Api'
  | 'Rss'
  | 'Manual'
  | 'WebPage'
  | 'GoogleDrive'
  | 'Notion'
  | 'Slack'
  | 'Jira'
  | 'Linear'
  | 'InboundEmail'
  | 'Confluence';

/**
 * How often a source is checked for changes (CONTRACTS C10). `Manual` means only when asked. The workspace's
 * `min_check_interval` limit (minutes) is the floor; a shorter one is refused with 422 `check-interval-too-short`.
 */
export type CheckInterval =
  'Manual' | 'Every15Minutes' | 'Hourly' | 'Every6Hours' | 'Daily' | 'Weekly';

/**
 * A data source connected to a project.
 */
export interface Source {
  id: string;
  projectId: string;
  connectorType: ConnectorType;
  name: string;
  /**
   * Secrets (tokens, headers) are left out; send it back as it is and they keep their stored values. An upload's
   * (`StaticDoc`) text is left out too, and its settings never change.
   */
  connectionConfig?: string;
  hasToken?: boolean;
  healthStatus: 'Unknown' | 'Healthy' | 'Unhealthy';
  /** Why the last check failed. */
  lastError?: string | null;
  /** When it was last tried. */
  lastFetchedAtUtc?: string | null;
  /** When it was last read. */
  lastReadAtUtc?: string | null;
  createdAtUtc: string;
  updatedAtUtc?: string;
  checkInterval: CheckInterval;
  nextCheckAt?: string | null;
  /** When a check last found the content changed. */
  lastChangedAt?: string | null;
  /**
   * The source's hook, if it has one (C34.2): only whether it's on, its mode and when one last arrived. The URL and
   * secret come from `GET …/hook`, for editors only.
   */
  hook?: SourceHookSummary | null;
  /** An inbound email source's address (C40.1), for editors; null for Viewers and other connectors. */
  inboundAddress?: string | null;
  /** How the text last read from it starts; only in the answer for one source. */
  preview?: string | null;
  /** The live sections that read it; only in the answer for one source. */
  readBy?: SectionPlace[];
}

/** One row of `GET /api/workspaces/{slug}/sources` (the Sources page): a source of any project, and that project. */
export interface WorkspaceSourceRow {
  source: Source;
  project: { id: string; name: string; archivedAt?: string | null };
}

/** How a source's hook proves a request came from its sender (C34.3). */
export type HookMode = 'Token' | 'GitHub' | 'Jira' | 'Linear';

/** The part of a source's hook every member sees. */
export interface SourceHookSummary {
  enabled: boolean;
  mode: HookMode;
  lastReceivedAt: string | null;
}

// =============================================================================
// REQUEST TYPES
// =============================================================================

/**
 * Request to create a new project in the current workspace.
 */
export interface CreateProjectRequest {
  name: string;
  description?: string;
}

/**
 * Request to update an existing project.
 */
export interface UpdateProjectRequest {
  name?: string;
  description?: string;
}

/**
 * Request to create a new source.
 */
export interface CreateSourceRequest {
  connectorType: ConnectorType;
  name: string;
  connectionConfig?: string;
  /** Omitted: Daily. */
  checkInterval?: CheckInterval;
}

/**
 * Request to update a source. Secret keys left out of `connectionConfig` keep their stored values; an omitted
 * `checkInterval` keeps the current one.
 */
export interface UpdateSourceRequest {
  name: string;
  connectionConfig?: string;
  checkInterval?: CheckInterval;
}
