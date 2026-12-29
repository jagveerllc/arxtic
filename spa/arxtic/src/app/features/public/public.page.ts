import {
  Component,
  DOCUMENT,
  DestroyRef,
  ElementRef,
  ViewEncapsulation,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { APP_CONFIG } from '@/core/config';
import { ReportButton } from '@jagveerllc/platform/accounts';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { PublicPageView } from '@/api/sharing';
import { visit } from '@/shared/utils/visits';
import { PublicPageClient } from './public-page-client';
import { redrawDiagramsOnThemeChange, renderDiagrams } from './public-mermaid';
import { PublicRenderer, headingSlug } from './public-render';

type Phase = 'loading' | 'ready' | 'missing' | 'error';

/** The server's `Public:PollSeconds` is 10 to 300; this is used until the first answer says. */
const DEFAULT_POLL_SECONDS = 30;

const relative = new RelativeTimePipe();

/**
 * `/p/:token`, a public page (CONTRACTS C21): a document's accepted content for anyone with the address, without
 * sign-in, outside the app shell and in its own chunk. It shows the title, when it was last updated, a "Live" marker
 * on live sections, the sources footer when the publisher turned it on, and a "Published with" line.
 *
 * The content is rendered with doc-core's schema through ProseMirror's DOMSerializer ({@link PublicRenderer}), with
 * Mermaid loaded only for a diagram. While the page is visible it checks for changes every `pollSeconds`
 * (`If-None-Match`, so an unchanged page is a 304), and pauses while hidden. A change replaces only the top-level
 * blocks that changed, keeping the reading position. An unpublished page turns into "not available" at the next check.
 *
 * Nothing here loads from elsewhere: images come from the page's own route, links carry no referrer, the page is read
 * without credentials, and it asks search engines not to index it. Only a report needs a person who is signed in.
 */
@Component({
  selector: 'app-public-page',
  imports: [ReportButton],
  standalone: true,
  encapsulation: ViewEncapsulation.None,
  host: { '(document:visibilitychange)': 'onVisibility()' },
  template: `
    <div class="public-page" data-testid="public-page" [attr.data-phase]="phase()">
      @switch (phase()) {
        @case ('loading') {
          <div class="public-state" role="status" i18n-aria-label aria-label="Loading">
            <span role="status"
              ><span class="spinner text-accent-fg" aria-hidden="true"></span
              ><span class="sr-only" i18n>Loading</span></span
            >
          </div>
        }
        @case ('missing') {
          <main class="public-state" data-testid="public-missing">
            <h1 i18n class="public-title">This page isn't available</h1>
            <p i18n class="public-note">
              It may have been unpublished, or the address may be wrong.
            </p>
          </main>
        }
        @case ('error') {
          <main class="public-state" data-testid="public-error">
            <h1 i18n class="public-title">This page couldn't be loaded</h1>
            <p i18n class="public-note">Check your connection and try again.</p>
            <button i18n type="button" class="btn btn-secondary mt-6" (click)="retry()">
              Try again
            </button>
          </main>
        }
      }
      <main class="public-main" [hidden]="phase() !== 'ready'">
        <header>
          <h1 class="public-title" data-testid="public-title">{{ view()?.title || untitled }}</h1>
          @if (view()?.updatedAt; as at) {
            <p class="public-note">
              <ng-container i18n
                >Updated
                <time [attr.datetime]="at" data-testid="public-updated">{{
                  updated()
                }}</time></ng-container
              >
              @if (view()?.lastVerifiedAt; as verified) {
                &ngsp;<ng-container i18n
                  >· Last verified
                  <time [attr.datetime]="verified" data-testid="public-verified">{{
                    when(verified)
                  }}</time></ng-container
                >
              }
            </p>
          }
        </header>
        <article
          #content
          class="editor-content public-content"
          (click)="onContentClick($event)"
          data-testid="public-content"
        ></article>
        @if (citations().length > 0) {
          <footer class="public-sources" data-testid="public-citations">
            <h2 i18n class="public-sources-title">Sources</h2>
            <ul>
              @for (c of citations(); track $index) {
                <li>
                  @if (webUrl(c.url); as url) {
                    <a
                      [href]="url"
                      target="_blank"
                      rel="nofollow ugc noopener noreferrer"
                      referrerpolicy="no-referrer"
                      >{{ c.name }}</a
                    >
                  } @else {
                    <span>{{ c.name }}</span>
                  }
                  @if (c.fetchedAt) {
                    &ngsp;<span i18n class="public-note">· checked {{ when(c.fetchedAt) }}</span>
                  }
                </li>
              }
            </ul>
          </footer>
        }
        <footer class="public-credit">
          <p i18n>Published with {{ appName }}</p>
          <app-report-button
            i18n-heading
            heading="Report this page"
            kind="page"
            [itemId]="token()"
            buttonClass="link"
          />
        </footer>
      </main>
    </div>
  `,
  styles: `
    .public-page {
      min-height: 100vh;
      background: var(--color-canvas);
      color: var(--color-fg);
    }
    .public-state {
      display: flex;
      min-height: 70vh;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: 3rem 1rem;
      text-align: center;
    }
    .public-main {
      max-width: 46rem;
      margin: 0 auto;
      padding: 2.5rem 1rem 2rem;
    }
    @media (min-width: 40rem) {
      .public-main {
        padding: 4rem 1.5rem 3rem;
      }
    }
    .public-main[hidden] {
      display: none;
    }
    .public-title {
      font-family: var(--font-display);
      font-size: 1.75rem;
      font-weight: 600;
      line-height: 1.25;
      overflow-wrap: anywhere;
    }
    @media (min-width: 40rem) {
      .public-title {
        font-size: 2.125rem;
      }
    }
    .public-note {
      margin-top: 0.5rem;
      font-size: 13px;
      color: var(--color-fg-3);
    }
    .public-content {
      margin-top: 2rem;
      min-height: 0;
      overflow-anchor: none;
    }
    .public-content img {
      max-width: 100%;
      height: auto;
      border-radius: 0.5rem;
    }
    .public-content aside[data-callout] {
      padding: 0.75rem 1rem;
      border: 1px solid var(--color-line);
      border-left-width: 3px;
      border-radius: 0.6rem;
      background: var(--color-surface);
    }
    .public-content aside[data-tone='info'] {
      border-left-color: var(--color-info-fg);
    }
    .public-content aside[data-tone='warning'] {
      border-left-color: var(--color-warning-fg);
    }
    .public-content aside[data-tone='success'] {
      border-left-color: var(--color-success-fg);
    }
    .public-content aside[data-tone='danger'] {
      border-left-color: var(--color-danger-fg);
    }
    .public-content details {
      padding: 0.5rem 0.875rem;
      border: 1px solid var(--color-line);
      border-radius: 0.6rem;
    }
    .public-content summary {
      cursor: pointer;
      font-weight: 500;
    }
    .public-content details[open] > summary {
      margin-bottom: 0.5rem;
    }
    .public-content section[data-live-section] {
      padding-left: 0.875rem;
      border-left: 2px solid var(--color-accent-line);
    }
    .public-content section[data-live-section] > * + *,
    .public-content .public-embed > * + * {
      margin-top: 0.75em;
    }
    .public-content .public-embed {
      padding-left: 0.875rem;
      border-left: 2px solid var(--color-accent-line);
    }
    .public-content .public-embed-missing {
      color: var(--color-fg-3);
      font-style: italic;
    }
    .public-content .public-live {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.375rem;
      font-size: 12px;
      line-height: 1.4;
      color: var(--color-fg-3);
    }
    .public-live > * + *::before {
      content: '·';
      margin-right: 0.375rem;
    }
    .public-live > .public-live-note::before {
      content: none;
    }
    .public-live-note {
      padding: 0.05rem 0.4rem;
      border: 1px solid var(--color-line);
      border-radius: 999px;
      color: var(--color-fg-2);
    }
    .public-live-badge {
      padding: 0.05rem 0.4rem;
      border-radius: 999px;
      background: var(--color-accent-soft);
      color: var(--color-accent-fg);
      font-weight: 600;
      letter-spacing: 0.02em;
    }
    figure.whiteboard {
      margin: 0;
      border: 1px solid var(--color-line);
      border-radius: 0.75rem;
      overflow: hidden;
    }
    .public-mermaid {
      display: flex;
      justify-content: center;
      margin: 0;
      overflow-x: auto;
    }
    .public-mermaid svg {
      max-width: 100%;
      height: auto;
    }
    .public-sources {
      margin-top: 3rem;
      padding-top: 1.25rem;
      border-top: 1px solid var(--color-line);
      font-size: 14px;
    }
    .public-sources-title {
      margin-bottom: 0.5rem;
      font-weight: 600;
    }
    .public-sources li + li {
      margin-top: 0.25rem;
    }
    .public-sources a {
      color: var(--color-accent-fg);
      text-decoration: underline;
      text-underline-offset: 2px;
      overflow-wrap: anywhere;
    }
    .public-credit {
      display: flex;
      flex-wrap: wrap;
      gap: 0.25rem 1rem;
      margin-top: 3rem;
      font-size: 12px;
      color: var(--color-fg-3);
    }
  `,
})
export class PublicPageComponent {
  readonly untitled = $localize`Untitled`;
  private readonly client = inject(PublicPageClient);
  private readonly document = inject(DOCUMENT);
  private readonly content = viewChild<ElementRef<HTMLElement>>('content');

  /** The `:token` route parameter. */
  readonly token = input.required<string>();
  readonly appName = inject(APP_CONFIG).app.name;

  readonly phase = signal<Phase>('loading');
  readonly view = signal<PublicPageView | null>(null);
  /** Moves on at every check, so the relative times follow. */
  private readonly now = signal(Date.now());
  readonly updated = computed(() => {
    this.now();
    return relative.transform(this.view()?.updatedAt);
  });
  readonly citations = computed(() => this.view()?.citations ?? []);

  private etag: string | null = null;
  private blocks = new Map<string, { json: string; element: HTMLElement }>();
  private timer: ReturnType<typeof setTimeout> | null = null;
  /** Hidden when a check was due: it runs when the page is visible again. */
  private paused = false;
  private generation = 0;
  /** When the reader last had this page open, in this browser. */
  private lastVisit: number | null = null;
  private readonly title = this.document.title;
  private readonly restoreMetas: (() => void)[] = [];

  constructor() {
    // Never indexed, and no referrer from anything on the page (nginx sends the same as headers).
    this.meta('robots', 'noindex, nofollow');
    this.meta('referrer', 'no-referrer');
    effect(() => {
      const token = this.token();
      untracked(() => this.start(token));
    });
    redrawDiagramsOnThemeChange(() => this.content()?.nativeElement);
    inject(DestroyRef).onDestroy(() => {
      this.generation++;
      this.clearTimer();
      this.restoreMetas.forEach((restore) => restore());
      this.document.title = this.title;
    });
  }

  retry(): void {
    this.start(this.token());
  }

  /** `#fragment` links scroll to their heading on this page (headings have no `id`, so nothing else can match). */
  onContentClick(event: MouseEvent): void {
    const link = (event.target as Element | null)?.closest?.('a[href^="#"]');
    if (!link) return;
    event.preventDefault();
    let target: string;
    try {
      target = decodeURIComponent(link.getAttribute('href')!.slice(1));
    } catch {
      return;
    }
    const host = this.content()?.nativeElement;
    if (!host) return;
    const heading = Array.from(host.querySelectorAll<HTMLElement>('[data-anchor]')).find(
      (h) => h.dataset['anchor'] === headingSlug(target) || h.getAttribute('data-id') === target
    );
    heading?.scrollIntoView({ block: 'start' });
  }

  onVisibility(): void {
    if (this.document.visibilityState === 'hidden') {
      visit(this.token(), this.document.defaultView);
      if (this.timer) {
        this.clearTimer();
        this.paused = true;
      }
    } else if (this.paused) {
      this.paused = false;
      void this.check(this.generation);
    }
  }

  /** A web address from the citations footer, only `http(s)`. */
  webUrl(url: string | null): string | null {
    return url && /^https?:\/\//i.test(url) ? url : null;
  }

  when(at: string): string {
    this.now();
    return relative.transform(at);
  }

  private start(token: string): void {
    this.generation++;
    this.clearTimer();
    this.paused = false;
    this.etag = null;
    this.blocks.clear();
    this.content()?.nativeElement.replaceChildren();
    this.view.set(null);
    this.phase.set('loading');
    this.lastVisit = visit(token, this.document.defaultView);
    void this.check(this.generation, token);
  }

  private async check(generation: number, token = this.token()): Promise<void> {
    this.timer = null;
    if (this.document.visibilityState === 'hidden' && this.phase() === 'ready') {
      this.paused = true;
      return;
    }
    const result = await this.client.get(token, this.etag);
    if (generation !== this.generation) return;
    this.now.set(Date.now());
    const poll = clampPoll(this.view()?.pollSeconds);
    switch (result.status) {
      case 'ok':
        this.etag = result.etag;
        this.apply(result.view, token);
        this.phase.set('ready');
        this.schedule(clampPoll(result.view.pollSeconds));
        break;
      case 'unchanged':
        this.refreshTimes();
        this.schedule(poll);
        break;
      case 'missing':
        // Unpublished (or never was): nothing of it stays on the page.
        this.blocks.clear();
        this.content()?.nativeElement.replaceChildren();
        this.view.set(null);
        this.document.title = this.title;
        this.phase.set('missing');
        break;
      case 'busy':
        this.schedule(result.retryAfter ?? poll * 2);
        break;
      case 'failed':
        if (this.phase() === 'loading') this.phase.set('error');
        else this.schedule(poll);
        break;
    }
  }

  private apply(view: PublicPageView, token: string): void {
    this.view.set(view);
    this.document.title = view.title || this.untitled;
    const sections = new Map(view.sections.map((s) => [s.sectionId, s]));
    const embeds = view.embeds ?? {};
    const renderer = new PublicRenderer(this.document, {
      token,
      lastVisit: this.lastVisit,
      section: (id) => sections.get(id),
      embed: (id) => (Object.prototype.hasOwnProperty.call(embeds, id) ? embeds[id] : undefined),
    });
    const host = this.content()?.nativeElement;
    if (!host) return;
    const restore = this.keepPosition(host);
    const next = new Map<string, { json: string; element: HTMLElement }>();
    const elements: HTMLElement[] = [];
    for (const { key, json, block } of renderer.blocks(view.content)) {
      const sectionId = block.attrs?.['sectionId'];
      // A section's marker shows its title and last change, which live outside the content.
      // An embed's content lives outside it too (C42.5).
      const outside =
        block.type === 'sectionEmbed'
          ? typeof sectionId === 'string'
            ? embeds[sectionId]
            : null
          : sections.get(String(sectionId));
      const seen =
        typeof sectionId === 'string' ? `${json}${JSON.stringify(outside ?? null)}` : json;
      const old = this.blocks.get(key);
      const element = old && old.json === seen ? old.element : renderer.render(block);
      if (!element) continue;
      next.set(key, { json: seen, element });
      elements.push(element);
    }
    host.replaceChildren(...elements);
    this.blocks = next;
    this.refreshTimes();
    restore();
    void renderDiagrams(host);
  }

  /**
   * The first block at least partly in view, and where it is: after the blocks change, the page scrolls so it's back
   * where it was. Blocks above it that changed size don't move what the reader is reading.
   */
  private keepPosition(host: HTMLElement): () => void {
    const window = this.document.defaultView;
    if (!window || window.scrollY <= 0) return () => undefined;
    const anchor = Array.from(host.children).find((el) => el.getBoundingClientRect().bottom > 0);
    if (!anchor) return () => undefined;
    const before = anchor.getBoundingClientRect().top;
    return () => {
      if (anchor.isConnected) window.scrollBy(0, anchor.getBoundingClientRect().top - before);
    };
  }

  private refreshTimes(): void {
    const host = this.content()?.nativeElement;
    for (const time of Array.from(
      host?.querySelectorAll<HTMLTimeElement>('time.public-live-time') ?? []
    )) {
      time.textContent = `${time.dataset['what']} ${relative.transform(time.dateTime)}`;
    }
  }

  private schedule(seconds: number): void {
    this.clearTimer();
    const generation = this.generation;
    this.timer = setTimeout(() => void this.check(generation), seconds * 1000);
  }

  private clearTimer(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  /** Sets a meta tag while this page is open. One that index.html has is changed, never doubled, and put back after. */
  private meta(name: string, content: string): void {
    const own = this.document.head.querySelector<HTMLMetaElement>(`meta[name="${name}"]`);
    const before = own?.content ?? '';
    const meta = own ?? this.document.createElement('meta');
    meta.name = name;
    meta.content = content;
    if (!own) this.document.head.append(meta);
    this.restoreMetas.push(() => (own ? (own.content = before) : meta.remove()));
  }
}

function clampPoll(seconds: number | undefined): number {
  return typeof seconds === 'number' && Number.isFinite(seconds)
    ? Math.min(300, Math.max(10, seconds))
    : DEFAULT_POLL_SECONDS;
}
