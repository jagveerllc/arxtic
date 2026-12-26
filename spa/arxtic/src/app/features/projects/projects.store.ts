import { Injectable, computed, inject, signal } from '@angular/core';
import { of, tap, type Observable } from 'rxjs';
import { ApiService } from '@/core/services/api.service';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { Project } from '@/api/types';

/**
 * The current workspace's projects, loaded once per workspace and shared by the sidebar and the pages that name
 * projects (sources, search, trash). Pages that change a project report it with {@link upsert}.
 */
@Injectable({ providedIn: 'root' })
export class ProjectsStore {
  private readonly api = inject(ApiService);
  private readonly workspaces = inject(WorkspaceService);

  private readonly _projects = signal<Project[]>([]);
  private readonly _status = signal<'idle' | 'loading' | 'ready' | 'error'>('idle');
  /** The workspace the list belongs to (or is loading for). */
  private slug: string | null = null;

  /** In the server's order, archived ones included. */
  readonly projects = this._projects.asReadonly();
  readonly status = this._status.asReadonly();
  readonly loading = computed(() => this._status() === 'loading');
  readonly loaded = computed(() => this._status() === 'ready');
  /** Not archived, by name: what the sidebar lists. */
  readonly active = computed(() =>
    this._projects()
      .filter((p) => !p.archivedAt)
      .sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }))
  );

  /**
   * Loads the current workspace's projects unless they're loaded or loading already. Does nothing without a
   * workspace, or when the workspace's plan doesn't include this app (every call would answer 403).
   */
  ensureLoaded(): void {
    const slug = this.workspaces.current()?.slug ?? null;
    if (!slug || !this.workspaces.included()) {
      return;
    }
    if (slug === this.slug && this._status() !== 'error' && this._status() !== 'idle') {
      return;
    }
    this.load(slug);
  }

  /** Loads the list again, for example after another tab changed it. */
  reload(): void {
    const slug = this.workspaces.current()?.slug ?? null;
    if (slug && this.workspaces.included()) {
      this.load(slug);
    }
  }

  /** Name of a project of the current workspace, or null when it isn't (or isn't yet) known. */
  nameOf(projectId: string): string | null {
    return this._projects().find((p) => p.id === projectId)?.name ?? null;
  }

  /** What a dialog starts with for a document of this project: the first active project when its own is archived. */
  activeOrFirst(projectId: string): string {
    const active = this.active();
    return active.some((p) => p.id === projectId) ? projectId : (active[0]?.id ?? projectId);
  }

  /** Adds a new project or replaces a changed one. */
  upsert(project: Project): void {
    this._projects.update((list) =>
      list.some((p) => p.id === project.id)
        ? list.map((p) => (p.id === project.id ? project : p))
        : [project, ...list]
    );
  }

  /** The first active project of the loaded list. A workspace without one gets "Getting started". */
  firstOrNew(): Observable<Project> {
    const first = this.active()[0];
    return first
      ? of(first)
      : this.api
          .createProject({ name: $localize`Getting started` })
          .pipe(tap((project) => this.upsert(project)));
  }

  private load(slug: string): void {
    if (slug !== this.slug) {
      this._projects.set([]);
    }
    this.slug = slug;
    this._status.set('loading');
    this.api.getProjects().subscribe({
      next: (projects) => {
        // A response for a workspace the user has since left is dropped.
        if (this.slug === slug) {
          this._projects.set(projects);
          this._status.set('ready');
        }
      },
      error: () => {
        if (this.slug === slug) {
          this._status.set('error');
        }
      },
    });
  }
}
