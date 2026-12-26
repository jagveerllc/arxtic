import {
  Component,
  computed,
  effect,
  inject,
  input,
  model,
  signal,
  untracked,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { PickedFile } from '@/api/sources';
import { ConnectFlow } from '../accounts/connect-flow';
import { ProjectCredentialsStore } from '../accounts/credentials.store';

export const GOOGLE_DOC = 'application/vnd.google-apps.document';
export const GOOGLE_SHEET = 'application/vnd.google-apps.spreadsheet';

/** The file a source or an import reads: its ID in Google Drive and its name. */
export type DriveFile = Pick<PickedFile, 'id' | 'name'>;

/**
 * Which file in Google Drive (CONTRACTS C36.2): one that was chosen for this project before, or another, chosen in
 * Google's own window. Arxtic can read only the files people choose there, so this is also how a Google account is
 * connected.
 */
@Component({
  selector: 'app-drive-file',
  standalone: true,
  host: { class: 'block' },
  template: `
    @if (options().length > 0) {
      <label class="label" [for]="fieldId()">{{ label() }}</label>
      <select
        [id]="fieldId()"
        class="select"
        [value]="file()?.id ?? ''"
        (change)="select($any($event.target).value)"
        [attr.aria-invalid]="shownError() ? true : null"
        [attr.aria-describedby]="fieldId() + '-help'"
        data-testid="drive-file"
      >
        <option i18n value="" [selected]="!file()">Choose a file</option>
        @for (option of options(); track option.id) {
          <option [value]="option.id" [selected]="option.id === file()?.id">
            {{ option.name }}
          </option>
        }
      </select>
    } @else {
      <p class="label" [id]="fieldId() + '-label'">{{ label() }}</p>
    }
    <button
      type="button"
      [id]="options().length > 0 ? null : fieldId()"
      class="btn btn-secondary btn-sm"
      [class.mt-2]="options().length > 0"
      (click)="flow.start('google', projectId())"
      [disabled]="flow.starting() !== null"
      [attr.aria-invalid]="shownError() && options().length === 0 ? true : null"
      [attr.aria-describedby]="fieldId() + '-help'"
      data-testid="drive-choose"
    >
      @if (flow.starting() === 'google') {
        <span class="spinner spinner-sm"></span>
      }
      {{ options().length > 0 ? text.another : text.choose }}
    </button>
    <p i18n class="hint" [id]="fieldId() + '-help'">
      {{ hint() }} Google shows your files, and this project can read only the ones you choose.
    </p>
    @if (unavailable()) {
      <p i18n class="notice notice-warning mt-2" data-testid="drive-file-unavailable">
        This project can't open {{ file()?.name || text.thatFile }} anymore. Choose it in Google
        Drive again.
      </p>
    }
    @if (shownError(); as text) {
      <p class="field-error" role="alert" data-testid="drive-file-error">{{ text }}</p>
    }
  `,
})
export class DriveFileComponent {
  /** Words the template chooses between. */
  readonly text = {
    another: $localize`Choose another in Google Drive`,
    choose: $localize`Choose in Google Drive`,
    thatFile: $localize`that file`,
  };
  private readonly store = inject(ProjectCredentialsStore);
  readonly flow = inject(ConnectFlow);

  readonly projectId = input.required<string>();
  readonly fieldId = input.required<string>();
  readonly label = input($localize`File`);
  readonly hint = input($localize`A Google Doc, Sheet or Slides deck, a PDF or a text file.`);
  /** Google Docs only. */
  readonly docs = input(false);
  readonly error = input<string | null>(null);
  readonly file = model<DriveFile | null>(null);

  /** The chosen files the project can read now, the newest first. */
  private readonly picked = computed<PickedFile[]>(() =>
    this.store.projectId() === this.projectId()
      ? this.store
          .credentials()
          .filter((c) => c.status === 'Active')
          .flatMap((c) => c.files ?? [])
          .sort((a, b) => b.pickedAt.localeCompare(a.pickedAt))
      : []
  );
  private readonly readable = computed(() => {
    const seen = new Set<string>();
    return this.picked().filter(
      (f) => (!this.docs() || f.mimeType === GOOGLE_DOC) && !seen.has(f.id) && seen.add(f.id)
    );
  });
  /** With the one a source reads now, also when the project lost it. */
  readonly options = computed<DriveFile[]>(() => {
    const file = this.file();
    return file && !this.readable().some((f) => f.id === file.id)
      ? [{ id: file.id, name: file.name || $localize`The current file` }, ...this.readable()]
      : this.readable();
  });
  readonly unavailable = computed(() => {
    const file = this.file();
    return (
      !!file && this.store.status() === 'ready' && !this.picked().some((f) => f.id === file.id)
    );
  });

  /** Google's window just closed: the newest file is what the person came for. */
  private readonly returned = signal(false);
  private readonly wrongKind = signal<string | null>(null);
  readonly shownError = computed(() => this.wrongKind() ?? this.error());

  constructor() {
    effect(() => {
      const projectId = this.projectId();
      untracked(() => this.store.load(projectId));
    });
    this.flow.connected.pipe(takeUntilDestroyed()).subscribe((provider) => {
      if (provider === 'google') this.returned.set(true);
    });
    effect(() => {
      if (!this.returned() || this.store.status() !== 'ready') return;
      untracked(() => {
        this.returned.set(false);
        const newest = this.picked()[0];
        if (!newest) return;
        if (this.readable()[0]?.id === newest.id) this.select(newest.id);
        else
          this.wrongKind.set(
            $localize`${newest.name}:name: isn't a Google Doc. Only Docs can be imported.`
          );
      });
    });
  }

  /** What the file is, when it was chosen for this project. */
  mimeType(): string | null {
    return this.picked().find((f) => f.id === this.file()?.id)?.mimeType ?? null;
  }

  select(id: string): void {
    this.wrongKind.set(null);
    const file = this.options().find((f) => f.id === id);
    this.file.set(file ? { id: file.id, name: file.name } : null);
  }
}
