import { Component, effect, inject, input, signal, untracked } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { problemCode } from '@jagveerllc/platform/http';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '@jagveerllc/platform/auth';
import { SharedApiService } from '@/core/services/shared-api';

type Phase = 'opening' | 'not-found' | 'limit' | 'busy' | 'error';

/** Where a redemption may send the page: a document route of this app, never another site. */
export function redemptionRoute(url: string | null | undefined): string | null {
  return typeof url === 'string' && /^\/(?:shared\/d|w\/[^/?#\\]+\/d)\/[^/?#\\]+$/.test(url)
    ? url
    : null;
}

/**
 * `/l/:token`: a document's link for signed-in people (CONTRACTS C16.3). Signed out, the main layout's guard sends
 * the person to sign in and back here. Opening it gives a guest a share at the link's level and goes to the document
 * (`/shared/d/:id`; members go to it in their workspace), replacing this page in the history so Back doesn't open the
 * link again. An unknown, turned-off or expired link, or one whose workspace can't take another guest, says so here.
 *
 * `/invited/:document` is the same for an invitation by email (C16.10), which opens only for the address it went to.
 */
@Component({
  selector: 'app-link-page',
  standalone: true,
  imports: [RouterLink],
  template: `
    <div class="page">
      <div
        class="mx-auto max-w-md py-16 text-center"
        data-testid="link-page"
        [attr.data-phase]="phase()"
      >
        @switch (phase()) {
          @case ('opening') {
            <div class="flex flex-col items-center gap-4" role="status">
              <span class="spinner text-accent-fg" aria-hidden="true"></span>
              <p class="text-sm text-fg-2" i18n>Opening the shared document…</p>
            </div>
          }
          @case ('not-found') {
            @if (document()) {
              <h1 class="page-title" i18n>This invitation can't be opened</h1>
              <p class="page-subtitle mt-2" i18n>
                You're signed in as {{ auth.email() }}. An invitation opens only for the address it
                was sent to, until it is withdrawn or 30 days have passed. Sign in with that
                address, or ask whoever sent it for a new one.
              </p>
            } @else {
              <h1 class="page-title" i18n>This link doesn't work</h1>
              <p class="page-subtitle mt-2" i18n>
                It may have been turned off or replaced, it may have expired, or the document is no
                longer available. Ask whoever sent it for a new one.
              </p>
            }
            <a routerLink="/shared" class="btn btn-secondary mt-8" i18n>Shared with me</a>
          }
          @case ('limit') {
            <h1 class="page-title" i18n>This document can't be opened yet</h1>
            <p class="page-subtitle mt-2" i18n>
              Its workspace has as many guests as its plan allows. Ask whoever sent the link to make
              room, or to add you to the workspace.
            </p>
            <a routerLink="/shared" class="btn btn-secondary mt-8" i18n>Shared with me</a>
          }
          @case ('busy') {
            <h1 class="page-title" i18n>Too many links at once</h1>
            <p class="page-subtitle mt-2" i18n>Wait a moment, then try again.</p>
            <button type="button" class="btn btn-secondary mt-8" (click)="open()" i18n>
              Try again
            </button>
          }
          @case ('error') {
            <h1 class="page-title" i18n>The link couldn't be opened</h1>
            <p class="page-subtitle mt-2" i18n>
              Something went wrong on the way. Check your connection and try again.
            </p>
            <button type="button" class="btn btn-secondary mt-8" (click)="open()" i18n>
              Try again
            </button>
          }
        }
      </div>
    </div>
  `,
})
export class LinkPageComponent {
  private readonly api = inject(SharedApiService);
  private readonly router = inject(Router);

  protected readonly auth = inject(AuthService);

  /** The route's parameter: a link's token, or the document of an invitation. */
  readonly token = input<string>();
  readonly document = input<string>();
  readonly phase = signal<Phase>('opening');

  constructor() {
    effect(() => {
      this.token();
      this.document();
      untracked(() => this.open());
    });
  }

  open(): void {
    this.phase.set('opening');
    const document = this.document();
    const opened = document
      ? this.api.acceptInvitation(document)
      : this.api.redeem(this.token() ?? '');
    opened.subscribe({
      next: (redemption) => {
        const route = redemptionRoute(redemption.url);
        if (!route) {
          this.phase.set('error');
          return;
        }
        void this.router.navigateByUrl(route, { replaceUrl: true });
      },
      // Quiet (no toast): said here.
      error: (error: unknown) => {
        const status = error instanceof HttpErrorResponse ? error.status : 0;
        if (status === 404) this.phase.set('not-found');
        else if (problemCode(error) === 'limit-reached') this.phase.set('limit');
        else if (status === 429) this.phase.set('busy');
        else this.phase.set('error');
      },
    });
  }
}
