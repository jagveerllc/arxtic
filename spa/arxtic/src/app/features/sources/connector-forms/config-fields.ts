import { Component, computed, input, linkedSignal, model } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import type { ConfigField } from '@/api/sources';
import { OPTION_LABELS } from '../accounts/providers';
import { isWebUrl } from './connector-form';
import { inSentence } from '@/shared/utils/words';

/** What a field holds while it's edited: text for every kind but Boolean. */
export type FieldValues = Record<string, string | boolean | undefined>;

/** Each field's message, by key, after a failed `buildConfig`. */
export type FieldErrors = Record<string, string>;

/**
 * A list of connector settings (CONTRACTS C31.2's `ConfigField`s) as labelled inputs: the generic connector form, and
 * account settings such as Jira's site. Values stay as typed; `buildConfig` checks and converts them. For a
 * StringList, `max` caps the number of entries and `maxLength` each entry.
 */
@Component({
  selector: 'app-config-fields',
  standalone: true,
  imports: [FormsModule, NgTemplateOutlet],
  host: { class: 'block' },
  template: `
    <div class="space-y-4">
      @for (field of shown(); track field.key) {
        @let id = idPrefix() + '-' + field.key;
        @let error = shownError(field.key);
        <div [attr.data-testid]="'field-' + field.key">
          @if (field.kind === 'Boolean') {
            <label class="flex items-start gap-2.5 text-sm text-fg-2" [for]="id">
              <input
                [id]="id"
                type="checkbox"
                class="checkbox mt-0.5"
                [ngModel]="values()[field.key] === true"
                (ngModelChange)="set(field.key, $event)"
                [attr.aria-describedby]="describedBy(field, id)"
              />
              <span class="font-medium text-fg">{{ field.label }}</span>
            </label>
          } @else {
            <label class="label" [for]="id">
              {{ field.label }}
              @if (!field.required) {
                <span i18n class="font-normal normal-case text-fg-3">(optional)</span>
              }
            </label>
            @switch (field.kind) {
              @case ('Select') {
                <select
                  [id]="id"
                  class="select"
                  [ngModel]="values()[field.key] ?? ''"
                  (ngModelChange)="set(field.key, $event)"
                  [attr.aria-invalid]="error ? true : null"
                  [attr.aria-describedby]="describedBy(field, id)"
                >
                  @if (!field.required) {
                    <option value="">{{ field.placeholder || none }}</option>
                  }
                  @for (option of field.options ?? []; track option) {
                    <option [value]="option">{{ optionLabel(option) }}</option>
                  }
                </select>
              }
              @case ('Textarea') {
                <ng-container
                  *ngTemplateOutlet="area; context: { field, id, error, mono: false }"
                />
              }
              @case ('StringList') {
                <ng-container
                  *ngTemplateOutlet="area; context: { field, id, error, mono: false }"
                />
              }
              @case ('Json') {
                <ng-container *ngTemplateOutlet="area; context: { field, id, error, mono: true }" />
              }
              @default {
                <input
                  [id]="id"
                  class="input"
                  [type]="
                    field.kind === 'Url' ? 'url' : field.kind === 'Number' ? 'number' : 'text'
                  "
                  [attr.inputmode]="field.kind === 'Number' ? 'numeric' : null"
                  [attr.min]="field.min ?? null"
                  [attr.max]="field.max ?? null"
                  [attr.maxlength]="field.maxLength ?? null"
                  [placeholder]="field.placeholder ?? ''"
                  [ngModel]="values()[field.key] ?? ''"
                  (ngModelChange)="set(field.key, $event)"
                  [attr.aria-invalid]="error ? true : null"
                  [attr.aria-describedby]="describedBy(field, id)"
                  autocomplete="off"
                />
              }
            }
          }
          @if (field.help || field.kind === 'StringList') {
            <p class="hint" [id]="id + '-help'">
              {{ field.help }}
              @if (field.kind === 'StringList') {
                &ngsp;<ng-container i18n>One per line.</ng-container>
              }
            </p>
          }
          @if (error) {
            <p
              class="field-error"
              [id]="id + '-error'"
              [attr.data-testid]="'field-error-' + field.key"
            >
              {{ error }}
            </p>
          }
        </div>
      }
    </div>

    <ng-template #area let-field="field" let-id="id" let-error="error" let-mono="mono">
      <textarea
        [id]="id"
        class="textarea min-h-24"
        [class.font-mono]="mono"
        [class.text-sm]="mono"
        [attr.maxlength]="field.kind === 'Textarea' ? (field.maxLength ?? null) : null"
        [placeholder]="field.placeholder ?? ''"
        [ngModel]="values()[field.key] ?? ''"
        (ngModelChange)="set(field.key, $event)"
        [attr.aria-invalid]="error ? true : null"
        [attr.aria-describedby]="describedBy(field, id)"
      ></textarea>
    </ng-template>
  `,
})
export class ConfigFieldsComponent {
  readonly none = $localize`None`;
  readonly fields = input.required<readonly ConfigField[]>();
  /** Makes the inputs' IDs unique on the page. */
  readonly idPrefix = input.required<string>();
  readonly values = model.required<FieldValues>();
  readonly errors = input<FieldErrors>({});

  readonly shown = computed(() => visibleFields(this.fields(), this.values()));
  /** Fields changed since the errors came: their messages are out of date, so they're hidden until the next check. */
  private readonly edited = linkedSignal<FieldErrors, ReadonlySet<string>>({
    source: this.errors,
    computation: () => new Set(),
  });

  set(key: string, value: string | boolean): void {
    this.values.update((values) => ({ ...values, [key]: value }));
    if (this.errors()[key] && !this.edited().has(key)) {
      this.edited.update((keys) => new Set([...keys, key]));
    }
  }

