import {
  Component,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { DocumentsApiService } from '@/core/services/documents-api';
import { CopyField, Dialog } from '@jagveerllc/platform/ui';
import { ProjectsStore } from '@/features/projects/projects.store';
import { ConnectorCatalog } from '@/features/sources/connector-catalog';
import { ProjectCredentialsStore } from '@/features/sources/accounts/credentials.store';
import { ConnectAccountDialogComponent } from '@/features/sources/accounts/connect-account-dialog';
import { providerLabel } from '@/features/sources/accounts/providers';
import { type DriveFile, DriveFileComponent } from '@/features/sources/google/drive-file';
import { connectorLabel } from '@/features/sources/source-display';
import { MODE_LABELS, templateTimeZone } from '@/features/editor/live-sections/section-state';
import { MAX_TITLE_LENGTH, type DocumentDetail, type TemplateCreatedSource } from '@/api/documents';
import type { TemplateSlot, TemplateSlotInput, TemplateSummary } from '@/api/sections';
import type { CredentialProvider } from '@/api/sources';
import type { Source } from '@/api/types';
import { mayNeedAccount, slotField, type SlotField } from './templates.store';
import { SourcesApiService } from '@/core/services/sources-api';

/**
 * How the form fills one slot: a new source from its fields, one the project has, or nothing (an optional slot).
 * `same`: a slot with `sameAs` takes that earlier slot's field values (while that one is a new source too).
 */
interface SlotState {
  choice: 'new' | 'existing' | 'none';
  sourceId: string;
  fields: Record<string, string>;
  same: boolean;
}

function emptyState(slot?: TemplateSlot): SlotState {
  // A workspace template's slot starts with the settings of the source it was made from (C14.1).
  const defaults: Record<string, string> = slot?.defaults ?? {};
  const fields = Object.fromEntries(
    (slot?.fields ?? [])
      .filter((key) => typeof defaults[key] === 'string')
      .map((key) => [key, defaults[key]])
  );
  return { choice: 'new', sourceId: '', fields, same: true };
}

/** Without the source it picked, which another project doesn't have. */
function startOver(state: SlotState): SlotState {
  return { ...state, choice: state.choice === 'none' ? 'none' : 'new', sourceId: '' };
}

function isWebUrl(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === 'https:' || url.protocol === 'http:';
  } catch {
    return false;
  }
}

/**
 * Creates a document from a template (CONTRACTS C14): the project it goes in, its title, and a source for each of
 * the template's slots, either one the project has or a new one from the few fields the slot asks for (the API
 * creates it). A new source that reads through an account the project hasn't connected offers Connect first (C44).
 * A workspace template's slot starts with its source's settings, or that source itself when the project has it
 * (C14.1). The live sections then fill themselves in.
 */
