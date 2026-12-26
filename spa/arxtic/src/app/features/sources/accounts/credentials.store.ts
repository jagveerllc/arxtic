import { Injectable, computed, inject, signal } from '@angular/core';
import { SourcesApiService } from '@/core/services/sources-api';
import type { CredentialProvider, ProjectCredential } from '@/api/sources';

export type CredentialsStatus = 'idle' | 'loading' | 'ready' | 'error';

/**
 * The open project's connected accounts (CONTRACTS C33.4), shared by the Sources tab, the add-source form and the
 * connector forms, so connecting in one place shows everywhere. It holds one project at a time.
 */
@Injectable({ providedIn: 'root' })
export class ProjectCredentialsStore {
  private readonly api = inject(SourcesApiService);

  private readonly _projectId = signal<string | null>(null);
  private readonly _credentials = signal<ProjectCredential[]>([]);
  private readonly _status = signal<CredentialsStatus>('idle');

  readonly projectId = this._projectId.asReadonly();
  readonly credentials = this._credentials.asReadonly();
  readonly status = this._status.asReadonly();

  /** Providers with an account the sources can read through now. */
  readonly activeProviders = computed(
    () =>
      new Set(
        this._credentials()
          .filter((c) => c.status === 'Active')
          .map((c) => c.provider)
      )
  );

  /** Loads the project's accounts; again only when asked (`force`) or for another project. */
  load(projectId: string, { force = false } = {}): void {
    if (
      !force &&
      this._projectId() === projectId &&
      (this._status() === 'ready' || this._status() === 'loading')
    ) {
      return;
    }
    if (this._projectId() !== projectId) {
      this._credentials.set([]);
    }
    this._projectId.set(projectId);
    this._status.set('loading');
    this.api.credentials(projectId).subscribe({
      next: (credentials) => {
        if (this._projectId() !== projectId) return;
        this._credentials.set(credentials);
        this._status.set('ready');
      },
      error: () => {
        if (this._projectId() === projectId) this._status.set('error');
      },
    });
  }

  /** The project's account at a provider. Google alone can have several, one per person who chose files. */
  credential(provider: CredentialProvider): ProjectCredential | undefined {
    return this._credentials().find((c) => c.provider === provider);
  }

  /** After a token was connected: one credential per provider, so it replaces any earlier one. */
  upsert(projectId: string, credential: ProjectCredential): void {
    if (this._projectId() !== projectId) return;
    this._credentials.update((list) => [
      credential,
      ...list.filter((c) => c.provider !== credential.provider),
    ]);
  }

  remove(projectId: string, accountId: string): void {
    if (this._projectId() !== projectId) return;
    this._credentials.update((list) => list.filter((c) => c.id !== accountId));
  }
}
