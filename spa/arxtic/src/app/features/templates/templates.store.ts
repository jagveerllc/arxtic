import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { SectionsApiService } from '@/core/services/sections-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { connectorLabel } from '@/features/sources/source-display';
import type { TemplateSummary } from '@/api/sections';
import type { ConnectorType } from '@/api/types';
import { listOf } from '@/shared/utils/words';

/** The built-in templates (C14) and the workspace's own (C14.1), loaded once per workspace for home's shelf and the gallery. */
@Injectable({ providedIn: 'root' })
export class TemplatesStore {
  private readonly api = inject(SectionsApiService);
  private readonly workspaces = inject(WorkspaceService);

  private readonly _templates = signal<TemplateSummary[]>([]);
  private readonly _status = signal<'idle' | 'loading' | 'ready' | 'error'>('idle');
  private slug: string | null = null;

  readonly templates = this._templates.asReadonly();
  readonly status = this._status.asReadonly();

  /** Loads them unless they're loaded (or loading) for this workspace. Failures show in place, without a toast. */
  ensureLoaded(): void {
    const slug = this.workspaces.current()?.slug ?? null;
    if (!slug || !this.workspaces.included()) return;
    if (slug === this.slug && (this._status() === 'ready' || this._status() === 'loading')) return;
    this.slug = slug;
    this._status.set('loading');
    firstValueFrom(this.api.templates({ quiet: true })).then(
      (list) => {
        if (slug !== this.slug) return;
        this._templates.set(list);
        this._status.set('ready');
      },
      () => {
        if (slug === this.slug) this._status.set('error');
      }
    );
  }

  reload(): void {
    this.slug = null;
    this.ensureLoaded();
  }

  /** A workspace template saved or renamed here: the gallery shows it without loading again. */
  upsert(template: TemplateSummary): void {
    if (this.workspaces.current()?.slug !== this.slug || this._status() !== 'ready') return;
    const kept = { ...template, leftOut: null };
    this._templates.update((list) => {
      const index = list.findIndex((t) => t.key === template.key);
      if (index >= 0) return list.map((t, i) => (i === index ? kept : t));
      // Newest first, after the built-in ones.
      const firstOwn = list.findIndex((t) => t.scope === 'Workspace');
      return firstOwn < 0
        ? [...list, kept]
        : [...list.slice(0, firstOwn), kept, ...list.slice(firstOwn)];
    });
  }

  remove(key: string): void {
    this._templates.update((list) => list.filter((t) => t.key !== key));
  }
}

/** Whether a template was made in this workspace (C14.1) rather than built in. */
export function isWorkspaceTemplate(template: TemplateSummary): boolean {
  return template.scope === 'Workspace';
}

/** A connector config field, as a form asks for it. */
export interface SlotField {
  key: string;
  label: string;
  placeholder: string;
  /** Must be an http(s) address. */
  url: boolean;
  /** Several lines (a query). */
  multiline?: boolean;
}

const FIELDS: Record<string, Omit<SlotField, 'key'>> = {
  url: { label: $localize`Page URL`, placeholder: 'https://example.com/pricing', url: true },
  feedUrl: { label: $localize`Feed URL`, placeholder: 'https://example.com/feed.xml', url: true },
  owner: { label: $localize`Owner`, placeholder: 'octocat', url: false },
  repo: { label: $localize`Repository`, placeholder: 'hello-world', url: false },
  branch: { label: $localize`Branch`, placeholder: 'main', url: false },
  path: { label: $localize`Path`, placeholder: 'README.md', url: false },
  channel: { label: $localize`Channel`, placeholder: $localize`C0123ABCD or #general`, url: false },
  jql: {
    label: $localize`JQL query`,
    placeholder: 'project = ENG AND statusCategory != Done',
    url: false,
    multiline: true,
  },
  team: { label: $localize`Team key`, placeholder: 'ENG', url: false },
  content: { label: $localize`Text`, placeholder: '', url: false, multiline: true },
};

export function slotField(key: string): SlotField {
  const known = FIELDS[key];
  if (known) return { key, ...known };
  const label = key.replace(/([a-z])([A-Z])/g, '$1 $2');
  return {
    key,
    label: label.charAt(0).toUpperCase() + label.slice(1),
    placeholder: '',
    url: /url$/i.test(key),
  };
}

/**
 * Connectors that never need a project's account (GitHub's is optional, and Google's comes with choosing a file), so a
 * template that uses only these needs neither the connector catalog nor the project's accounts.
 */
const NO_ACCOUNT: ReadonlySet<ConnectorType> = new Set<ConnectorType>([
  'WebPage',
  'Rss',
  'Api',
  'Manual',
  'StaticDoc',
  'GitHub',
  'GoogleDrive',
  'InboundEmail',
]);

export function mayNeedAccount(connector: ConnectorType): boolean {
  return !NO_ACCOUNT.has(connector);
}

/** What the server must set up, in "Needs … set up on this server". */
const SETUP_NAMES: Partial<Record<ConnectorType, string>> = {
  InboundEmail: $localize`inbound email`,
};

/**
 * The connectors an unavailable template needs that this server hasn't set up (`features.connectors.available`), by
 * name; all it requires when the config doesn't say which.
 */
export function missingConnectors(
  template: TemplateSummary,
  available: readonly ConnectorType[]
): string {
  const missing = template.requires.filter((type) => !available.includes(type));
  const names = (missing.length ? missing : template.requires).map(
    (type) => SETUP_NAMES[type] ?? connectorLabel(type)
  );
  return listOf(names);
}