@Component({
  selector: 'app-create-from-template-dialog',
  standalone: true,
  imports: [Dialog, ConnectAccountDialogComponent, CopyField, DriveFileComponent],
  template: `
    <app-dialog
      [heading]="template().name"
      [detail]="template().description"
      [busy]="submitting()"
      testId="template-dialog"
      (closed)="dismiss()"
    >
      @if (done(); as document) {
        <div class="dialog-body space-y-4" data-testid="template-done">
          <p i18n class="text-sm text-fg-2">
            {{ document.title }} is ready, and its live sections are filling themselves in. Mail
            sent to this address reaches it:
          </p>
          @for (source of inboxes(); track source.sourceId) {
            <app-copy-field
              [label]="source.name"
              [testId]="'template-inbox-' + source.slot"
              [text]="source.inboundAddress!"
              i18n-hint
              hint="Send or forward mail here. You'll also find it in the project's sources."
            />
          }
        </div>
        <div class="dialog-footer">
          <button
            i18n
            type="button"
            class="btn btn-primary"
            (click)="openDocument()"
            data-testid="template-open"
          >
            Open document
          </button>
        </div>
      } @else {
        <form class="contents" (submit)="$event.preventDefault(); submit()">
          <div class="dialog-body space-y-5">
            <ul class="flex flex-wrap gap-1.5" i18n-aria-label aria-label="Live sections">
              @for (section of template().sections; track section.ref) {
                <li class="badge">{{ section.title }} · {{ modes[section.mode] }}</li>
              }
            </ul>

            <div class="field">
              <label i18n class="label" for="template-project">Project</label>
              <select
                id="template-project"
                class="select"
                [value]="projectId()"
                (change)="projectId.set($any($event.target).value)"
                data-testid="template-project"
              >
                @for (project of projects.active(); track project.id) {
                  <option [value]="project.id" [selected]="project.id === projectId()">
                    {{ project.name }}
                  </option>
                }
              </select>
            </div>

            <div class="field">
              <label i18n class="label" for="template-title">Title</label>
              <input
                id="template-title"
                type="text"
                class="input"
                [value]="title()"
                (input)="title.set($any($event.target).value)"
                [attr.maxlength]="maxTitle"
                data-testid="template-title"
              />
            </div>

            @for (slot of template().inputs; track slot.slot) {
              <fieldset
                class="field rounded-xl border border-line p-3.5"
                [attr.data-testid]="'slot-' + slot.slot"
              >
                <legend class="label px-1">
                  {{ slot.label }}
                  @if (slot.optional) {
                    &ngsp;<ng-container i18n>(optional)</ng-container>
                  }
                </legend>
                @if (slot.optional || matching(slot).length > 0) {
                  <div class="segmented mb-3" role="radiogroup" [attr.aria-label]="slot.label">
                    <button
                      i18n
                      type="button"
                      role="radio"
                      class="segment"
                      [class.segment-active]="state(slot).choice === 'new'"
                      [attr.aria-checked]="state(slot).choice === 'new'"
                      (click)="patch(slot, { choice: 'new' })"
                      [attr.data-testid]="'slot-new-' + slot.slot"
                    >
                      New {{ connectorName(slot) }}
                    </button>
                    @if (matching(slot).length > 0) {
                      <button
                        i18n
                        type="button"
                        role="radio"
                        class="segment"
                        [class.segment-active]="state(slot).choice === 'existing'"
                        [attr.aria-checked]="state(slot).choice === 'existing'"
                        (click)="patch(slot, { choice: 'existing' })"
                        [attr.data-testid]="'slot-existing-' + slot.slot"
                      >
                        One of this project's
                      </button>
                    }
                    @if (slot.optional) {
                      <button
                        i18n
                        type="button"
                        role="radio"
                        class="segment"
                        [class.segment-active]="state(slot).choice === 'none'"
                        [attr.aria-checked]="state(slot).choice === 'none'"
                        (click)="patch(slot, { choice: 'none' })"
                        [attr.data-testid]="'slot-none-' + slot.slot"
                      >
                        None
                      </button>
                    }
                  </div>
                }
                @if (state(slot).choice === 'none') {
                  <p i18n class="hint">The document leaves out the sections that read only this.</p>
                } @else if (state(slot).choice === 'existing') {
                  <label i18n class="sr-only" [for]="'slot-source-' + slot.slot">Source</label>
                  <select
                    [id]="'slot-source-' + slot.slot"
                    class="select"
                    [value]="state(slot).sourceId"
                    (change)="patch(slot, { sourceId: $any($event.target).value })"
                    [attr.data-testid]="'slot-source-' + slot.slot"
                  >
                    @for (source of matching(slot); track source.id) {
                      <option [value]="source.id" [selected]="source.id === state(slot).sourceId">
                        {{ source.name }}
                      </option>
                    }
                  </select>
                } @else if (accountFor(slot); as provider) {
                  <div
                    class="rounded-lg border border-line bg-surface-2 p-4"
                    [attr.data-testid]="'slot-needs-account-' + slot.slot"
                  >
                    <p i18n class="text-sm font-medium text-fg">
                      Connect {{ providerName(provider) }} first
                    </p>
                    <p i18n class="mt-1 text-xs text-fg-3">
                      A new {{ connectorName(slot) }} source reads through the project's connected
                      {{ providerName(provider) }} account.
                    </p>
                    <button
                      i18n
                      type="button"
                      class="btn btn-secondary btn-sm mt-3"
                      (click)="connecting.set(provider)"
                      [attr.data-testid]="'slot-connect-' + slot.slot"
                    >
                      Connect {{ providerName(provider) }}
                    </button>
                  </div>
                } @else {
                  @if (reuses(slot); as earlier) {
                    <label class="mb-3 flex items-center gap-2 text-sm text-fg-2">
                      <input
                        type="checkbox"
                        class="checkbox"
                        [checked]="state(slot).same"
                        (change)="patch(slot, { same: $any($event.target).checked })"
                        [attr.data-testid]="'slot-same-' + slot.slot"
                      />
                      <ng-container i18n>Same as {{ earlier.label }}</ng-container>
                    </label>
                  }
                  @if (slot.connector === 'GoogleDrive' && !reusing(slot)) {
                    <app-drive-file
                      [projectId]="projectId()"
                      [fieldId]="'slot-' + slot.slot + '-file'"
                      [hint]="slot.hint ?? ''"
                      [file]="driveFile(slot)"
                      (fileChange)="setDriveFile(slot, $event)"
                    />
                  } @else if (fieldsOf(slot).length > 0 && !reusing(slot)) {
                    <div
                      [class]="
                        fieldsOf(slot).length > 1 ? 'grid gap-3 sm:grid-cols-2' : 'grid gap-3'
                      "
                    >
                      @for (field of fieldsOf(slot); track field.key) {
                        <div [class]="field.multiline ? 'sm:col-span-2' : ''">
                          <label class="label" [for]="'slot-' + slot.slot + '-' + field.key">{{
                            field.label
                          }}</label>
                          @if (field.multiline) {
                            <textarea
                              [id]="'slot-' + slot.slot + '-' + field.key"
                              class="textarea min-h-20 font-mono text-sm"
                              [placeholder]="field.placeholder"
                              [value]="state(slot).fields[field.key] || ''"
                              (input)="setField(slot, field.key, $any($event.target).value)"
                              [attr.data-testid]="'slot-field-' + slot.slot + '-' + field.key"
                            ></textarea>
                          } @else {
                            <input
                              [id]="'slot-' + slot.slot + '-' + field.key"
                              [type]="field.url ? 'url' : 'text'"
                              class="input"
                              [placeholder]="field.placeholder"
                              [value]="state(slot).fields[field.key] || ''"
                              (input)="setField(slot, field.key, $any($event.target).value)"
                              [attr.data-testid]="'slot-field-' + slot.slot + '-' + field.key"
                            />
                          }
                        </div>
                      }
                    </div>
                  }
                  @if (slot.connector !== 'GoogleDrive') {
                    <p class="hint" [attr.data-testid]="'slot-hint-' + slot.slot">
                      {{ slot.hint ?? sourceHint(slot) }}
                    </p>
                  }
                }
              </fieldset>
            }

            @if (problem(); as text) {
              <p class="field-error" role="alert" data-testid="template-problem">{{ text }}</p>
            }
          </div>

          <div class="dialog-footer">
            <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Cancel</button>
            <button
              type="submit"
              class="btn btn-primary"
              [disabled]="submitting() || !projectId()"
              data-testid="template-create"
            >
              @if (submitting()) {
                <span class="spinner spinner-sm" aria-hidden="true"></span>
                <ng-container i18n>Creating…</ng-container>
              } @else {
                <ng-container i18n>Create document</ng-container>
              }
            </button>
          </div>
        </form>
      }
    </app-dialog>

    @if (connecting(); as provider) {
      <app-connect-account-dialog
        [projectId]="projectId()"
        [provider]="provider"
        (closed)="connecting.set(null)"
      />
    }
  `,
})
export class CreateFromTemplateDialogComponent {
  sourceHint(slot: TemplateSlot): string {
    return $localize`A new ${this.connectorName(slot)}:kind: source in the project, checked for changes on its own.`;
  }
  readonly projects = inject(ProjectsStore);
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly documents = inject(DocumentsApiService);
  private readonly catalog = inject(ConnectorCatalog);
  private readonly credentials = inject(ProjectCredentialsStore);

