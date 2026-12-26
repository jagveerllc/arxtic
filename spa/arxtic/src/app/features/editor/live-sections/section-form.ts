import {
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  linkedSignal,
  model,
  signal,
  untracked,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { Fragment } from '@tiptap/pm/model';
import { finalize, switchMap, take, takeWhile, timer } from 'rxjs';
import { formatNumber } from '@jagveerllc/platform/i18n';
import { Dialog } from '@jagveerllc/platform/ui';
import { APP_CONFIG } from '@/core/config';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { AddSourceFormComponent } from '@/features/projects/add-source-form';
import { connectorLabel, defaultInterval } from '@/features/sources/source-display';
import {
  MAX_INSTRUCTION_LENGTH,
  MAX_SECTION_INPUTS,
  MAX_SECTION_TITLE_LENGTH,
  type AddPosition,
  type ChangesMode,
  type CreateSectionRequest,
  type LiveSection,
  type RhythmKind,
  type SectionInput,
  type SectionInputRequest,
  type SectionMode,
  type UpdateSectionRequest,
  type Weekday,
} from '@/api/sections';
import type { Source } from '@/api/types';
import {
  CHANGES_LABELS,
  MODE_HINTS,
  MODE_LABELS,
  RHYTHM_LABELS,
  localTimeZone,
} from './section-state';
import { RhythmFieldsComponent } from './rhythm-fields';
import { SourcesApiService } from '@/core/services/sources-api';
import { modelLabel } from '@jagveerllc/platform/shell';

/** What the form edits: a section's settings, with its inputs as the API takes them. */
export interface SectionFormValue {
  title: string;
  instruction: string;
  mode: SectionMode;
  changes: ChangesMode;
  rhythmKind: RhythmKind;
  time: string;
  weekday: Weekday;
  timezone: string;
  addPosition: AddPosition;
  /**
   * Sources and upstream sections, by ID (`source:<id>`, `section:<id>`), enabled ones only. When two sources disagree,
   * the first counts.
   */
  inputs: string[];
  /** The AI model chosen for the section (C51); empty: the server's default. */
  model: string;
}

/** A section the form offers as an input (another section of the document). */
export interface UpstreamOption {
  id: string;
  title: string;
}

const DEFAULT_TIME = '09:00';

/** A new section's settings: Keep current (Watch without AI), Ask first, on change, in the reader's time zone. */
export function newFormValue(title: string, aiAvailable: boolean): SectionFormValue {
  return {
    title,
    instruction: '',
    mode: aiAvailable ? 'KeepCurrent' : 'Watch',
    changes: 'AskFirst',
    rhythmKind: 'OnChange',
    time: DEFAULT_TIME,
    weekday: 'Monday',
    timezone: localTimeZone(),
    addPosition: 'Top',
    inputs: [],
    model: '',
  };
}

export function inputKey(input: Pick<SectionInput, 'kind' | 'sourceId' | 'sectionId'>): string {
  return input.kind === 'Source' ? `source:${input.sourceId}` : `section:${input.sectionId}`;
}

function inputRequest(key: string): SectionInputRequest {
  const [kind, id] = key.split(':', 2);
  return kind === 'source' ? { kind: 'Source', sourceId: id } : { kind: 'Section', sectionId: id };
}

/** A section's settings as the form shows them. Disabled inputs aren't offered again. */
export function formValueOf(section: LiveSection): SectionFormValue {
  return {
    title: section.title,
    instruction: section.instruction ?? '',
    mode: section.mode,
    changes: section.changes,
    rhythmKind: section.rhythm.kind,
    time: section.rhythm.time || DEFAULT_TIME,
    weekday: section.rhythm.weekday || 'Monday',
    timezone: section.rhythm.timezone || 'UTC',
    addPosition: section.addPosition,
    inputs: section.inputs.filter((i) => i.enabled).map(inputKey),
    model: section.model ?? '',
  };
}

function rhythmOf(value: SectionFormValue): NonNullable<CreateSectionRequest['rhythm']> {
  return value.rhythmKind === 'OnChange'
    ? { kind: 'OnChange', timezone: value.timezone }
    : {
        kind: value.rhythmKind,
        time: value.time,
        weekday: value.rhythmKind === 'Weekly' ? value.weekday : null,
        timezone: value.timezone,
      };
}

/**
 * Without AI an Add new items section writes its entries in the built-in format, which only happens without an
 * instruction: with one, every run would need the model and the section would never run (C14).
 */
function keepsInstruction(value: SectionFormValue, aiAvailable: boolean): boolean {
  return aiAvailable || value.mode !== 'AddItems';
}

/** `POST documents/{id}/sections` without its placement. */
export function createRequestOf(
  value: SectionFormValue,
  aiAvailable: boolean
): Omit<CreateSectionRequest, 'placement'> {
  const title = value.title.trim();
  const instruction = value.instruction.trim();
  return {
    ...(title ? { title } : {}),
    ...(instruction && keepsInstruction(value, aiAvailable) ? { instruction } : {}),
    mode: value.mode,
    changes: value.changes,
    rhythm: rhythmOf(value),
    addPosition: value.addPosition,
    inputs: value.inputs.map(inputRequest),
    ...(value.model ? { model: value.model } : {}),
  };
}

type FieldGroup =
  'title' | 'instruction' | 'mode' | 'changes' | 'addPosition' | 'rhythm' | 'inputs' | 'model';

/** The form's fields as the request sends them; the rhythm's parts go together. */
const GROUPS: Record<FieldGroup, (keyof SectionFormValue)[]> = {
  title: ['title'],
  instruction: ['instruction'],
  mode: ['mode'],
  changes: ['changes'],
  addPosition: ['addPosition'],
  rhythm: ['rhythmKind', 'time', 'weekday', 'timezone'],
  inputs: ['inputs'],
  model: ['model'],
};

function sameField(key: keyof SectionFormValue, a: SectionFormValue, b: SectionFormValue): boolean {
  const x = a[key];
  const y = b[key];
  if (Array.isArray(x) && Array.isArray(y))
    return x.length === y.length && x.every((v, i) => v === y[i]);
  if (typeof x === 'string' && typeof y === 'string' && (key === 'title' || key === 'instruction'))
    return x.trim() === y.trim();
  return x === y;
}

function groupChanged(group: FieldGroup, base: SectionFormValue, value: SectionFormValue): boolean {
  return GROUPS[group].some((key) => !sameField(key, base, value));
}

/**
 * The form after a poll brought new settings (someone else changed them): fields this reader hasn't touched take
 * the new values; touched ones keep the reader's. Returns the new snapshot and value.
 */
export function rebase(
  base: SectionFormValue,
  value: SectionFormValue,
  section: LiveSection
): { base: SectionFormValue; value: SectionFormValue } {
  const next = formValueOf(section);
  const merged = { ...value } as Record<keyof SectionFormValue, unknown>;
  for (const group of Object.keys(GROUPS) as FieldGroup[]) {
    if (!groupChanged(group, base, value)) for (const key of GROUPS[group]) merged[key] = next[key];
  }
  return { base: next, value: merged as unknown as SectionFormValue };
}

/**
 * `PUT sections/{sid}` with only the fields this reader changed since `base` (the settings when the popover opened,
 * moved along by {@link rebase}), so a save never sends back another member's values, and a changed instruction,
 * input or mode is a settings change that runs the section once (C11, `SettingsChange`). Without AI, an Add new
 * items section's instruction is never sent. `current` gives the disabled inputs, which stay as they are. Null when
 * nothing changed.
 */
export function updateRequestOf(
  base: SectionFormValue,
  value: SectionFormValue,
  current: LiveSection,
  aiAvailable = true
): UpdateSectionRequest | null {
  const request: UpdateSectionRequest = {};
  const changed = (group: FieldGroup) => groupChanged(group, base, value);
  const title = value.title.trim();
  if (changed('title') && title) request.title = title;
  if (changed('instruction') && keepsInstruction(value, aiAvailable))
    request.instruction = value.instruction.trim();
  if (changed('mode')) request.mode = value.mode;
  // Without AI, a section switched to Add new items must lose its instruction to run (the built-in format).
  if (changed('mode') && !keepsInstruction(value, aiAvailable) && current.instruction.trim())
    request.instruction = '';
  if (changed('changes')) request.changes = value.changes;
  if (changed('addPosition')) request.addPosition = value.addPosition;
  if (changed('rhythm')) request.rhythm = rhythmOf(value);
  // An empty string goes back to the server's default; the next run uses it.
  if (changed('model')) request.model = value.model;
  if (changed('inputs')) {
    // `inputs` replaces the whole list: disabled ones are sent back as they are now.
    const disabled = current.inputs.filter(
      (i) => !i.enabled && !value.inputs.includes(inputKey(i))
    );
    request.inputs = [
      ...value.inputs.map(inputRequest),
      ...disabled.map((i) => ({ ...inputRequest(inputKey(i)), enabled: false })),
    ];
  }
  return Object.keys(request).length ? request : null;
}

/** What's wrong with the settings, or null. */
export function formProblem(value: SectionFormValue): string | null {
  if (value.title.length > MAX_SECTION_TITLE_LENGTH)
    return $localize`The title can be at most ${MAX_SECTION_TITLE_LENGTH}:max: characters.`;
  if (value.instruction.length > MAX_INSTRUCTION_LENGTH) {
    return $localize`The instruction can be at most ${formatNumber(MAX_INSTRUCTION_LENGTH)}:count: characters.`;
  }
  if (value.inputs.length > MAX_SECTION_INPUTS)
    return $localize`A section reads at most ${MAX_SECTION_INPUTS}:max: sources and sections.`;
  if (value.rhythmKind !== 'OnChange' && !/^([01]\d|2[0-3]):[0-5]\d$/.test(value.time))
    return $localize`Choose a time of day.`;
  return null;
}

function isWebUrl(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === 'https:' || url.protocol === 'http:';
  } catch {
    return false;
  }
}

