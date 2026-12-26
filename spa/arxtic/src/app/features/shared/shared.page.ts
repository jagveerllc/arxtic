import { Component, inject, signal } from '@angular/core';
import { SharedApiService } from '@/core/services/shared-api';
import { ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import type { SharedDocument } from '@/api/sharing';
import { SharedDocumentRowComponent, titleOf } from './shared-document-row';

/**
 * `/shared`, "Shared with me" (CONTRACTS C16.3): documents people shared with the person, directly or by link, in
 * workspaces they aren't a member of. Newest first; each opens in the guest shell (`/shared/d/:id`), and the person
 * can leave one, which removes their own shares on it.
 */
@Component({
  selector: 'app-shared-page',
  standalone: true,
  imports: [ConfirmDialogComponent, SharedDocumentRowComponent],
  template: `
    <div class="page page-narrow">
      <div class="page-header">
        <div>
          <h1 class="page-title" i18n>Shared with me</h1>
          <p class="page-subtitle" i18n>
            Documents people in other workspaces shared with you, or sent you a link to.
          </p>
        </div>
      </div>

      @switch (status()) {
        @case ('loading') {
          <div class="card-flush" aria-busy="true" data-testid="shared-loading">
            @for (i of [1, 2, 3]; track i) {
              <div class="list-row py-3">
                <div class="flex-1">
                  <div class="skeleton mb-2 h-4 w-56"></div>
                  <div class="skeleton h-3 w-72 max-w-full"></div>
                </div>
              </div>
            }
          </div>
        }
        @case ('error') {
          <div class="panel empty-state" data-testid="shared-error">
            <h2 class="empty-title" i18n>Shared documents couldn't be loaded</h2>
            <p class="empty-text" i18n>Check your connection and try again.</p>
            <button type="button" class="btn btn-secondary mt-6" (click)="load()" i18n>
              Try again
            </button>
          </div>
        }
        @default {
          @if (documents().length === 0) {
            <div class="panel empty-state" data-testid="shared-empty">
              <h2 class="empty-title" i18n>Nothing shared with you yet</h2>
              <p class="empty-text" i18n>
                When someone outside your workspaces shares a document with you, or you open its
                link, it shows up here.
              </p>
            </div>
          } @else {
            <div class="card-flush" data-testid="shared-list">
              @for (doc of documents(); track doc.id) {
                <app-shared-document-row [document]="doc">
                  <button
                    type="button"
                    class="btn btn-ghost btn-sm shrink-0"
                    [attr.aria-label]="leaveLabel(doc)"
                    (click)="leaving.set(doc)"
                    data-testid="shared-leave"
                    i18n
                  >
                    Leave
                  </button>
                </app-shared-document-row>
              }
            </div>
          }
        }
      }
    </div>

    @if (leaving(); as doc) {
      <app-confirm-dialog
        [title]="text.leaveTitle"
        [message]="leaveMessage(doc)"
        [confirmLabel]="text.leave"
        [cancelLabel]="text.cancel"
        [busy]="busy()"
        (confirmed)="leave(doc)"
        (cancelled)="leaving.set(null)"
      />
    }
  `,
})
export class SharedPageComponent {
  private readonly api = inject(SharedApiService);

  readonly text = {
    leave: $localize`Leave`,
    leaveTitle: $localize`Leave this document?`,
    cancel: $localize`Cancel`,
  };

  readonly status = signal<'loading' | 'ready' | 'error'>('loading');
  readonly documents = signal<SharedDocument[]>([]);
  readonly leaving = signal<SharedDocument | null>(null);
  readonly busy = signal(false);

  constructor() {
    this.load();
  }

  leaveLabel(doc: SharedDocument): string {
    return $localize`Leave ${titleOf(doc)}:title:`;
  }

  leaveMessage(doc: SharedDocument): string {
    return $localize`You lose access to ${titleOf(doc)}:title: until someone shares it with you again.`;
  }

  load(): void {
    this.status.set('loading');
    this.api.list().subscribe({
      next: (list) => {
        this.documents.set(list);
        this.status.set('ready');
      },
      // Quiet: said in place.
      error: () => this.status.set('error'),
    });
  }

  leave(doc: SharedDocument): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.api.leave(doc.id).subscribe({
      next: () => {
        this.documents.update((list) => list.filter((d) => d.id !== doc.id));
        this.busy.set(false);
        this.leaving.set(null);
      },
      // The error interceptor says why.
      error: () => {
        this.busy.set(false);
        this.leaving.set(null);
      },
    });
  }
}