  readonly template = input.required<TemplateSummary>();
  readonly close = output<void>();
  readonly created = output<DocumentDetail>();

  readonly modes = MODE_LABELS;
  readonly maxTitle = MAX_TITLE_LENGTH;
  readonly projectId = signal('');
  readonly title = signal('');
  readonly slots = signal<Record<string, SlotState>>({});
  readonly sources = signal<Source[]>([]);
  readonly submitting = signal(false);
  /** The provider whose account is being connected, over this dialog. */
  readonly connecting = signal<CredentialProvider | null>(null);
  /** The new document, while the dialog shows the inbound addresses its sources got. */
  readonly done = signal<DocumentDetail | null>(null);
  readonly inboxes = computed<TemplateCreatedSource[]>(() =>
    (this.done()?.createdSources ?? []).filter((s) => !!s.inboundAddress)
  );
  /** Shown once someone tries to create with a slot left empty. */
  readonly tried = signal(false);
  /** Some slot's connector may read through an account: the catalog says which, and the project's accounts whether it has it. */
  private readonly accounts = computed(() =>
    this.template().inputs.some((slot) => mayNeedAccount(slot.connector))
  );

  readonly problem = computed(() => (this.tried() ? this.validate() : null));

  constructor() {
    this.projects.ensureLoaded();
    effect(() => {
      const template = this.template();
      untracked(() => {
        this.title.set(template.name);
        this.slots.set(
          Object.fromEntries(template.inputs.map((slot) => [slot.slot, emptyState(slot)]))
        );
      });
    });
    effect(() => {
      const active = this.projects.active();
      untracked(() => {
        if (!active.some((p) => p.id === this.projectId())) {
          this.projectId.set(active[0]?.id ?? '');
        }
      });
    });
    effect(() => {
      const projectId = this.projectId();
      untracked(() => this.loadSources(projectId));
    });
    effect(() => {
      const projectId = this.projectId();
      if (!this.accounts()) return;
      untracked(() => {
        this.catalog.load();
        if (projectId) this.credentials.load(projectId);
      });
    });
  }

