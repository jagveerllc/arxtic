import { Component, computed, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { SharedDocument } from '@/api/sharing';
import { accessLabel } from '@/features/sharing/access-label';

/** A document of another workspace that someone shared with the person, in a `card-flush` list; it opens for guests. */
@Component({
  selector: 'app-shared-document-row',
  standalone: true,
  imports: [RouterLink, RelativeTimePipe],
  host: { class: 'list-row flex-wrap gap-x-3 gap-y-2 py-3', 'data-testid': 'shared-document' },
  template: `
    @let doc = document();
    <a
      [routerLink]="['/shared/d', doc.id]"
      class="min-w-0 flex-1 basis-56"
      data-testid="shared-open"
    >
      <span class="block truncate text-sm font-medium text-fg">{{ title() }}</span>
      <span class="block truncate text-xs text-fg-3" i18n>
        {{
          doc.workspaceName // i18n(ph="workspace")
        }}
        · shared by
        {{
          doc.sharedBy.name // i18n(ph="person")
        }}
        {{
          doc.sharedAt | relativeTime // i18n(ph="when")
        }}
      </span>
    </a>
    <span class="badge shrink-0">{{ accessLabel(doc.access) }}</span>
    <ng-content />
  `,
})
export class SharedDocumentRowComponent {
  readonly document = input.required<SharedDocument>();
  readonly title = computed(() => titleOf(this.document()));
  readonly accessLabel = accessLabel;
}

export function titleOf(document: SharedDocument): string {
  return document.title || $localize`Untitled`;
}
