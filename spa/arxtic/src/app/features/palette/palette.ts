import { Component, computed, inject, output, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  CommandPalette,
  type PaletteGroup,
  type PaletteItem,
  type PaletteSource,
  matchRank,
  rankBy,
} from '@jagveerllc/platform/palette';
import { map, of } from 'rxjs';
import {
  type DocumentDetail,
  type DocumentSummary,
  type SearchHit,
  snippetParts,
} from '@/api/documents';
import type { Project } from '@/api/types';
import { DocumentsApiService } from '@/core/services/documents-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { CreateDocumentDialogComponent } from '@/features/projects/create-document-dialog';
import { CreateProjectDialogComponent } from '@/features/projects/create-project-dialog';
import { ProjectsStore } from '@/features/projects/projects.store';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import { Pages } from '@/layouts/pages';
import { shortcuts, withEnglish } from './words';

const MAX_RECENT = 6;
const MAX_TITLES = 8;
/** The most recently edited title matches ranked for the list (the documents list's own maximum). */
const TITLE_CANDIDATES = 200;
const MAX_TEXT = 5;
const MAX_PROJECTS = 5;

const ICONS = {
  document:
    'M19.5 14.25v-2.625a3.375 3.375 0 00-3.375-3.375h-1.5A1.125 1.125 0 0113.5 7.125v-1.5a3.375 3.375 0 00-3.375-3.375H8.25m2.25 0H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 00-9-9z',
  recent: 'M12 6v6h4.5m4.5 0a9 9 0 11-18 0 9 9 0 0118 0z',
  star: 'M11.48 3.499a.562.562 0 011.04 0l2.125 5.111a.563.563 0 00.475.345l5.518.442c.499.04.701.663.321.988l-4.204 3.602a.563.563 0 00-.182.557l1.285 5.385a.562.562 0 01-.84.61l-4.725-2.885a.563.563 0 00-.586 0L6.982 20.54a.562.562 0 01-.84-.61l1.285-5.386a.562.562 0 00-.182-.557l-4.204-3.602a.563.563 0 01.321-.988l5.518-.442a.563.563 0 00.475-.345L11.48 3.5z',
  project:
    'M2.25 12.75V12A2.25 2.25 0 014.5 9.75h15A2.25 2.25 0 0121.75 12v.75m-8.69-6.44l-2.12-2.12a1.5 1.5 0 00-1.061-.44H4.5A2.25 2.25 0 002.25 6v12a2.25 2.25 0 002.25 2.25h15A2.25 2.25 0 0021.75 18V9a2.25 2.25 0 00-2.25-2.25h-5.379a1.5 1.5 0 01-1.06-.44z',
  new: 'M12 4.5v15m7.5-7.5h-15',
  import:
    'M3 16.5v2.25A2.25 2.25 0 005.25 21h13.5A2.25 2.25 0 0021 18.75V16.5m-13.5-9L12 3m0 0l4.5 4.5M12 3v13.5',
  ask: 'M9.813 15.904L9 18.75l-.813-2.846a4.5 4.5 0 00-3.09-3.09L2.25 12l2.846-.813a4.5 4.5 0 003.09-3.09L9 5.25l.813 2.846a4.5 4.5 0 003.09 3.09L15.75 12l-2.846.813a4.5 4.5 0 00-3.09 3.09zM18.259 8.715L18 9.75l-.259-1.035a3.375 3.375 0 00-2.455-2.456L14.25 6l1.036-.259a3.375 3.375 0 002.455-2.456L18 2.25l.259 1.035a3.375 3.375 0 002.456 2.456L21.75 6l-1.035.259a3.375 3.375 0 00-2.456 2.456z',
  search: 'M21 21l-5.197-5.197m0 0A7.5 7.5 0 105.196 5.196a7.5 7.5 0 0010.607 10.607z',
  sidebar: 'M3.75 6.75h16.5M3.75 12h16.5m-16.5 5.25h16.5',
  text: 'M3.75 6.75h16.5M3.75 12h16.5M12 17.25h8.25',
};

type Action = PaletteItem & { keywords: string };

