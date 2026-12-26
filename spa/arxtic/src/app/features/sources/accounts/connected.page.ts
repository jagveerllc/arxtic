import { Component, DOCUMENT, inject } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { APP_CONFIG } from '@/core/config';
import { CONNECT_CHANNEL, type ConnectResult } from './connect-flow';
import { connectResultMessage } from './providers';

/**
 * `/connected`: where a provider's sign-in ends (CONTRACTS C33.5). It tells the page that opened the window how it went
 * and closes. A window that can't close itself, because the browser opened the sign-in in the app's own tab, says it here.
 */
@Component({
  selector: 'app-connected-page',
  standalone: true,
  imports: [RouterLink],
  template: `
    <main class="page">
      <div class="mx-auto max-w-md py-16 text-center" data-testid="connected-page">
        <h1 class="page-title">{{ text }}</h1>
        <p i18n class="page-subtitle mt-2">You can close this window and go on where you were.</p>
        <a routerLink="/" class="btn btn-secondary mt-8">{{ back }}</a>
      </div>
    </main>
  `,
})
export class ConnectedPageComponent {
  readonly text: string;
  readonly back = $localize`Back to ${inject(APP_CONFIG).app.name}:appName:`;

  constructor() {
    const params = inject(ActivatedRoute).snapshot.queryParamMap;
    const outcome: ConnectResult = {
      connector: params.get('connector'),
      result: params.get('result'),
      reason: params.get('reason'),
    };
    this.text =
      connectResultMessage(outcome.connector, outcome.result, outcome.reason)?.text ??
      $localize`Nothing was connected.`;
    const channel = new BroadcastChannel(CONNECT_CHANNEL);
    channel.postMessage(outcome);
    channel.close();
    inject(DOCUMENT).defaultView?.close();
  }
}