/** A new web page source's name: its host and path (no scheme, credentials or query), cut to fit. */
export function pageName(address: string): string {
  const url = new URL(address);
  const path = url.pathname === '/' ? '' : url.pathname.replace(/\/$/, '');
  const name = `${url.host}${path}`;
  return name.length <= 200 ? name : `${name.slice(0, 199)}…`;
}

/** How often, and how many times, a new source is asked for while the worker reads it. */
const READ_POLL_MS = 1500;
const READ_POLLS = 20;

let nextId = 0;

/**
 * A live section's settings: its inputs first (the project's sources, with a quick way to add a web page and the full
 * add-source form, plus other sections of the document), then the instruction and title. Mode, changes, rhythm with
 * its time zone, and where new items go are folded for a new section. Both "Keep this current" and the settings
 * popover use it.
 */
@Component({
  selector: 'app-section-form',
  standalone: true,
  imports: [AddSourceFormComponent, Dialog, RhythmFieldsComponent],
  template: `
    <div class="live-form">
      @if (scope() === null) {
        <p i18n class="field-error" role="alert">
          This section is no longer available. Close the form and select the text again.
        </p>
      } @else if (preview().length && (!sectionId() || needsApproval())) {
        <div class="field">
          <h3 i18n class="label">Entire section</h3>
          <div
            class="live-scope"
            tabindex="0"
            role="region"
            i18n-aria-label
            aria-label="Entire section"
            data-testid="section-preview"
          >
            @for (text of preview(); track $index) {
              <p>{{ text }}</p>
            }
          </div>
        </div>
      }
      <fieldset class="field">
        <legend i18n class="label">Sources</legend>
        @if (sourcesState() === 'loading') {
          <div class="space-y-2 py-1" aria-hidden="true">
            <div class="skeleton h-4 w-40"></div>
            <div class="skeleton h-4 w-32"></div>
          </div>
        } @else {
          <ul class="live-inputs" data-testid="section-sources">
            @for (option of sourceOptions(); track option.key) {
              <li>
                <label class="live-input">
                  <input
                    type="checkbox"
                    class="checkbox"
                    [checked]="value().inputs.includes(option.key)"
                    (change)="toggleInput(option.key, $any($event.target).checked)"
                    [attr.data-testid]="'section-input-' + option.key"
                  />
                  <span class="min-w-0 flex-1 truncate">{{ option.name }}</span>
                  @if (option.detail) {
                    <span class="live-input-detail">{{ option.detail }}</span>
                  }
                </label>
              </li>
            } @empty {
              <li i18n class="hint" data-testid="section-no-sources">
                This project has no sources yet. Paste a page address below, or add another kind of
                source.
              </li>
            }
          </ul>
          @if (sourcesState() === 'error') {
            <p i18n class="field-error" data-testid="section-sources-error">
              The project's sources couldn't be loaded.
            </p>
          }
        }
        @if (chosenSources().length > 1) {
          <div class="field pb-2">
            <label i18n class="label" [for]="id + '-first'"
              >When they disagree, this one counts</label
            >
            <select
              [id]="id + '-first'"
              class="select"
              (change)="putFirst($any($event.target).value)"
              data-testid="section-first-source"
            >
              @for (option of chosenSources(); track option.key; let first = $first) {
                <option [value]="option.key" [selected]="first">{{ option.name }}</option>
              }
            </select>
            <p i18n class="hint">
              A change they disagree on waits for someone to review it, with what each one says.
            </p>
          </div>
        }
        @if (addedSource(); as added) {
          <div class="hint wrap-anywhere" role="status" data-testid="section-source-added">
            @if (added.lastError) {
              <p i18n class="text-danger-fg">Added {{ added.name }}, but {{ added.lastError }}</p>
            } @else if (added.preview) {
              <p i18n class="text-success-fg">Added {{ added.name }}. It starts with:</p>
              <blockquote class="live-source-preview">{{ added.preview }}</blockquote>
            } @else {
              <p class="text-success-fg">
                <ng-container i18n>Added {{ added.name }}.</ng-container>
                @if (reading()) {
                  &ngsp;<ng-container i18n>Reading it…</ng-container>
                }
              </p>
            }
          </div>
        }
        <div class="live-quick-source">
          <label i18n class="sr-only" [for]="id + '-url'">Page address</label>
          <input
            [id]="id + '-url'"
            type="url"
            class="input"
            i18n-placeholder
            placeholder="Paste a page address: https://example.com/pricing"
            [value]="url()"
            (input)="url.set($any($event.target).value)"
            (keydown.enter)="$event.preventDefault(); addPage()"
            data-testid="section-url"
          />
          <button
            type="button"
            class="btn btn-secondary"
            [disabled]="adding() || !url().trim()"
            (click)="addPage()"
            data-testid="section-add-url"
          >
            @if (adding()) {
              <span class="spinner spinner-sm" aria-hidden="true"></span>
            }
            <ng-container i18n>Add</ng-container>
          </button>
        </div>
        @if (urlError(); as error) {
          <p class="field-error" data-testid="section-url-error">{{ error }}</p>
        }
        <button
          i18n
          type="button"
          class="link mt-1 text-[13px]"
          (click)="addingSource.set(true)"
          data-testid="section-more-sources"
        >
          Add another kind of source…
        </button>
      </fieldset>

      @if (upstreamOptions().length > 0) {
        <fieldset class="field">
          <legend i18n class="label">Other sections</legend>
          <p i18n class="hint -mt-1 mb-1.5">This section updates when what they say changes.</p>
          <ul class="live-inputs" data-testid="section-upstream">
            @for (option of upstreamOptions(); track option.key) {
              <li>
                <label class="live-input">
                  <input
                    type="checkbox"
                    class="checkbox"
                    [checked]="value().inputs.includes(option.key)"
                    (change)="toggleInput(option.key, $any($event.target).checked)"
                    [attr.data-testid]="'section-input-' + option.key"
                  />
                  <span class="min-w-0 flex-1 truncate">{{ option.name }}</span>
                </label>
              </li>
            }
          </ul>
        </fieldset>
      }

      <div class="field">
        <label class="label" [for]="id + '-instruction'">
          <ng-container i18n>Instruction</ng-container>&ngsp;
          @if (value().mode !== 'KeepCurrent') {
            <span i18n class="font-normal normal-case text-fg-3">(optional)</span>
          }
        </label>
        <textarea
          [id]="id + '-instruction'"
          class="textarea min-h-20"
          rows="3"
          [value]="value().instruction"
          (input)="patch({ instruction: $any($event.target).value })"
          [attr.maxlength]="maxInstruction"
          [disabled]="value().mode === 'AddItems' && !ai()"
          [placeholder]="instructionPlaceholder()"
          data-testid="section-instruction"
        ></textarea>
        <p class="hint">{{ instructionHint() }}</p>
      </div>

      <div class="field">
        <label i18n class="label" [for]="id + '-title'">Title</label>
        <input
          [id]="id + '-title'"
          type="text"
          class="input"
          [value]="value().title"
          (input)="patch({ title: $any($event.target).value })"
          [attr.maxlength]="maxTitle"
          i18n-placeholder
          placeholder="Live section"
          data-testid="section-title"
        />
      </div>

      <details class="live-more" [open]="!!sectionId() || !ai()">
        <summary i18n data-testid="section-more-options">
          More options
          <span class="live-more-now">{{ optionsNow() }}</span>
        </summary>
        <div class="live-form">
          <fieldset class="field">
            <legend i18n class="label">Mode</legend>
            <div class="live-choices" role="radiogroup" i18n-aria-label aria-label="Mode">
              @for (mode of modes; track mode) {
                <button
                  type="button"
                  role="radio"
                  class="live-choice"
                  [class.is-active]="value().mode === mode"
                  [attr.aria-checked]="value().mode === mode"
                  [disabled]="mode === 'KeepCurrent' && !ai()"
                  (click)="patch({ mode })"
                  [attr.data-testid]="'section-mode-' + mode"
                >
                  <span class="live-choice-label">{{ modeLabels[mode] }}</span>
                  <span class="live-choice-hint">{{ modeHints[mode] }}</span>
                </button>
              }
            </div>
            @if (!ai()) {
              <p i18n class="hint" data-testid="section-no-ai">
                AI isn't available in this workspace, so Keep current is off. Add new items uses the
                built-in format.
              </p>
            }
          </fieldset>

          @if (ai() && models.length > 1 && value().mode !== 'Watch') {
            <div class="field">
              <label class="label" [for]="id + '-model'" i18n="the AI model a request uses"
                >Model</label
              >
              <select
                [id]="id + '-model'"
                class="select"
                (change)="
                  patch({
                    model:
                      $any($event.target).value === standardModel ? '' : $any($event.target).value,
                  })
                "
                data-testid="section-model"
              >
                @for (option of models; track option.id) {
                  <option [value]="option.id" [selected]="option.id === shownModel()">
                    {{ modelLabel(option) }}
                  </option>
                }
              </select>
              <p class="hint" i18n>Used from the section's next run.</p>
            </div>
          }

          @if (value().mode === 'AddItems') {
            <fieldset class="field">
              <legend i18n class="label">New items go</legend>
              <div class="segmented" role="radiogroup" i18n-aria-label aria-label="New items go">
                @for (position of positions; track position) {
                  <button
                    type="button"
                    role="radio"
                    class="segment"
                    [class.segment-active]="value().addPosition === position"
                    [attr.aria-checked]="value().addPosition === position"
                    (click)="patch({ addPosition: position })"
                    [attr.data-testid]="'section-position-' + position"
                  >
                    {{ position === 'Top' ? text.top : text.bottom }}
                  </button>
                }
              </div>
            </fieldset>
          }

          @if (value().mode !== 'Watch') {
            <fieldset class="field">
              <legend i18n class="label">Changes</legend>
              <div class="segmented" role="radiogroup" i18n-aria-label aria-label="Changes">
                @for (changes of changeModes; track changes) {
                  <button
                    type="button"
                    role="radio"
                    class="segment"
                    [class.segment-active]="value().changes === changes"
                    [attr.aria-checked]="value().changes === changes"
                    (click)="patch({ changes })"
                    [attr.data-testid]="'section-changes-' + changes"
                  >
                    {{ changesLabels[changes] }}
                  </button>
                }
              </div>
              <p class="hint">
                @if (value().changes === 'AskFirst') {
                  <ng-container i18n
                    >Changes wait as suggestions until someone accepts them.</ng-container
                  >
                } @else {
                  <ng-container i18n
                    >Changes go straight into the document. Large deletions, unverified citations
                    and blocks someone is editing still wait for review.</ng-container
                  >
                }
              </p>
              @if (needsApproval()) {
                <label class="notice notice-warning flex items-start gap-2 mt-2 cursor-pointer">
                  <input
                    type="checkbox"
                    class="checkbox mt-0.5"
                    [checked]="confirmed()"
                    (change)="confirmed.set($any($event.target).checked)"
                    data-testid="section-confirm-auto"
                  />
                  @if (preview().length) {
                    <span i18n
                      >Allow automatic updates to the entire section shown above without asking me
                      first.</span
                    >
                  } @else {
                    <span i18n
                      >Allow automatic updates to the entire section without asking me first.</span
                    >
                  }
                </label>
              }
            </fieldset>
          }

          <fieldset class="field">
            <legend i18n class="label">Rhythm</legend>
            <div class="segmented" role="radiogroup" i18n-aria-label aria-label="Rhythm">
              @for (kind of rhythms; track kind) {
                <button
                  type="button"
                  role="radio"
                  class="segment"
                  [class.segment-active]="value().rhythmKind === kind"
                  [attr.aria-checked]="value().rhythmKind === kind"
                  (click)="patch({ rhythmKind: kind })"
                  [attr.data-testid]="'section-rhythm-' + kind"
                >
                  {{ rhythmLabels[kind] }}
                </button>
              }
            </div>
            @if (value().rhythmKind === 'OnChange') {
              <p i18n class="hint">Runs a couple of minutes after a source changes.</p>
            } @else {
              <app-rhythm-fields
                [value]="value()"
                [weekly]="value().rhythmKind === 'Weekly'"
                (changed)="patch($event)"
              />
              <p i18n class="hint">If a source changed, the section runs once at this time.</p>
            }
          </fieldset>
        </div>
      </details>
    </div>

    @if (addingSource()) {
      <app-dialog
        i18n-heading
        heading="Add source"
        panelClass="max-w-2xl"
        testId="section-source-dialog"
        (closed)="addingSource.set(false)"
      >
        <app-add-source-form
          inDialog
          [projectId]="projectId()"
          (created)="onSourceCreated($event)"
          (cancel)="addingSource.set(false)"
        />
      </app-dialog>
    }
  `,
})
export class SectionFormComponent {
  /** Words the template chooses between. */
  readonly text = {
    top: $localize`At the top`,
    bottom: $localize`At the bottom`,
  };
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly destroyRef = inject(DestroyRef);

