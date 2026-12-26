import {
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { EDITOR_EDITABLE } from './editable';
import { AngularNodeViewComponent } from 'ngx-tiptap';
import { blockSuggestion } from '@arxtic/doc-core';
import { ImageCache } from './image-cache';

/** The narrowest an image can be made, in pixels. */
export const MIN_IMAGE_WIDTH = 80;
const KEY_STEP = 40;

/**
 * `image {fileId, alt, width}`: the uploaded file, from a signed URL (C22; `ImageCache`). A URL that stops loading
 * (it expired while the image waited to be shown again) is signed again once.
 * Editors get alt text and a resize handle (drag it, or focus it and use the arrow keys) while the image is selected.
 * State attributes are bound from `node()` here, not through ngx-tiptap's `attrs`.
 */
@Component({
  selector: 'app-image-view',
  standalone: true,
  host: {
    class: 'editor-node editor-node-image',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-id]': 'blockId()',
  },
  template: `
    <figure
      #frame
      class="editor-image"
      contenteditable="false"
      [class.is-selected]="selected()"
      [style.width]="displayWidth()"
      data-testid="image"
    >
      @if (url(); as src) {
        <img
          [src]="src"
          [alt]="alt()"
          draggable="false"
          (error)="onImageError()"
          data-testid="image-img"
        />
      } @else if (failed()) {
        <div i18n class="editor-image-missing" role="img" [attr.aria-label]="alt() || text.image">
          This image can't be shown.
        </div>
      } @else {
        <div
          class="editor-image-loading skeleton"
          role="img"
          [attr.aria-label]="text.loading(alt() || text.image)"
        ></div>
      }
      @if (editable() && selected()) {
        <button
          type="button"
          class="editor-image-handle"
          i18n-aria-label
          aria-label="Resize image (left and right arrow keys)"
          (pointerdown)="startResize($event)"
          (keydown)="resizeByKey($event)"
          data-testid="image-resize"
        ></button>
        <figcaption class="editor-image-alt">
          <label i18n class="sr-only" [for]="altId">Alt text</label>
          <input
            class="input h-8 text-[13px]"
            [id]="altId"
            i18n-placeholder
            placeholder="Describe the image (alt text)"
            maxlength="300"
            [value]="alt()"
            (change)="setAlt($any($event.target).value)"
            (keydown.enter)="setAlt($any($event.target).value)"
          />
        </figcaption>
      }
    </figure>
  `,
})
export class ImageViewComponent extends AngularNodeViewComponent {
  /** Words the template chooses between. */
  readonly text = {
    image: $localize`Image`,
    loading: (name: string) => $localize`Loading ${name}:name:`,
  };
  private readonly cache = inject(ImageCache);
  private readonly frame = viewChild.required<ElementRef<HTMLElement>>('frame');

  readonly altId = `image-alt-${Math.random().toString(36).slice(2)}`;
  readonly fileId = computed(() => {
    const id = this.node().attrs['fileId'];
    return typeof id === 'string' ? id : null;
  });
  readonly alt = computed(() => {
    const alt = this.node().attrs['alt'];
    return typeof alt === 'string' ? alt : '';
  });
  readonly width = computed(() => {
    const width = this.node().attrs['width'];
    return typeof width === 'number' && width > 0 ? width : null;
  });
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });
  /** Follows the page (the first sync, a switch to read-only); without the page, the editor's setting. */
  readonly editable = computed(() => this.editableNow?.() ?? this.editor().isEditable);

  readonly url = signal<string | null>(null);
  readonly failed = signal(false);
  /** The URL was signed again after it failed to load: a second failure is final. */
  private refreshed = false;
  private load = 0;
  /** The width while the handle is being dragged. */
  private readonly dragWidth = signal<number | null>(null);
  readonly displayWidth = computed(() => {
    const width = this.dragWidth() ?? this.width();
    return width ? `${width}px` : null;
  });

  constructor() {
    super();
    effect(() => {
      const fileId = this.fileId();
      const load = ++this.load;
      this.url.set(null);
      this.failed.set(false);
      this.refreshed = false;
      if (!fileId) {
        this.failed.set(true);
        return;
      }
      this.cache.url(fileId).then(
        (url) => load === this.load && this.url.set(url),
        () => load === this.load && this.failed.set(true)
      );
    });
    inject(DestroyRef).onDestroy(() => this.load++);
  }

  /** The image didn't load: sign its URL again, once. */
  onImageError(): void {
    const fileId = this.fileId();
    if (!fileId || this.refreshed) {
      this.url.set(null);
      this.failed.set(true);
      return;
    }
    this.refreshed = true;
    const load = this.load;
    this.cache.refresh(fileId).then(
      (url) => load === this.load && this.url.set(url),
      () => {
        if (load !== this.load) return;
        this.url.set(null);
        this.failed.set(true);
      }
    );
  }

  setAlt(value: string): void {
    const alt = value.trim();
    if (alt !== this.alt()) {
      this.updateAttributes()({ alt: alt || null });
    }
  }

  startResize(event: PointerEvent): void {
    event.preventDefault();
    const frame = this.frame().nativeElement;
    const startX = event.clientX;
    const startWidth = frame.getBoundingClientRect().width;
    const max = this.maxWidth();
    const move = (e: PointerEvent) =>
      this.dragWidth.set(clampWidth(startWidth + e.clientX - startX, max));
    const end = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', end);
      window.removeEventListener('pointercancel', end);
      const width = this.dragWidth();
      this.dragWidth.set(null);
      if (width !== null) this.setWidth(width);
    };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', end);
    window.addEventListener('pointercancel', end);
  }

  resizeByKey(event: KeyboardEvent): void {
    if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
    event.preventDefault();
    event.stopPropagation();
    const current = this.width() ?? this.frame().nativeElement.getBoundingClientRect().width;
    this.setWidth(
      clampWidth(current + (event.key === 'ArrowRight' ? KEY_STEP : -KEY_STEP), this.maxWidth())
    );
  }

  private setWidth(width: number): void {
    const max = this.maxWidth();
    // Full width is stored as no width, so the image follows the page on every screen.
    const value = width >= max - 1 ? null : Math.round(width);
    if (value !== this.width()) {
      this.updateAttributes()({ width: value });
    }
  }

  private maxWidth(): number {
    const parent = this.frame().nativeElement.parentElement?.parentElement;
    return Math.max(MIN_IMAGE_WIDTH, parent?.getBoundingClientRect().width || 2000);
  }
}

export function clampWidth(width: number, max: number): number {
  return Math.min(Math.max(width, MIN_IMAGE_WIDTH), max);
}
