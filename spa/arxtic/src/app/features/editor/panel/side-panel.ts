import { Component, computed, inject, input, model, output } from '@angular/core';
import { TabDirective, TabListDirective } from '@jagveerllc/platform/ui';
import type { Editor } from '@tiptap/core';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { counted } from '@/shared/utils/words';
import { AssistantPanelComponent } from '../assistant/assistant-panel';
import { ChangesPanelComponent } from '../changes/changes-panel';
import { CommentsPanelComponent } from '../comments/comments-panel';
import { CommentsStore } from '../comments/comments.store';
import { EditorIconComponent } from '../icons';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { HistoryPanelComponent } from './history-panel';
import { SourcesPanelComponent } from './sources-panel';

export type PanelTab = 'changes' | 'comments' | 'sources' | 'history' | 'assistant';

interface TabInfo {
  id: PanelTab;
  label: string;
}

const TABS: TabInfo[] = [
  { id: 'changes', label: $localize`Changes` },
  { id: 'comments', label: $localize`Comments` },
  { id: 'sources', label: $localize`Sources` },
  { id: 'history', label: $localize`History` },
  { id: 'assistant', label: $localize`Assistant` },
];

/**
 * The editor's right panel: Changes, Comments, Sources (what the live sections read, and how fresh it is), History
 * and (when AI is available) Assistant. On phones it covers the document as a sheet.
 */
@Component({
  selector: 'app-editor-side-panel',
  standalone: true,
  imports: [
    AssistantPanelComponent,
    ChangesPanelComponent,
    CommentsPanelComponent,
    HistoryPanelComponent,
    SourcesPanelComponent,
    EditorIconComponent,
    TabDirective,
    TabListDirective,
  ],
  host: { class: 'editor-side-panel', role: 'complementary', '[attr.aria-label]': 'name' },
  template: `
    <div class="flex items-center gap-1 border-b border-line pr-2">
      <div class="editor-panel-tabs" appTabList i18n-aria-label aria-label="Panel">
        @for (t of tabs(); track t.id) {
          <button
            class="tab"
            [class.tab-active]="shownTab() === t.id"
            [id]="'panel-tab-' + t.id"
            [appTab]="shownTab() === t.id"
            [controls]="'panel-' + t.id"
            (click)="tab.set(t.id)"
            [attr.data-testid]="'panel-tab-' + t.id"
          >
            {{ t.label }}
            @if (t.id === 'changes' && waiting() > 0) {
              <span
                class="live-tab-count"
                [attr.aria-label]="counted.changesWaiting(waiting())"
                data-testid="changes-count"
                >{{ waiting() }}</span
              >
            }
            @if (t.id === 'comments' && openComments() > 0) {
              <span
                class="live-tab-count"
                [attr.aria-label]="counted.open(openComments())"
                data-testid="comments-count"
                >{{ openComments() }}</span
              >
            }
          </button>
        }
      </div>
      <button
        type="button"
        class="btn btn-ghost btn-icon btn-sm ml-auto"
        i18n-aria-label
        aria-label="Close panel"
        (click)="closed.emit()"
      >
        <app-editor-icon name="close" />
      </button>
    </div>
    @for (t of tabs(); track t.id) {
      @if (shownTab() === t.id) {
        <div
          class="editor-panel-body"
          role="tabpanel"
          [id]="'panel-' + t.id"
          [attr.aria-labelledby]="'panel-tab-' + t.id"
          [attr.data-testid]="'panel-' + t.id"
        >
          @switch (t.id) {
            @case ('changes') {
              <app-changes-panel [editor]="editor()" />
            }
            @case ('comments') {
              <app-comments-panel [documentId]="documentId()" />
            }
            @case ('sources') {
              <app-sources-panel />
            }
            @case ('history') {
              <app-history-panel
                [documentId]="documentId()"
                [editor]="editor()"
                [editable]="editable()"
                [(wanted)]="version"
              />
            }
            @case ('assistant') {
              <app-assistant-panel
                [documentId]="documentId()"
                [editor]="editor()"
                [editable]="editable()"
              />
            }
          }
        </div>
      }
    }
  `,
})
export class EditorSidePanelComponent {
  readonly name = $localize`Document panel`;
  readonly counted = counted;
  private readonly settings = inject(APP_CONFIG).settings;
  private readonly workspaces = inject(WorkspaceService);
  private readonly live = inject(LiveSectionsStore, { optional: true });
  private readonly comments = inject(CommentsStore, { optional: true });

  readonly documentId = input.required<string>();
  readonly editor = input.required<Editor>();
  readonly editable = input(false);
  /**
   * A member's page: Sources, History and the Assistant are there. A guest's page (the shared routes) has none of
   * them: guests never see sources or versions and never trigger AI (C16.1), whatever the workspace the app last
   * opened allows.
   */
  readonly member = input(true);
  readonly tab = model<PanelTab>('history');
  /** The version the History tab opens (see its `wanted`). */
  readonly version = model<string | null>(null);
  readonly closed = output<void>();

  /** Suggestions waiting in the document (none for Viewers, who read the accepted view). */
  readonly waiting = computed(() => {
    const live = this.live;
    if (!live?.showsSuggestions()) return 0;
    // The API's list once it's read (it's current right after an accept); the document's marks until then.
    return live.suggestionsState() === 'ready'
      ? live.suggestions().length
      : live.docSuggestions().length;
  });

  /** Open threads the list holds (it's read once the Comments tab has been open). */
  readonly openComments = computed(() => this.comments?.openCount() ?? 0);

  /** The Assistant tab only when the server and the workspace's plan have it. It, Sources and History only for members. */
  readonly tabs = computed(() =>
    TABS.filter((t) => {
      if (t.id === 'assistant')
        return this.member() && this.settings.assistant && this.workspaces.aiAvailable();
      return (t.id !== 'history' && t.id !== 'sources') || this.member();
    })
  );
  /** The tab shown: the chosen one while it's there, else the first. */
  readonly shownTab = computed(() => {
    const tabs = this.tabs();
    return tabs.some((t) => t.id === this.tab()) ? this.tab() : (tabs[0]?.id ?? 'changes');
  });
}