  readonly value = model.required<SectionFormValue>();
  readonly scope = input<Fragment | null>();
  readonly alreadyAutomatic = input(false);
  readonly preview = computed(
    () =>
      this.scope()?.content.map(
        (node) =>
          node.textBetween(0, node.content.size, '\n', (leaf) =>
            leaf.type.name === 'hardBreak'
              ? '\n'
              : String(leaf.attrs['label'] ?? leaf.attrs['alt'] ?? '[' + leaf.type.name + ']')
          ) || '[' + node.type.name + ']'
      ) ?? []
  );
  readonly needsApproval = computed(() => {
    const { mode, changes } = this.value();
    return !this.alreadyAutomatic() && mode !== 'Watch' && changes === 'ApplyAutomatically'
      ? mode
      : null;
  });
  // Revoke approval if the text, mode or permission changes underneath the user.
  readonly confirmed = linkedSignal(() => {
    this.scope();
    this.needsApproval();
    return false;
  });
  readonly approved = computed(
    () => this.scope() !== null && (!this.needsApproval() || this.confirmed())
  );
  /** The document's project: its sources are offered, and new ones go there. */
  readonly projectId = input.required<string>();
  /** The section being changed (left out of the upstream options); null for a new one. */
  readonly sectionId = input<string | null>(null);
  /** The section's current inputs, for the names of ones the project's list doesn't have (other projects). */
  readonly current = input<SectionInput[]>([]);
  /** Other sections of the document. */
  readonly upstream = input<UpstreamOption[]>([]);

