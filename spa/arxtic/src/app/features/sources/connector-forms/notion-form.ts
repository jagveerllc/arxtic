import { Component, computed, input, linkedSignal, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { AccountLineComponent } from './account-line';
import {
  ConfigFieldsComponent,
  type FieldErrors,
  buildConfig,
  initialValues,
} from './config-fields';
import {
  type ConnectorForm,
  type ConnectorFormValue,
  omit,
  parseConfig,
  text,
} from './connector-form';

type NotionKind = 'page' | 'database';

const MAX_REFERENCE = 2000;
const TRAILING_ID =
  /([0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})$/;
const DASHED_ID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;

/**
 * The page or database ID in a pasted Notion value, as the server reads it (`NotionSettings.ParseId`): 32 hexadecimal
 * characters (with a UUID's dashes, or none), as they are or at the end of a link's last path segment, or a link's
 * `?p=` (a page opened as a peek). Null when there is none.
 */
export function parseNotionId(reference: string): string | null {
  const value = reference.trim();
  if (!value || value.length > MAX_REFERENCE) return null;
  let url: URL | null = null;
  try {
    url = new URL(value);
  } catch {
    // Not a link: an ID, or nothing.
  }
  if (url && (url.protocol === 'https:' || url.protocol === 'http:')) {
    const peek = normalize(url.searchParams.get('p'));
    if (peek) return peek;
    const path = url.pathname.replace(/\/+$/, '');
    const match = TRAILING_ID.exec(path.slice(path.lastIndexOf('/') + 1));
    return match ? normalize(match[1]) : null;
  }
  return normalize(value);
}

function normalize(id: string | null): string | null {
  if (!id) return null;
  const hex = id.replace(/-/g, '');
  if (!/^[0-9a-fA-F]{32}$/.test(hex) || (id.length !== 32 && !DASHED_ID.test(id))) return null;
  const lower = hex.toLowerCase();
  return `${lower.slice(0, 8)}-${lower.slice(8, 12)}-${lower.slice(12, 16)}-${lower.slice(16, 20)}-${lower.slice(20)}`;
}

/**
 * A Notion source (CONTRACTS C37.2): a page's text, or a database's rows with Notion's own filter and sorts, read
 * through the project's Notion account. The page or database is a link or an ID, checked as the server checks it; the
 * settings send `mode` with it.
 */
@Component({
  selector: 'app-notion-form',
  standalone: true,
  imports: [FormsModule, AccountLineComponent, ConfigFieldsComponent],
  template: `
    <div class="space-y-4" data-testid="notion-form">
      <app-account-line
        provider="notion"
        i18n-note
        note="share the page or database with its integration first"
      />
      <fieldset>
        <legend i18n class="label">Read</legend>
        <div class="grid grid-cols-2 gap-2 sm:max-w-sm">
          @for (k of kinds; track k.value) {
            <button
              type="button"
              (click)="kind.set(k.value); error.set(null)"
              class="rounded-lg border px-3 py-2 text-center text-xs font-medium transition-colors"
              [attr.aria-pressed]="kind() === k.value"
              [attr.data-testid]="'notion-kind-' + k.value"
              [class]="
                kind() === k.value
                  ? 'border-accent-line bg-accent-soft text-fg'
                  : 'border-line text-fg-2 hover:border-line-strong hover:text-fg'
              "
            >
              {{ k.label }}
            </button>
          }
        </div>
      </fieldset>
      <div>
        <label class="label" [for]="idp() + 'source-notion-ref'">{{
          kind() === 'page' ? text.page : text.database
        }}</label>
        <input
          [id]="idp() + 'source-notion-ref'"
          type="text"
          class="input"
          [maxlength]="maxReference"
          placeholder="https://www.notion.so/…"
          autocomplete="off"
          [ngModel]="reference()"
          (ngModelChange)="reference.set($event); error.set(null)"
          [attr.aria-invalid]="error() ? true : null"
          [attr.aria-describedby]="idp() + 'source-notion-ref-help'"
          data-testid="notion-ref"
        />
        <p class="hint" [id]="idp() + 'source-notion-ref-help'">
          @if (kind() === 'page') {
            <ng-container i18n
              >The page's link (Share, then Copy link) or its ID. Its text and its sub-pages' titles
              are read.</ng-container
            >
          } @else {
            <ng-container i18n
              >The database's link or its ID. Each row is an item, the most recently edited
              first.</ng-container
            >
          }
        </p>
        @if (error(); as error) {
          <p class="field-error" data-testid="notion-ref-error">{{ error }}</p>
        }
      </div>
      @if (kind() === 'database') {
        <app-config-fields
          [fields]="databaseFields()"
          [idPrefix]="idp() + 'source-notion'"
          [(values)]="values"
          [errors]="errors()"
        />
      }
    </div>
  `,
})
export class NotionFormComponent implements ConnectorForm {
  /** Words the template chooses between. */
  readonly text = {
    page: $localize`Page`,
    database: $localize`Database`,
  };
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  readonly kinds: { value: NotionKind; label: string }[] = [
    { value: 'page', label: $localize`A page` },
    { value: 'database', label: $localize`A database` },
  ];
  readonly maxReference = MAX_REFERENCE;

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));
  /** The catalog's database settings (filter, sorts, most rows), without the fields this form asks for itself. */
  readonly databaseFields = computed(() =>
    this.descriptor()
      .fields.filter((f) => !['mode', 'page', 'database'].includes(f.key))
      .map((f) => ({ ...f, showWhen: null }))
  );

  readonly kind = linkedSignal<NotionKind>(() =>
    text(this.stored(), 'database') ? 'database' : 'page'
  );
  readonly reference = linkedSignal(
    () => text(this.stored(), 'page') || text(this.stored(), 'database')
  );
  readonly values = linkedSignal(() => initialValues(this.databaseFields(), this.stored()));
  readonly error = signal<string | null>(null);
  readonly errors = signal<FieldErrors>({});

  value(): ConnectorFormValue {
    const kind = this.kind();
    const reference = this.reference().trim();
    if (!reference) this.error.set($localize`Enter its link or ID from Notion.`);
    else if (!parseNotionId(reference))
      this.error.set($localize`Enter its Notion link, or its ID (32 letters and digits).`);
    else this.error.set(null);

    const base = omit(
      this.stored(),
      'mode',
      'page',
      'database',
      ...this.databaseFields().map((f) => f.key)
    );
    let extra: Record<string, unknown> = {};
    this.errors.set({});
    if (kind === 'database') {
      const result = buildConfig(this.databaseFields(), this.values());
      if (!result.ok) this.errors.set(result.errors);
      else extra = result.config;
    }
    const error = this.error() ?? Object.values(this.errors())[0];
    if (error) return { kind: 'invalid', error };
    return {
      kind: 'config',
      config: JSON.stringify({ ...base, mode: kind, [kind]: reference, ...extra }),
    };
  }
}
