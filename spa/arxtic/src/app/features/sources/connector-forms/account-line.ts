import { Component, computed, inject, input } from '@angular/core';
import type { CredentialProvider } from '@/api/sources';
import { ProjectCredentialsStore } from '../accounts/credentials.store';

/**
 * Which of the project's accounts a source reads through, at the top of its form: "Reads through Jira
 * (acme.atlassian.net)", with a warning when it needs reconnecting.
 */
@Component({
  selector: 'app-account-line',
  standalone: true,
  host: { class: 'block' },
  template: `
    @if (credential(); as credential) {
      @if (credential.status === 'Active') {
        <p class="text-xs text-fg-3" data-testid="account-line">
          <ng-container i18n
            >Reads through
            <span class="font-medium text-fg-2">{{ credential.label }}</span></ng-container
          >
          @if (credential.account && !credential.label.includes(credential.account)) {
            ({{ credential.account }})
          }
          @if (note()) {
            · {{ note() }}
          }
        </p>
      } @else {
        <p i18n class="notice notice-warning" data-testid="account-line">
          {{ credential.label }} needs reconnecting under Connected accounts; until then this
          source's checks fail.
        </p>
      }
    }
  `,
})
export class AccountLineComponent {
  private readonly store = inject(ProjectCredentialsStore);

  readonly provider = input.required<CredentialProvider>();
  /** A word on what the account must reach ("it must be able to open the file"). */
  readonly note = input<string | null>(null);

  readonly credential = computed(() => this.store.credential(this.provider()));
}