  readonly id = `live-form-${nextId++}`;
  readonly maxTitle = MAX_SECTION_TITLE_LENGTH;
  readonly maxInstruction = MAX_INSTRUCTION_LENGTH;
  readonly modes: SectionMode[] = ['KeepCurrent', 'AddItems', 'Watch'];
  readonly modeLabels = MODE_LABELS;
  readonly modeHints = MODE_HINTS;
  readonly changeModes: ChangesMode[] = ['AskFirst', 'ApplyAutomatically'];
  readonly changesLabels = CHANGES_LABELS;
  readonly rhythms: RhythmKind[] = ['OnChange', 'Daily', 'Weekly'];
  readonly rhythmLabels = RHYTHM_LABELS;
  readonly positions: AddPosition[] = ['Top', 'Bottom'];

  readonly ai = this.workspaces.aiAvailable;
  /** The models the server offers (C51); a section keeps its own choice, not the person's. */
  readonly models = inject(APP_CONFIG).settings.ai.models;
  protected readonly standardModel = (this.models.find((m) => m.default) ?? this.models[0])?.id;
  protected readonly modelLabel = modelLabel;
  /** The section's model while the server still offers it, else the default it falls back to. */
  readonly shownModel = computed(() => {
    const chosen = this.value().model;
    return chosen && this.models.some((m) => m.id === chosen) ? chosen : this.standardModel;
  });
  readonly sources = signal<Source[]>([]);
  readonly sourcesState = signal<'loading' | 'ready' | 'error'>('loading');
  readonly url = signal('');
  readonly urlError = signal<string | null>(null);
  readonly adding = signal(false);
  readonly addingSource = signal(false);
  readonly addedSource = signal<Source | null>(null);
  /** While the added source is being read for the first time. */
  readonly reading = signal(false);

