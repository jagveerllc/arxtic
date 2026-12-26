import { Component, computed, inject } from '@angular/core';
import {
  type ApiKeyPermission,
  ApiKeysPage as SharedApiKeysPage,
} from '@jagveerllc/platform/accounts';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';

/** `/settings/api-keys`: what a key can do in Arxtic (CONTRACTS C27.2). The rest is the same in every app. */
@Component({
  selector: 'app-api-keys-settings',
  imports: [SharedApiKeysPage],
  template: `
    <app-api-keys-page
      [permissions]="permissions()"
      example="/api/workspaces/{slug}/documents"
      feature="agents"
    >
      <p i18n>
        To read a document as Markdown, add <code>/ID/export?format=md</code> to the address of the
        list, with the document's ID from it.
      </p>
    </app-api-keys-page>
  `,
})
export class ApiKeysPage {
  private readonly workspaces = inject(WorkspaceService);
  private readonly mcp = inject(APP_CONFIG).customization.features['mcp'] !== false;

  /** In the server's order. A Viewer's key only reads, and two of them work through MCP alone. */
  protected readonly permissions = computed<ApiKeyPermission[]>(() => {
    const viewer = !this.workspaces.canEdit();
    return [
      {
        id: 'read',
        label: $localize`Read`,
        description: $localize`Search and read projects, documents and comments.`,
      },
      {
        id: 'comment',
        label: $localize`Comment`,
        description: $localize`Start comment threads and reply to them.`,
        disabled: viewer,
      },
      {
        id: 'suggest',
        label: $localize`Suggest`,
        description: $localize`Propose edits and new documents for review through MCP.`,
        disabled: viewer || !this.mcp,
      },
      {
        id: 'apply',
        label: $localize`Apply`,
        description: this.mcp
          ? $localize`Create projects and documents. Edit directly and review suggestions through MCP. Risky edits still need review.`
          : $localize`Create projects and documents.`,
        disabled: viewer,
      },
      {
        id: 'manage',
        label: $localize`Manage`,
        description: $localize`Manage sources and run live sections through MCP. This can use the workspace’s AI allowance.`,
        disabled: viewer || !this.mcp,
      },
    ];
  });
}
