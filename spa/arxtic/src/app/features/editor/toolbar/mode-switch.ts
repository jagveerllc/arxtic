import {
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { EditorIconComponent, type IconName } from '../icons';
import { MenuKeysDirective } from '@jagveerllc/platform/ui';

/** How someone works on the document (C20): changing it, suggesting changes, or reading it as accepted. */
export type EditorMode = 'editing' | 'suggesting' | 'viewing';

interface ModeInfo {
  id: EditorMode;
  label: string;
  hint: string;
  icon: IconName;
}

export const MODES: readonly ModeInfo[] = [
  {
    id: 'editing',
    label: $localize`Editing`,
    hint: $localize`Change the document directly`,
    icon: 'edit',
  },
  {
    id: 'suggesting',
    label: $localize`Suggesting`,
    hint: $localize`Your changes become suggestions for review`,
    icon: 'suggest',
  },
  {
    id: 'viewing',
    label: $localize`Viewing`,
    hint: $localize`Read the accepted version, without changing it`,
    icon: 'eye',
  },
];

/**
 * The Editing / Suggesting / Viewing switch in the editor's top bar, without Editing for people who can only suggest. A
 * menu button with radio items: arrow keys move, Enter or Space chooses, Escape closes and gives the focus back. On wider screens the
 * menu opens under the button; on phones, where the button sits anywhere along the bar after the title, it opens
 * under the top bar, across it, so it never runs past the screen's edge. A phone opens documents for reading: there,
 * Edit (or Suggest) takes the switch's place until the person asks to change the document.
 */
@Component({
  selector: 'app-mode-switch',
  standalone: true,
  imports: [EditorIconComponent, MenuKeysDirective],
  host: { class: 'sm:relative' },
  template: `
    @if (mode() === 'viewing') {
      <button
        type="button"
        class="btn btn-secondary btn-sm sm:hidden"
        [disabled]="busy()"
        (click)="write()"
        data-testid="mode-edit"
      >
        <app-editor-icon [name]="canEdit() ? 'edit' : 'suggest'" />
        {{ canEdit() ? text.edit : text.suggest }}
      </button>
    }
    <button
      #opener
      type="button"
      class="btn btn-ghost btn-sm editor-mode-button"
      [class.max-sm:hidden]="mode() === 'viewing'"
      [class.is-suggesting]="mode() === 'suggesting'"
      aria-haspopup="menu"
      [attr.aria-expanded]="open()"
      [attr.aria-label]="text.mode(current().label)"
      [disabled]="busy()"
      (click)="open.set(!open())"
      data-testid="mode-switch"
    >
      <app-editor-icon [name]="current().icon" />
      <span class="hidden sm:inline">{{ current().label }}</span>
      <app-editor-icon name="down" />
    </button>
    @if (open()) {
      <div class="fixed inset-0 z-40" (click)="open.set(false)" aria-hidden="true"></div>
      <div
        class="menu top-full right-4 left-4 mt-1 sm:right-0 sm:left-auto sm:w-72"
        role="menu"
        i18n-aria-label
        aria-label="Mode"
        [appMenuKeys]="opener"
        (closeMenu)="open.set(false)"
      >
        @for (m of modes(); track m.id) {
          <button
            type="button"
            role="menuitemradio"
            class="menu-item items-start"
            [attr.aria-checked]="mode() === m.id"
            (click)="choose(m.id)"
            [attr.data-testid]="'mode-' + m.id"
          >
            <app-editor-icon [name]="m.icon" />
            <span class="flex min-w-0 flex-col">
              <span class="font-medium text-fg">{{ m.label }}</span>
              <span class="text-[12px] text-fg-3">{{ m.hint }}</span>
            </span>
            @if (mode() === m.id) {
              <span class="ml-auto text-accent-fg" aria-hidden="true">✓</span>
            }
          </button>
        }
      </div>
    }
  `,
})
export class ModeSwitchComponent {
  /** Words the template chooses between. */
  readonly text = {
    edit: $localize`Edit`,
    suggest: $localize`Suggest`,
    mode: (mode: string) => $localize`Mode: ${mode}:mode:`,
  };
  private readonly injector = inject(Injector);
  private readonly opener = viewChild.required<ElementRef<HTMLButtonElement>>('opener');
  readonly mode = input.required<EditorMode>();
  /** Without it, the person can only suggest. */
  readonly canEdit = input(true);
  /** Switching is on its way (Suggesting asks the API for the person's suggestion first). */
  readonly busy = input(false);
  readonly changed = output<EditorMode>();

  readonly modes = computed(() => MODES.filter((m) => m.id !== 'editing' || this.canEdit()));
  readonly open = signal(false);

  current(): ModeInfo {
    return MODES.find((m) => m.id === this.mode()) ?? MODES[0]!;
  }

  /** The switch comes back in the button's place, and takes its focus. */
  write(): void {
    this.choose(this.canEdit() ? 'editing' : 'suggesting');
    afterNextRender(() => this.opener().nativeElement.focus(), { injector: this.injector });
  }

  choose(mode: EditorMode): void {
    this.open.set(false);
    if (mode !== this.mode()) this.changed.emit(mode);
  }
}
