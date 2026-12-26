import {
  Component,
  DOCUMENT,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { Router } from '@angular/router';
import { firstValueFrom, type Subscription } from 'rxjs';
import { AngularNodeViewComponent } from 'ngx-tiptap';
import { blockSuggestion, isUuid } from '@arxtic/doc-core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { redrawDiagramsOnThemeChange, renderDiagrams } from '@/features/public/public-mermaid';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { EmbedRenderer, copiedBlocks } from './embed-render';
import { EmbedsApi, type EmbedAnswer, type SectionEmbedView } from './embeds-api';
import { EmbedsStore } from './embeds.store';

/** Until the first answer says (`Embeds:PollSeconds`, 10 to 300). */
export const DEFAULT_POLL_SECONDS = 30;
/** A new embed isn't in the host's stored projection until its save debounce: 404 is "loading" this long (C42.6). */
export const MISSING_GRACE_MS = 30_000;
/** How often a 404 is asked again during the grace. */
export const MISSING_RETRY_MS = 5_000;

type Phase = 'loading' | 'ok' | 'unavailable' | 'missing' | 'error';

/**
 * `sectionEmbed {sectionId}` (CONTRACTS C42.7): another document's live section shown here, read-only. Its content
 * comes from the embed route as that document's reader view, rendered through doc-core's schema and `DOMSerializer`
 * as on the public page: no second Y.Doc and no collab connection. A thin header reads "Live · <title> · from
 * <document>", with Open (when the reader may open the document) and Copy here (for this document's editors).
 *
 * It asks again every `pollSeconds` with `If-None-Match` while the tab is visible, and pauses while it's hidden (as the
 * public page does). A 404 means the host's stored projection doesn't list the embed yet (it trails the editor by the save
 * debounce, and a pending insertion isn't in it at all): it shows as loading and is asked every 5 s for 30 s, then
 * as not available, still asking at the usual pace. Placeholders get Remove for editors.
 */
@Component({
  selector: 'app-section-embed-view',
  standalone: true,
  imports: [RelativeTimePipe],
  host: {
    class: 'editor-node editor-node-embed',
    contenteditable: 'false',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-section-id]': 'sectionId()',
    '[attr.data-id]': 'blockId()',
    '[attr.data-status]': 'phase()',
    '[class.is-selected]': 'selected()',
  },
  template: `
    <section class="editor-embed" data-testid="section-embed" [attr.aria-label]="label(title())">
      <header class="editor-embed-header live-header" data-drag-handle role="group">
        <span class="live-badge" aria-hidden="true">
          <span class="editor-live-dot" data-tone="ok"></span>
          <ng-container i18n>Live</ng-container>
        </span>
        <span class="live-title" data-testid="embed-title">{{ title() }}</span>
        @if (sourceTitle(); as from) {
          <span i18n class="live-meta" data-testid="embed-source">from {{ from }}</span>
        }
        @if (shown()?.lastChangedAt; as changed) {
          <span i18n class="live-meta" data-testid="embed-updated"
            >Updated {{ changed | relativeTime }}</span
          >
        }
        <span class="live-actions">
          @if (phase() === 'ok' && shown()?.source; as source) {
            <button
              i18n
              type="button"
              class="live-action"
              (click)="open(source.url)"
              i18n-title
              title="Open its document"
              data-testid="embed-open"
            >
              <span class="live-action-label">Open</span>
            </button>
          }
          @if (editable() && phase() === 'ok') {
            <button
              i18n
              type="button"
              class="live-action"
              (click)="copyHere()"
              i18n-title
              title="Replace this with its current content, as ordinary text"
              data-testid="embed-copy-here"
            >
              <span class="live-action-label">Copy here</span>
            </button>
          }
        </span>
      </header>
      @switch (phase()) {
        @case ('loading') {
          <div
            class="editor-embed-loading skeleton"
            role="status"
            i18n-aria-label
            aria-label="Loading the embedded section"
            data-testid="embed-loading"
          ></div>
        }
        @case ('ok') {
          <div #content class="editor-embed-content" data-testid="embed-content"></div>
        }
        @default {
          <div
            class="editor-embed-placeholder"
            role="note"
            data-testid="embed-placeholder"
            [attr.data-reason]="reason()"
          >
            <p>{{ placeholder() }}</p>
            @if (editable()) {
              <button
                i18n
                type="button"
                class="btn btn-secondary btn-sm"
                (click)="remove()"
                data-testid="embed-remove"
              >
                Remove
              </button>
            }
          </div>
        }
      }
    </section>
  `,
})
export class SectionEmbedViewComponent extends AngularNodeViewComponent {
  readonly label = (title: string) => $localize`Embedded live section: ${title}:title:`;