  /** The project's sources, then any other source the section reads. */
  readonly sourceOptions = computed(() => {
    const options = this.sources().map((s) => ({
      key: `source:${s.id}`,
      name: s.name,
      detail: connectorLabel(s.connectorType),
    }));
    for (const input of this.current()) {
      const key = inputKey(input);
      if (input.kind === 'Source' && !options.some((o) => o.key === key)) {
        options.push({ key, name: input.name, detail: $localize`Other project` });
      }
    }
    return options;
  });

  /** The sources the section reads, in the order that says which one counts. */
  readonly chosenSources = computed(() => {
    const options = new Map(this.sourceOptions().map((o) => [o.key, o]));
    return this.value().inputs.flatMap((key) => options.get(key) ?? []);
  });

  readonly upstreamOptions = computed(() => {
    const self = this.sectionId();
    const options = this.upstream()
      .filter((s) => s.id !== self)
      .map((s) => ({ key: `section:${s.id}`, name: s.title || $localize`Live section` }));
    for (const input of this.current()) {
      const key = inputKey(input);
      if (input.kind === 'Section' && !options.some((o) => o.key === key))
        options.push({ key, name: input.name });
    }
    return options;
  });

  /** What the folded options are set to. */
  readonly optionsNow = computed(() => {
    const { mode, changes, rhythmKind } = this.value();
    return [
      MODE_LABELS[mode],
      ...(mode === 'Watch' ? [] : [CHANGES_LABELS[changes]]),
      RHYTHM_LABELS[rhythmKind],
    ].join(' · ');
  });

