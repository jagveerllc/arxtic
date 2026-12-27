import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

/** Under the address of a source: what the asterisks are that the API returns in place of a key in it. */
@Component({
  selector: 'app-saved-key',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (hidden()) {
      <p i18n class="hint" data-testid="saved-key">
        The key in the address is saved and hidden. Leave the *** as it is to keep it, or type a new
        key in its place.
      </p>
    }
  `,
})
export class SavedKeyComponent {
  readonly address = input.required<string>();
  protected readonly hidden = computed(() => this.address().includes('=***'));
}
