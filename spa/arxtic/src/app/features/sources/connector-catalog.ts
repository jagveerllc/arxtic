import { Injectable, computed, inject, signal } from '@angular/core';
import { SourcesApiService } from '@/core/services/sources-api';
import type { ConnectorDescriptor, CredentialProvider } from '@/api/sources';
import type { ConnectorType } from '@/api/types';

/**
 * The order of the add-source picker: the connectors people reach for first, then the ones that read through a
 * connected account, then notes and uploads. Types this list doesn't know come last, in the catalog's order.
 */
const PICKER_ORDER: readonly ConnectorType[] = [
  'WebPage',
  'GitHub',
  'Rss',
  'Api',
  'GoogleDrive',
  'Notion',
  'Confluence',
  'Slack',
  'Jira',
  'Linear',
  'InboundEmail',
  'Manual',
  'StaticDoc',
];

/** A built-in connector's entry, for when the catalog can't be read. */
function builtIn(
  type: ConnectorType,
  label: string,
  group: ConnectorDescriptor['group']
): ConnectorDescriptor {
  return {
    type,
    label,
    group,
    credentialProvider: null,
    credential: 'None',
    credentialKinds: [],
    fields: [],
    hookModes: type === 'GitHub' ? ['GitHub'] : [],
    appHook: false,
    listsItems: type === 'Rss' || type === 'GitHub',
    defaultInterval: type === 'Manual' || type === 'StaticDoc' ? 'Manual' : 'Daily',
    available: true,
  };
}

/**
 * The six connectors that need no server setup, each with a form of its own. When `GET /api/connectors` fails, the
 * picker offers these, so adding a web page or a note never depends on the catalog.
 */
export const BUILT_IN_CONNECTORS: readonly ConnectorDescriptor[] = [
  builtIn('WebPage', $localize`Web page`, 'Web'),
  builtIn('GitHub', 'GitHub', 'Code'),
  builtIn('Rss', 'RSS', 'Web'),
  builtIn('Api', 'API', 'Web'),
  builtIn('Manual', $localize`Notes`, 'Files'),
  builtIn('StaticDoc', $localize`Document`, 'Files'),
];

export type CatalogStatus = 'idle' | 'loading' | 'ready' | 'fallback';

/**
 * The connector catalog (CONTRACTS C31.4), read once per session: what the add-source picker offers, each connector's
 * settings for the generic form, its sign-in and its hook modes. If it can't be read, the built-in connectors stand in
 * (`fallback`), and the next `load()` tries again.
 */
@Injectable({ providedIn: 'root' })
export class ConnectorCatalog {
  private readonly api = inject(SourcesApiService);

  private readonly _descriptors = signal<readonly ConnectorDescriptor[]>([]);
  private readonly _status = signal<CatalogStatus>('idle');

  readonly status = this._status.asReadonly();
  /** In the picker's order. */
  readonly descriptors = computed(() => sortForPicker(this._descriptors()));

  /** Providers this server can connect accounts for: some connector reads through it and is set up. */
  readonly connectableProviders = computed(() => {
    const providers: CredentialProvider[] = [];
    for (const d of this.descriptors()) {
      if (
        d.credentialProvider &&
        d.available &&
        d.credentialKinds.length > 0 &&
        !providers.includes(d.credentialProvider)
      ) {
        providers.push(d.credentialProvider);
      }
    }
    return providers;
  });

  load(): void {
    const status = this._status();
    if (status === 'loading' || status === 'ready') {
      return;
    }
    this._status.set('loading');
    this.api.catalog().subscribe({
      next: (descriptors) => {
        this._descriptors.set(descriptors);
        this._status.set('ready');
      },
      error: () => {
        this._descriptors.set(BUILT_IN_CONNECTORS);
        this._status.set('fallback');
      },
    });
  }

  descriptor(type: ConnectorType): ConnectorDescriptor | undefined {
    return (
      this._descriptors().find((d) => d.type === type) ??
      BUILT_IN_CONNECTORS.find((d) => d.type === type)
    );
  }

  /** The connectors that read through a provider's account, in the picker's order. */
  forProvider(provider: CredentialProvider): ConnectorDescriptor[] {
    return this.descriptors().filter((d) => d.credentialProvider === provider);
  }
}

function sortForPicker(descriptors: readonly ConnectorDescriptor[]): ConnectorDescriptor[] {
  const rank = (d: ConnectorDescriptor) => {
    const index = PICKER_ORDER.indexOf(d.type);
    return index === -1 ? PICKER_ORDER.length : index;
  };
  // Array.prototype.sort is stable, so unknown types keep the catalog's order.
  return [...descriptors].sort((a, b) => rank(a) - rank(b));
}