  state(slot: TemplateSlot): SlotState {
    return this.slots()[slot.slot] ?? emptyState(slot);
  }

  /** The earlier slot whose values this new source can take: both new sources of the same kind. */
  reuses(slot: TemplateSlot): TemplateSlot | null {
    if (!slot.sameAs || this.state(slot).choice !== 'new') return null;
    const earlier = this.template().inputs.find((s) => s.slot === slot.sameAs);
    return earlier && earlier.connector === slot.connector && this.state(earlier).choice === 'new'
      ? earlier
      : null;
  }

  /** Whether the slot takes its earlier slot's values rather than its own. */
  reusing(slot: TemplateSlot): boolean {
    return this.reuses(slot) !== null && this.state(slot).same;
  }

  /** The field values a new source of this slot gets. */
  private fieldValues(slot: TemplateSlot): Record<string, string> {
    const from = this.reusing(slot) ? this.reuses(slot)! : slot;
    return this.state(from).fields;
  }

  patch(slot: TemplateSlot, change: Partial<SlotState>): void {
    this.slots.update((slots) => {
      const next = { ...this.state(slot), ...change };
      if (next.choice === 'existing' && !next.sourceId)
        next.sourceId = this.matching(slot)[0]?.id ?? '';
      return { ...slots, [slot.slot]: next };
    });
  }

  setField(slot: TemplateSlot, key: string, value: string): void {
    this.patch(slot, { fields: { ...this.state(slot).fields, [key]: value } });
  }

  driveFile(slot: TemplateSlot): DriveFile | null {
    const { file, name } = this.state(slot).fields;
    return file ? { id: file, name: name ?? '' } : null;
  }

  setDriveFile(slot: TemplateSlot, file: DriveFile | null): void {
    // Another file has no use for the old one's sheet and range.
    this.patch(slot, { fields: { file: file?.id ?? '', name: file?.name ?? '' } });
  }

  /** The project's sources a slot can use: the same connector, and for a web page anything with text. */
  matching(slot: TemplateSlot): Source[] {
    return this.sources().filter(
      (s) => slot.connector === 'WebPage' || s.connectorType === slot.connector
    );
  }

  /** The settings a new source asks for; none for a connector that needs none (an inbound email address). */
  fieldsOf(slot: TemplateSlot): SlotField[] {
    return slot.fields.map(slotField);
  }

  connectorName(slot: TemplateSlot): string {
    return connectorLabel(slot.connector);
  }

  providerName(provider: CredentialProvider): string {
    return providerLabel(provider);
  }

