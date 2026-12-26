import type { AppOptions } from '@jagveerllc/platform/start';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { routes } from './app.routes';

/** What Arxtic adds to the shared start of every app. */
export function appOptions(): AppOptions {
  return {
    routes,
    pages: {
      workspace: true,
      destinations: ['search', 'sources', 'templates', 'trash', 'projects'],
      features: { 'p/:token': 'publicPages', 'settings/api-keys': 'apiKeys' },
    },
    workspaces: WorkspaceService,
    api: {
      // A source checked more often than the plan allows. Only then does the problem carry the link.
      links: { 'check-interval-too-short': [[$localize`Upgrade`, 'upgrade']] },
      // The title or brief shows both versions itself.
      handle: (problem) => problem.type === 'document-changed',
    },
  };
}
