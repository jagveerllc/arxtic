import { Injectable, computed, inject } from '@angular/core';
import { Workspaces } from '@jagveerllc/platform/shell';
import { APP_CONFIG } from '@/core/config';

/** The person's workspaces, with what only Arxtic asks about the current one. */
@Injectable({ providedIn: 'root' })
export class WorkspaceService extends Workspaces {
  private readonly settings = inject(APP_CONFIG).settings;

  /** AI is on for this server and in the current workspace's plan. */
  readonly aiAvailable = computed(
    () => this.settings.ai.models.length > 0 && this.hasFeature('ai')
  );

  /** Why AI isn't available here, or null when it is. */
  readonly aiUnavailable = computed(() => {
    if (this.aiAvailable()) return null;
    return this.settings.ai.models.length
      ? $localize`AI generation isn't included in this workspace's plan.`
      : $localize`AI generation is turned off on this server. An administrator can enable it by configuring an AI provider.`;
  });
}