  /**
   * The provider a new source of this slot reads through, while the project has no working account for it (as the
   * add-source form decides it); null otherwise, or while the catalog or the accounts are still loading.
   */
  accountFor(slot: TemplateSlot): CredentialProvider | null {
    if (this.state(slot).choice !== 'new' || !mayNeedAccount(slot.connector)) return null;
    const descriptor = this.catalog.descriptor(slot.connector);
    const provider = descriptor?.credentialProvider;
    if (!provider || descriptor?.credential !== 'Required') return null;
    if (this.credentials.projectId() !== this.projectId() || this.credentials.status() !== 'ready')
      return null;
    return this.credentials.activeProviders().has(provider) ? null : provider;
  }

  dismiss(): void {
    // Once the document exists, closing opens it.
    if (this.done()) this.openDocument();
    else if (!this.submitting()) this.close.emit();
  }

  openDocument(): void {
    const document = this.done();
    if (document) this.created.emit(document);
  }

  submit(): void {
    this.tried.set(true);
    if (this.validate() || this.submitting() || !this.projectId()) return;
    const inputs: Record<string, TemplateSlotInput> = {};
    for (const slot of this.template().inputs) {
      const state = this.state(slot);
      if (state.choice === 'none') continue;
      inputs[slot.slot] =
        state.choice === 'existing'
          ? { sourceId: state.sourceId }
          : {
              connector: slot.connector,
              config: Object.fromEntries(
                this.fieldsOf(slot).map((f) => [
                  f.key,
                  (this.fieldValues(slot)[f.key] ?? '').trim(),
                ])
              ),
            };
    }
    const zone = templateTimeZone();
    this.submitting.set(true);
    this.documents
      .create({
        projectId: this.projectId(),
        title:
          this.title().replace(/\s+/g, ' ').trim().slice(0, MAX_TITLE_LENGTH) ||
          this.template().name,
        // The template's Daily and Weekly sections run at their times in the reader's zone (C14), when it's one the
        // server takes; otherwise it's left out and the server uses UTC.
        content: { templateKey: this.template().key, inputs, ...(zone ? { timezone: zone } : {}) },
      })
      .subscribe({
        next: (document) => {
          this.submitting.set(false);
          // An inbound email source's address is shown once here, so mail can be forwarded at once.
          if (document.createdSources?.some((s) => !!s.inboundAddress)) this.done.set(document);
          else this.created.emit(document);
        },
        // The error interceptor says why (a slot the API refused, the live section limit).
        error: () => this.submitting.set(false),
      });
  }

  /** The first thing missing or wrong, or null. */
  private validate(): string | null {
    if (!this.projectId()) return $localize`Choose a project.`;
    for (const slot of this.template().inputs) {
      const state = this.state(slot);
      if (state.choice === 'none') continue;
      if (state.choice === 'existing') {
        if (!this.matching(slot).some((s) => s.id === state.sourceId))
          return $localize`Choose a source for ${slot.label}:input:.`;
        continue;
      }
      const provider = this.accountFor(slot);
      if (provider)
        return $localize`Connect ${this.providerName(provider)}:service: for ${slot.label}:input:.`;
      if (this.reusing(slot)) continue;
      for (const field of this.fieldsOf(slot)) {
        const value = (state.fields[field.key] ?? '').trim();
        if (slot.connector === 'GoogleDrive' && field.key !== 'file') continue;
        if (!value)
          return slot.optional
            ? $localize`Fill in ${slot.label}:input: (${field.label}:field:), or choose None.`
            : $localize`Fill in ${slot.label}:input: (${field.label}:field:).`;
        if (field.url && !isWebUrl(value))
          return $localize`${slot.label}:input:: enter an address starting with https:// or http://.`;
      }
    }
    return null;
  }

  private loadSources(projectId: string): void {
    this.sources.set([]);
    // Another project's sources: slots that picked one start over with a new source.
    this.slots.update((slots) =>
      Object.fromEntries(Object.entries(slots).map(([key, state]) => [key, startOver(state)]))
    );
    if (!projectId) return;
    this.sourcesApi.list(projectId).subscribe({
      next: (sources) => {
        if (projectId !== this.projectId()) return;
        this.sources.set(sources);
        // A workspace template's slot picks the source it was made from, when this project has it (C14.1).
        for (const slot of this.template().inputs) {
          if (slot.sourceId && this.matching(slot).some((s) => s.id === slot.sourceId))
            this.patch(slot, { choice: 'existing', sourceId: slot.sourceId });
        }
      },
      // Without the list, every slot gets a new source; the error interceptor says why.
      error: () => undefined,
    });
  }
}
