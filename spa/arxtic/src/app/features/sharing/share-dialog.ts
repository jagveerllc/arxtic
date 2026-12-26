import {
  Component,
  DOCUMENT,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { HiddenNotice } from '@jagveerllc/platform/accounts';
import { ShareDialog } from '@jagveerllc/platform/sharing';
import { ConfirmService, CopyField } from '@jagveerllc/platform/ui';
import type { PublicPage, PublicPageRequest, Sharing } from '@/api/sharing';
import { APP_CONFIG } from '@/core/config';
import { SharingApiService } from '@/core/services/sharing-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { DocumentShares } from './share-source';

/** Who can open a document: people, groups, the link, and the public page, which Owners and Admins publish. */
@Component({
  selector: 'app-document-sharing',
  imports: [CopyField, HiddenNotice, ShareDialog],
  template: `
    <app-share-dialog [source]="source()" (closed)="closed.emit()">
      @if (publicPages && sharing(); as s) {
        <section aria-labelledby="share-public-title" data-testid="share-public">
          <h3 i18n id="share-public-title" class="section-title text-sm">Public page</h3>
          @if (s.pageHidden) {
            <app-hidden-notice class="mt-2" i18n>
              Nobody can open a public page of this document.
            </app-hidden-notice>
          }
          @if (s.publicPage; as page) {
            <p i18n class="mt-1 text-sm text-fg-2">
              Anyone with this address can read the document without signing in. Search engines are
              asked not to index it. Suggestions waiting and comments are never shown. To end this,
              unpublish the page: turning off the link for signed-in people leaves it open.
            </p>
            @if (address(page); as url) {
              <app-copy-field
                class="mt-2 block"
                i18n-label
                label="Public page address"
                [text]="url"
                testId="public"
              />
            } @else if (s.canManage) {
              <p i18n class="hint mt-2" data-testid="public-url-unreadable">
                This page's address can't be shown: it was saved with a signing key the server no
                longer has. It still opens for people who have it. Unpublish and publish again to
                get one you can copy.
              </p>
            }
            <label class="mt-3 flex items-start gap-2 text-sm text-fg-2">
              <input
                #citations
                type="checkbox"
                class="checkbox mt-0.5"
                [checked]="page.showCitations"
                (change)="setPage(citations, page, { showCitations: citations.checked })"
                [disabled]="!s.canPublish"
                data-testid="public-citations"
              />
              <span i18n>
                Show the sources its live sections read (names, and addresses of web pages, feeds
                and GitHub)
              </span>
            </label>
            <label class="mt-2 flex items-start gap-2 text-sm text-fg-2">
              <input
                #waiting
                type="checkbox"
                class="checkbox mt-0.5"
                [checked]="page.showWaiting"
                (change)="setPage(waiting, page, { showWaiting: waiting.checked })"
                [disabled]="!s.canPublish"
                data-testid="public-waiting"
              />
              <span i18n>Say “Under review” on a live section while a change to it waits</span>
            </label>
            @if (s.canPublish) {
              <button
                i18n
                type="button"
                class="btn btn-danger-subtle btn-sm mt-3"
                (click)="unpublish()"
                data-testid="public-unpublish"
              >
                Unpublish
              </button>
            }
          } @else if (!planHasPublicPages()) {
            <p class="mt-1 text-sm text-fg-2" data-testid="public-not-in-plan">
              <ng-container i18n>This workspace's plan doesn't include public pages.</ng-container
              >&ngsp;
              @if (upgrade(); as href) {
                <a i18n class="link" [href]="href">Upgrade</a>
              }
            </p>
          } @else {
            <p i18n class="mt-1 text-sm text-fg-2" data-testid="public-off">
              Not published. Once published, anyone with the address can read the latest version
              without signing in, so check the title, the text and the mentions for private details
              first. We ask search engines not to index it.
            </p>
            @if (s.pageHidden) {
              <!-- The notice above says why. -->
            } @else if (s.canPublish) {
              <button
                i18n
                type="button"
                class="btn btn-secondary btn-sm mt-2"
                (click)="publish()"
                data-testid="public-publish"
              >
                Publish to the web
              </button>
            } @else {
              <p i18n class="hint">Only Owners and Admins publish.</p>
            }
          }
        </section>
      }
    </app-share-dialog>
  `,
})
export class DocumentSharingComponent {
  private readonly api = inject(SharingApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly confirm = inject(ConfirmService);
  private readonly origin = inject(DOCUMENT).location.origin;
  private readonly dialog = viewChild.required(ShareDialog);

  readonly documentId = input.required<string>();
  readonly documentTitle = input('');
  /** Whether the document is restricted, each time that was read. */
  readonly restricted = output<boolean>();
  readonly closed = output<void>();

  protected readonly publicPages =
    inject(APP_CONFIG).customization.features['publicPages'] !== false;
  protected readonly planHasPublicPages = computed(() =>
    this.workspaces.hasFeature('public_pages')
  );
  protected readonly upgrade = () => this.workspaces.accountUrl('upgrade');

  protected readonly sharing = signal<Sharing | null>(null);
  protected readonly source = computed(
    () =>
      new DocumentShares(
        this.api,
        this.documentId(),
        this.documentTitle() || $localize`Untitled`,
        this.workspaces.current()?.name ?? $localize`this workspace`,
        this.workspaces.current()?.kind === 'Team',
        (sharing) => {
          this.sharing.set(sharing);
          this.restricted.emit(sharing.restricted);
        }
      )
  );

  protected address(page: PublicPage): string | null {
    return page.url && new URL(page.url, this.origin).href;
  }

  protected publish(): void {
    this.dialog().change(
      this.api.publish(this.documentId(), { showCitations: false, showWaiting: false }),
      () => $localize`Published to the web.`
    );
  }

  protected setPage(
    box: HTMLInputElement,
    { showCitations, showWaiting, expiresAt }: PublicPage,
    change: Partial<PublicPageRequest>
  ): void {
    this.dialog().change(
      this.api.publish(this.documentId(), { showCitations, showWaiting, expiresAt, ...change }),
      () => $localize`The public page is changed.`,
      () => (box.checked = !box.checked)
    );
  }

  protected async unpublish(): Promise<void> {
    const sure = await this.confirm.ask({
      title: $localize`Unpublish this page?`,
      message: $localize`The page stops working at once. Publishing again makes a new address.`,
      confirmLabel: $localize`Unpublish`,
    });
    if (sure)
      this.dialog().change(
        this.api.unpublish(this.documentId()),
        () => $localize`The page is no longer published.`
      );
  }
}