  readonly instructionPlaceholder = computed(() => {
    switch (this.value().mode) {
      case 'KeepCurrent':
        return $localize`A table of Acme's plans: name, monthly price, seat limit`;
      case 'AddItems':
        return $localize`One line per release: version, date and the headline change`;
      case 'Watch':
        return $localize`What a suggested update should cover`;
    }
  });

  readonly instructionHint = computed(() => {
    switch (this.value().mode) {
      case 'KeepCurrent':
        return $localize`One or two sentences on what this section should say. Only this section is ever changed.`;
      case 'AddItems':
        return $localize`How to write each new entry. Without one, entries are a link, its title and the date.`;
      case 'Watch':
        return $localize`A Watch section is never edited. "Suggest an update" uses this.`;
    }
  });

  constructor() {
    effect(() => {
      const projectId = this.projectId();
      untracked(() => this.loadSources(projectId));
    });
  }

  patch(change: Partial<SectionFormValue>): void {
    this.value.update((value) => ({ ...value, ...change }));
  }

  toggleInput(key: string, on: boolean): void {
    this.value.update((value) => ({
      ...value,
      inputs: on
        ? [...value.inputs.filter((k) => k !== key), key]
        : value.inputs.filter((k) => k !== key),
    }));
  }

  putFirst(key: string): void {
    this.value.update((value) => ({
      ...value,
      inputs: [key, ...value.inputs.filter((k) => k !== key)],
    }));
  }