  private readonly api = inject(EmbedsApi);
  private readonly documentApi = inject(EDITOR_DOCUMENT_API);
  private readonly store = inject(EmbedsStore, { optional: true });
  private readonly router = inject(Router);
  private readonly document = inject(DOCUMENT);
  private readonly contentHost = viewChild<ElementRef<HTMLElement>>('content');
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });

  readonly sectionId = computed(() => {
    const id = this.node().attrs['sectionId'];
    return isUuid(id) ? id : null;
  });
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);
  /** Follows the page; without it, the editor's setting. */
  readonly editable = computed(() => this.editableNow?.() ?? this.editor().isEditable);

  readonly shown = signal<SectionEmbedView | null>(null);
  readonly phase = signal<Phase>('loading');
  /** The document's title, as last shown: a placeholder names it when an answer no longer does. */
  private readonly lastSourceTitle = signal<string | null>(null);

  readonly title = computed(() => this.shown()?.title || $localize`Embedded section`);
  readonly sourceTitle = computed(() =>
    this.phase() === 'ok' ? (this.shown()?.source?.title ?? null) : null
  );
  readonly reason = computed(() =>
    this.phase() === 'missing' ? 'not-available' : (this.shown()?.reason ?? 'not-available')
  );
  readonly placeholder = computed(() => {
    if (this.phase() === 'error')
      return $localize`This section couldn't be loaded. It is tried again soon.`;
    if (this.phase() === 'missing' && this.suggestionOp() === 'insert')
      return $localize`This section shows once the suggestion is accepted.`;
    const named = this.lastSourceTitle();
    switch (this.reason()) {
      case 'source-in-trash':
        return named
          ? $localize`${named}:named: is in the trash.`
          : $localize`Its document is in the trash.`;
      case 'section-removed':
        return named
          ? $localize`This section was removed from ${named}:named:.`
          : $localize`This section was removed from its document.`;
      default:
        return $localize`You can't see this section.`;
    }
  });

  private etag: string | null = null;
  private pollSeconds = DEFAULT_POLL_SECONDS;
  private missingSince: number | null = null;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private request: Subscription | null = null;
  /** A poll came due while the tab was hidden: it runs when the tab is visible again. */
  private due = false;
  private generation = 0;
  private destroyed = false;
  private signing = 0;

  /** The clock (tests). */
  now: () => number = Date.now;

  constructor() {
    super();
    // A section ID (the node's, or one changed by an undo or a remote edit) starts over.
    effect(() => {
      const sectionId = this.sectionId();
      untracked(() => this.restart(sectionId));
    });
    // The content, whenever an answer brings new content.
    effect(() => {
      const view = this.shown();
      const host = this.contentHost()?.nativeElement;
      if (host && view?.status === 'ok') untracked(() => this.render(host, view));
    });
    redrawDiagramsOnThemeChange(() => this.contentHost()?.nativeElement);
    const onVisibility = () => this.resume();
    this.document.addEventListener('visibilitychange', onVisibility);
    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      this.clearTimer();
      this.request?.unsubscribe();
      this.document.removeEventListener('visibilitychange', onVisibility);
    });
  }

  /** Opens the section's document. */
  open(url: string): void {
    if (url.startsWith('/')) void this.router.navigateByUrl(url);
  }

  /** "Copy here": the node becomes its current content as ordinary blocks, a person's own edit (undoable). */
  copyHere(): void {
    const view = this.shown();
    const pos = this.getPos()();
    if (!this.editable() || view?.status !== 'ok' || typeof pos !== 'number') return;
    const blocks = copiedBlocks(view.content);
    const range = { from: pos, to: pos + this.node().nodeSize };
    const chain = this.editor().chain().focus();
    (blocks.length ? chain.insertContentAt(range, blocks) : chain.deleteRange(range)).run();
  }

  remove(): void {
    if (this.editable()) this.deleteNode()();
  }

  private restart(sectionId: string | null): void {
    this.generation++;
    this.clearTimer();
    this.request?.unsubscribe();
    this.request = null;
    this.etag = null;
    this.missingSince = null;
    this.shown.set(null);
    // Without a host to ask through (no page, or one that hasn't said which document it shows), nothing can be shown.
    if (!sectionId || !this.store?.documentId()) {
      this.phase.set('missing');
      return;
    }
    this.phase.set('loading');
    this.poll();
  }

  private poll(): void {
    const sectionId = this.sectionId();
    const hostId = this.store?.documentId();
    if (this.destroyed || !sectionId || !hostId) return;
    if (this.document.visibilityState === 'hidden') {
      this.due = true;
      return;
    }
    this.due = false;
    const generation = this.generation;
    this.request = this.api
      .get(this.store!.routesBase(), hostId, sectionId, this.etag)
      .subscribe((answer) => {
        if (generation === this.generation) this.handle(answer);
      });
  }

  private handle(answer: EmbedAnswer): void {
    switch (answer.status) {
      case 'ok': {
        const view = answer.view;
        this.missingSince = null;
        this.etag = answer.etag;
        this.pollSeconds =
          view.pollSeconds >= 10 && view.pollSeconds <= 300
            ? view.pollSeconds
            : DEFAULT_POLL_SECONDS;
        if (view.status === 'ok' && view.source?.title) this.lastSourceTitle.set(view.source.title);
        this.shown.set(view);
        this.phase.set(view.status === 'ok' ? 'ok' : 'unavailable');
        this.schedule(this.pollSeconds * 1000);
        return;
      }
      case 'unchanged':
        this.schedule(this.pollSeconds * 1000);
        return;
      case 'missing': {
        const now = this.now();
        this.missingSince ??= now;
        this.etag = null;
        if (now - this.missingSince < MISSING_GRACE_MS) {
          if (this.phase() !== 'ok') this.phase.set('loading');
          this.schedule(MISSING_RETRY_MS);
        } else {
          this.shown.set(null);
          this.phase.set('missing');
          this.schedule(this.pollSeconds * 1000);
        }
        return;
      }
      case 'busy':
        this.schedule((answer.retryAfter ?? this.pollSeconds) * 1000);
        return;
      default:
        if (this.phase() === 'loading') this.phase.set('error');
        this.schedule(this.pollSeconds * 1000);
    }
  }

  private schedule(ms: number): void {
    this.clearTimer();
    if (this.destroyed) return;
    this.timer = setTimeout(() => {
      this.timer = null;
      this.poll();
    }, ms);
  }

  /** The tab is visible again: a poll that came due runs now. */
  private resume(): void {
    if (this.due && this.document.visibilityState !== 'hidden') this.poll();
  }

  private clearTimer(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  private render(host: HTMLElement, view: SectionEmbedView): void {
    const { elements, fileIds } = new EmbedRenderer(this.document).render(view.content);
    host.replaceChildren(...elements);
    void renderDiagrams(host);
    void this.sign(host, view, fileIds);
  }

  /**
   * Signed URLs for the content's images, through the section's document: a member's sign route takes any file of
   * the workspace, a guest's the document's own (C22), so a guest who may see the section sees its images too.
   */
  private async sign(host: HTMLElement, view: SectionEmbedView, fileIds: string[]): Promise<void> {
    const source = view.source?.documentId;
    if (!source || fileIds.length === 0) return;
    const signing = ++this.signing;
    let urls: Record<string, string>;
    try {
      urls =
        (await firstValueFrom(this.documentApi.signFiles(source, fileIds.slice(0, 200)))).urls ??
        {};
    } catch {
      urls = {};
    }
    if (signing !== this.signing || this.destroyed) return;
    for (const image of Array.from(
      host.querySelectorAll<HTMLImageElement>('img[data-embed-file-id]')
    )) {
      const url = urls[image.dataset['embedFileId'] ?? ''];
      if (url && /^(https?:\/\/|\/)/.test(url)) image.src = url;
      else image.remove();
    }
  }
}