/** Documents whose title has the text, and documents whose own text has it. */
interface Found {
  titles: DocumentSummary[];
  text: SearchHit[];
}

/**
 * The search box (Mod+K) with this app's own content: documents by title and by text, projects, asking the workspace,
 * and what the person can do here. An empty box shows the documents they opened last.
 */
@Component({
  selector: 'app-palette',
  imports: [CommandPalette, CreateDocumentDialogComponent, CreateProjectDialogComponent],
  template: `
    <app-command-palette [nav]="pages.all()" [source]="this" [shortcuts]="shortcuts" />
    @switch (dialog()) {
      @case ('project') {
        <app-create-project-dialog (close)="dialog.set(null)" (created)="openProject($event)" />
      }
      @case (null) {}
      @default {
        <app-create-document-dialog
          [markdown]="dialog() === 'markdown'"
          (close)="dialog.set(null)"
          (created)="openDocument($event)"
        />
      }
    }
  `,
})
export class PaletteComponent implements PaletteSource<Found> {
  protected readonly pages = inject(Pages);
  protected readonly shortcuts = shortcuts();
  private readonly workspaces = inject(WorkspaceService);
  private readonly projects = inject(ProjectsStore);
  private readonly starred = inject(StarredDocumentsStore);
  private readonly api = inject(DocumentsApiService);
  private readonly router = inject(Router);

  /** The sidebar: collapse or expand it (wide screens), or open the menu (phones). */
  readonly toggleSidebar = output<void>();

  protected readonly dialog = signal<'blank' | 'markdown' | 'project' | null>(null);
  /** The documents opened last, and the workspace they are in. */
  private readonly recent = signal<{ slug: string; documents: DocumentSummary[] } | null>(null);
  private readonly slug = computed(() => this.workspaces.current()?.slug);

  opened(): void {
    const slug = this.slug();
    if (!slug || !this.workspaces.included()) return;
    this.projects.ensureLoaded();
    this.starred.ensureLoaded();
    this.api.recent(MAX_RECENT).subscribe({
      next: (documents) => this.recent.set({ slug, documents }),
      error: () => undefined,
    });
  }

  find(query: string) {
    if (!this.slug() || !this.workspaces.included()) return { titles: of([]), text: of([]) };
    return {
      titles: this.api.list({ q: query, limit: TITLE_CANDIDATES }, { quiet: true }),
      text: this.api.search(query, {}, { quiet: true }).pipe(map((found) => found.hits)),
    };
  }

  groups(query: string, found: Partial<Found> | null): PaletteGroup[] {
    const slug = this.slug();
    if (!slug) return [];
    const actions = {
      name: $localize`Actions`,
      items: rankBy(this.actions(), (a) => `${a.label} ${a.keywords}`, query),
    };
    if (!query) return [this.start(slug), actions];

    const titles = rankTitles(found?.titles ?? [], query).slice(0, MAX_TITLES);
    const shown = new Set(titles.map((d) => d.id));
    const text = (found?.text ?? []).filter((hit) => !shown.has(hit.documentId));
    const ask: PaletteItem = {
      key: 'ask',
      label: $localize`Ask your workspace: “${query}:query:”`,
      detail: $localize`Answered from your documents`,
      icon: ICONS.ask,
      link: ['/w', slug, 'ask'],
      queryParams: { q: query, ask: '1' },
    };
    const search: PaletteItem = {
      key: 'search-text',
      label: $localize`Search documents for “${query}:query:”`,
      icon: ICONS.search,
      link: ['/w', slug, 'search'],
      queryParams: { q: query },
    };
    // Asking comes first for what reads as a question, and last otherwise.
    const question = looksLikeQuestion(query);
    return [
      { name: $localize`Ask`, items: this.pages.canAsk() && question ? [ask] : [] },
      {
        name: $localize`Documents`,
        items: titles.map((d) => this.documentItem(slug, d, ICONS.document)),
      },
      {
        name: $localize`Projects`,
        items: rankBy(this.projects.active(), (p) => p.name, query)
          .slice(0, MAX_PROJECTS)
          .map((p) => ({
            key: `project:${p.id}`,
            label: p.name,
            icon: ICONS.project,
            link: ['/w', slug, 'projects', p.id],
          })),
      },
      actions,
      {
        name: $localize`Mentioned in`,
        items: text.slice(0, MAX_TEXT).map((hit) => ({
          key: `text:${hit.documentId}`,
          label: hit.title || $localize`Untitled`,
          detail: snippetText(hit.snippetHtml) || this.projects.nameOf(hit.projectId),
          icon: ICONS.text,
          link: ['/w', slug, 'd', hit.documentId],
        })),
        last: true,
      },
      {
        name: $localize`More`,
        items: this.pages.canAsk() && !question ? [search, ask] : [search],
        last: true,
      },
    ];
  }