  /** A pasted address becomes a web page source in the project, read by this section. */
  addPage(): void {
    const url = this.url().trim();
    if (!url || this.adding()) return;
    if (!isWebUrl(url)) {
      this.urlError.set($localize`Enter the page address, starting with https:// or http://.`);
      return;
    }
    const existing = this.sources().find(
      (s) => s.connectorType === 'WebPage' && sourceUrl(s) === url
    );
    if (existing) {
      this.urlError.set(null);
      this.url.set('');
      this.toggleInput(`source:${existing.id}`, true);
      return;
    }
    this.urlError.set(null);
    this.adding.set(true);
    this.sourcesApi
      .create(this.projectId(), {
        connectorType: 'WebPage',
        name: pageName(url),
        connectionConfig: JSON.stringify({ url }),
        checkInterval: defaultInterval(this.workspaces.limit('min_check_interval')),
      })
      .subscribe({
        next: (source) => {
          this.adding.set(false);
          this.url.set('');
          this.onSourceCreated(source);
        },
        // The error interceptor says why.
        error: () => this.adding.set(false),
      });
  }

  onSourceCreated(source: Source): void {
    this.addingSource.set(false);
    this.addedSource.set(source);
    this.sources.update((list) => [source, ...list.filter((s) => s.id !== source.id)]);
    this.toggleInput(`source:${source.id}`, true);
    this.read(source);
  }

