import { DOCUMENT, Injectable, inject, signal } from '@angular/core';
import { Subject } from 'rxjs';
import { ToastService } from '@jagveerllc/platform/ui';
import { SourcesApiService } from '@/core/services/sources-api';
import type { CredentialProvider } from '@/api/sources';
import { isWebUrl } from '../connector-forms/connector-form';
import { ProjectCredentialsStore } from './credentials.store';
import { connectResultMessage } from './providers';

/** What `/connected` tells the page that opened it: how the provider's sign-in went, as its address says it. */
export interface ConnectResult {
  connector: string | null;
  result: string | null;
  reason: string | null;
}

export const CONNECT_CHANNEL = 'arxtic.connect';

/**
 * Connects an account through the browser (CONTRACTS C33.5, C35.2): the provider's sign-in, GitHub's App installation
 * or Google's file picker, in a window of its own, so the form that started it keeps what was typed. The window comes
 * back to `/connected`, which says here how it went and closes.
 */
@Injectable({ providedIn: 'root' })
export class ConnectFlow {
  private readonly api = inject(SourcesApiService);
  private readonly credentials = inject(ProjectCredentialsStore);
  private readonly toast = inject(ToastService);
  private readonly window = inject(DOCUMENT).defaultView!;

  /** The provider whose window is opening (if the request fails, the interceptor says why). */
  readonly starting = signal<CredentialProvider | null>(null);
  /** A provider that was just connected. The project's accounts are being loaded again by then. */
  readonly connected = new Subject<CredentialProvider>();

  private channel: BroadcastChannel | null = null;

  start(provider: CredentialProvider, projectId: string): void {
    if (this.starting()) return;
    this.starting.set(provider);
    // Opened at the click, as browsers want it, and sent on once the address is known.
    const popup = this.open();
    this.api.authorizeUrl(provider, projectId).subscribe({
      next: ({ authorizeUrl }) => {
        this.starting.set(null);
        // Only ever a web address: never a script URL, whatever the response holds.
        if (!isWebUrl(authorizeUrl)) {
          popup?.close();
          return;
        }
        this.listen(provider, projectId);
        this.go(authorizeUrl, popup);
      },
      error: () => {
        this.starting.set(null);
        popup?.close();
      },
    });
  }

  /** A window that can't reach back into this page. Null when the browser blocked it. */
  private open(): Window | null {
    const popup = this.window.open('', 'arxtic-connect', 'popup,width=720,height=800');
    if (popup) {
      try {
        popup.opener = null;
        popup.focus();
      } catch {
        // Still at a provider's page from an earlier try, which already can't.
      }
    }
    return popup;
  }

  /** Sends the window there, or this page when there is none. Separate, so tests can stay. */
  go(url: string, popup: Window | null): void {
    (popup ?? this.window).location.href = url;
  }

  private listen(provider: CredentialProvider, projectId: string): void {
    this.channel?.close();
    this.channel = new BroadcastChannel(CONNECT_CHANNEL);
    this.channel.onmessage = ({ data }: MessageEvent<ConnectResult>) => {
      const message = connectResultMessage(data.connector, data.result, data.reason);
      // Every open tab hears it: this one only waits for the provider it asked for.
      if (!message || data.connector !== provider) return;
      this.channel?.close();
      this.channel = null;
      this.toast[message.level](message.text);
      if (data.result !== 'connected') return;
      this.credentials.load(projectId, { force: true });
      this.connected.next(provider);
    };
  }
}