  protected openDocument(document: DocumentDetail): void {
    this.dialog.set(null);
    void this.router.navigate(['/w', this.slug(), 'd', document.id]);
  }

  protected openProject(project: Project): void {
    this.dialog.set(null);
    this.projects.upsert(project);
    void this.router.navigate(['/w', this.slug(), 'projects', project.id]);
  }

  /** What an empty box starts with: the documents opened last, else the starred ones. */
  private start(slug: string): PaletteGroup {
    const recent = this.recent();
    const [name, icon, documents] =
      recent?.slug === slug && recent.documents.length > 0
        ? [$localize`Recent`, ICONS.recent, recent.documents]
        : [$localize`Starred`, ICONS.star, this.starred.documents()];
    return {
      name,
      items: documents.slice(0, MAX_RECENT).map((d) => this.documentItem(slug, d, icon)),
    };
  }

  private documentItem(slug: string, document: DocumentSummary, icon: string): PaletteItem {
    return {
      key: `document:${document.id}`,
      label: document.title || $localize`Untitled`,
      detail: this.projects.nameOf(document.projectId),
      icon,
      link: ['/w', slug, 'd', document.id],
    };
  }

  private actions(): Action[] {
    const canEdit = this.workspaces.canEdit() && this.workspaces.included();
    const actions: (Action | false)[] = [
      canEdit &&
        this.projects.active().length > 0 && {
          key: 'new-document',
          label: $localize`New document`,
          icon: ICONS.new,
          keywords: 'create blank page',
          run: () => this.dialog.set('blank'),
        },
      canEdit &&
        this.projects.active().length > 0 && {
          key: 'import',
          label: $localize`Import a document`,
          detail: $localize`Markdown or Word`,
          icon: ICONS.import,
          keywords: 'upload markdown word docx file',
          run: () => this.dialog.set('markdown'),
        },
      canEdit && {
        key: 'new-project',
        label: $localize`New project`,
        icon: ICONS.project,
        keywords: 'create folder',
        run: () => this.dialog.set('project'),
      },
      {
        key: 'toggle-sidebar',
        label: $localize`Toggle sidebar`,
        icon: ICONS.sidebar,
        keywords: 'menu collapse expand navigation',
        run: () => this.toggleSidebar.emit(),
      },
    ];
    return actions
      .filter((action) => action !== false)
      .map((action) => ({ ...action, keywords: withEnglish(action.key, action.keywords) }));
  }
}

const QUESTION_START =
  /^(who|whom|whose|what|when|where|why|how|which|is|are|was|were|do|does|did|can|could|should|would|will|has|have|had)\b/i;

/** Reads as a question to answer ("how do refunds work", "pricing?"). */
export function looksLikeQuestion(query: string): boolean {
  if (query.endsWith('?')) return query.length > 1;
  return QUESTION_START.test(query) && query.split(/\s+/).length >= 3;
}

/** Titles that start with the query first, then a word that does, then the rest; most recently edited first within. */
function rankTitles(documents: readonly DocumentSummary[], query: string): DocumentSummary[] {
  const rank = (d: DocumentSummary) => matchRank(d.title || $localize`Untitled`, query) ?? 3;
  return [...documents].sort((a, b) => rank(a) - rank(b));
}

/** A search snippet as plain text (its `<mark>`s dropped). */
function snippetText(snippetHtml: string): string {
  return snippetParts(snippetHtml)
    .map((part) => part.text)
    .join('')
    .replace(/\s+/g, ' ')
    .trim();
}