  /** Reads a new source at once, so what it says, or why it can't be read, shows before the section is made. */
  private read({ projectId, id }: Source): void {
    this.reading.set(true);
    this.sourcesApi
      .requestCheck(projectId, id)
      .pipe(
        switchMap(() => timer(READ_POLL_MS, READ_POLL_MS)),
        take(READ_POLLS),
        switchMap(() => this.sourcesApi.get(projectId, id)),
        takeWhile((source) => !source.lastFetchedAtUtc, true),
        finalize(() => {
          if (this.addedSource()?.id === id) this.reading.set(false);
        }),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe({
        next: (source) => {
          if (this.addedSource()?.id === id) this.addedSource.set(source);
        },
        // The section says so later if the source can't be read.
        error: () => undefined,
      });
  }

  private loadSources(projectId: string): void {
    this.sourcesState.set('loading');
    // Quiet: a failure is said in place ("couldn't be loaded"), not also as a toast.
    this.sourcesApi.list(projectId, { quiet: true }).subscribe({
      next: (sources) => {
        if (projectId !== this.projectId()) return;
        this.sources.set(sources);
        this.sourcesState.set('ready');
      },
      error: () => {
        if (projectId === this.projectId()) this.sourcesState.set('error');
      },
    });
  }
}

function sourceUrl(source: Source): string | null {
  try {
    const config = JSON.parse(source.connectionConfig ?? '{}') as { url?: unknown };
    return typeof config.url === 'string' ? config.url : null;
  } catch {
    return null;
  }
}
