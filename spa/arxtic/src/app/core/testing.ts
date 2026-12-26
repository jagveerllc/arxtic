/** The app around what a test is about. Not imported by application code. */
import {
  type EnvironmentProviders,
  type Provider,
  inject,
  makeEnvironmentProviders,
  provideEnvironmentInitializer,
} from '@angular/core';
import type { InstanceLink } from '@jagveerllc/platform/config';
import { type Workspace, Workspaces } from '@jagveerllc/platform/shell';
import { provideTestConfig, testWorkspace as aWorkspace } from '@jagveerllc/platform/testing';
import type { AppSettings } from './config';
import { WorkspaceService } from './workspaces/workspace.service';

/**
 * This server's settings: everything on, but for what the test changes. `features` are the instance's own switches,
 * `links` what its footer has.
 */
export function provideSettings(
  settings: Partial<AppSettings> = {},
  features: Record<string, boolean> = {},
  links: InstanceLink[] = []
): Provider {
  const all: AppSettings = {
    ai: { models: [{ id: 'standard', name: 'Standard', usageMultiplier: 1, default: true }] },
    assistant: true,
    answers: true,
    hooks: true,
    connectors: {
      available: ['StaticDoc', 'GitHub', 'Api', 'Rss', 'Manual', 'WebPage'],
      githubApp: true,
    },
  };
  return provideTestConfig({
    app: { name: 'Arxtic', version: '0.0.0-test' },
    customization: { instance: { id: 'arxtic', productId: 'arxtic' }, features, links },
    settings: { ...all, ...settings },
  });
}

/** The team Acme, which the person owns, on a plan with AI and no limits. */
export function testWorkspace(overrides: Parameters<typeof aWorkspace>[0] = {}): Workspace {
  return aWorkspace({
    id: 'ws-1',
    slug: 'acme',
    name: 'Acme',
    kind: 'Team',
    ...overrides,
    entitlements: {
      tier: 'team',
      features: ['ai'],
      limits: { projects: null, members: null },
      ...overrides.entitlements,
    },
  });
}

/** Makes `workspaces[0]` (or the given slug) the current workspace without any request. */
export function provideTestWorkspaces(
  workspaces: Workspace[] = [testWorkspace()],
  currentSlug = workspaces[0]?.slug
): EnvironmentProviders {
  return makeEnvironmentProviders([
    { provide: Workspaces, useExisting: WorkspaceService },
    provideEnvironmentInitializer(() => {
      const service = inject(WorkspaceService);
      service.setWorkspaces(workspaces);
      if (currentSlug) service.select(currentSlug);
    }),
  ]);
}