  shownError(key: string): string | undefined {
    return this.edited().has(key) ? undefined : this.errors()[key];
  }

  optionLabel(option: string): string {
    return OPTION_LABELS[option] ?? option;
  }

  describedBy(field: ConfigField, id: string): string | null {
    const ids = [
      field.help || field.kind === 'StringList' ? `${id}-help` : null,
      this.shownError(field.key) ? `${id}-error` : null,
    ].filter(Boolean);
    return ids.length ? ids.join(' ') : null;
  }
}

/** `"mode=database"`: whether the field shows for these values. A field with no rule always shows. */
export function fieldShown(field: ConfigField, values: FieldValues): boolean {
  if (!field.showWhen) {
    return true;
  }
  const at = field.showWhen.indexOf('=');
  if (at <= 0) {
    return true;
  }
  const key = field.showWhen.slice(0, at).trim();
  const expected = field.showWhen.slice(at + 1).trim();
  return String(values[key] ?? '') === expected;
}

export function visibleFields(fields: readonly ConfigField[], values: FieldValues): ConfigField[] {
  return fields.filter((field) => fieldShown(field, values));
}

/**
 * The fields' values from stored settings, as the inputs hold them. A required Select with nothing stored starts on
 * its first option, so the fields that depend on it show.
 */
export function initialValues(
  fields: readonly ConfigField[],
  config: Record<string, unknown>
): FieldValues {
  const values: FieldValues = {};
  for (const field of fields) {
    const stored = config[field.key];
    if (field.kind === 'Boolean') {
      values[field.key] = stored === true;
    } else if (stored === undefined || stored === null) {
      values[field.key] =
        field.kind === 'Select' && field.required ? (field.options?.[0] ?? '') : '';
    } else if (field.kind === 'StringList' && Array.isArray(stored)) {
      values[field.key] = stored.map(String).join('\n');
    } else if (field.kind === 'Json' || typeof stored === 'object') {
      values[field.key] = JSON.stringify(stored, null, 2);
    } else {
      values[field.key] = String(stored);
    }
  }
  return values;
}

export type BuildResult =
  { ok: true; config: Record<string, unknown> } | { ok: false; errors: FieldErrors };

/**
 * Checks the shown fields and converts them: numbers, booleans, lists (one per line) and JSON. An empty optional
 * field is left out. Hidden fields are left out too, and so is every key of `base` that a field owns; other keys of
 * `base` (settings this form doesn't edit) are kept.
 */
export function buildConfig(
  fields: readonly ConfigField[],
  values: FieldValues,
  base: Record<string, unknown> = {}
): BuildResult {
  const config: Record<string, unknown> = { ...base };
  for (const field of fields) {
    delete config[field.key];
  }
  const errors: FieldErrors = {};
  for (const field of visibleFields(fields, values)) {
    const result = convert(field, values[field.key]);
    if (result.error) {
      errors[field.key] = result.error;
    } else if (result.value !== undefined) {
      config[field.key] = result.value;
    }
  }
  return Object.keys(errors).length ? { ok: false, errors } : { ok: true, config };
}

function convert(
  field: ConfigField,
  raw: string | boolean | undefined
): { value?: unknown; error?: string } {
  if (field.kind === 'Boolean') {
    return { value: raw === true };
  }
  const value = typeof raw === 'string' ? raw.trim() : '';
  if (!value) {
    if (field.required) {
      return {
        error:
          field.kind === 'Select'
            ? $localize`Choose ${inSentence(field.label)}:field:.`
            : $localize`Enter ${inSentence(field.label)}:field:.`,
      };
    }
    return {};
  }
  const tooLong = (text: string) => field.maxLength != null && text.length > field.maxLength;
  switch (field.kind) {
    case 'Number': {
      const number = Number(value);
      if (!Number.isFinite(number)) {
        return { error: $localize`${field.label}:label: must be a number.` };
      }
      if ((field.min != null && number < field.min) || (field.max != null && number > field.max)) {
        return { error: rangeMessage(field) };
      }
      return { value: number };
    }
    case 'Url':
      if (!isWebUrl(value)) {
        return {
          error: $localize`Enter ${inSentence(field.label)}:field: as an address starting with https:// or http://.`,
        };
      }
      return tooLong(value) ? { error: lengthMessage(field) } : { value };
    case 'Select':
      return field.options?.length && !field.options.includes(value)
        ? { error: $localize`Choose ${inSentence(field.label)}:field:.` }
        : { value };
    case 'StringList': {
      const items = value
        .split('\n')
        .map((item) => item.trim())
        .filter(Boolean);
      if (items.some(tooLong)) {
        return {
          error: $localize`Each entry is at most ${field.maxLength}:maxLength: characters.`,
        };
      }
      if (field.max != null && items.length > field.max) {
        return { error: $localize`${field.label}:label: holds at most ${field.max}:max: entries.` };
      }
      return { value: items };
    }
    case 'Json':
      try {
        return { value: JSON.parse(value) as unknown };
      } catch {
        return { error: $localize`${field.label}:label: isn't valid JSON.` };
      }
    default:
      return tooLong(value) ? { error: lengthMessage(field) } : { value };
  }
}

function rangeMessage(field: ConfigField): string {
  if (field.min != null && field.max != null)
    return $localize`${field.label}:label: is from ${field.min}:min: to ${field.max}:max:.`;
  if (field.min != null) return $localize`${field.label}:label: is at least ${field.min}:min:.`;
  return $localize`${field.label}:label: is at most ${field.max}:max:.`;
}

function lengthMessage(field: ConfigField): string {
  return $localize`${field.label}:label: is at most ${field.maxLength}:maxLength: characters.`;
}
