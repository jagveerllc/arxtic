import type {} from './extensions/commands';
import type { Injector, Type } from '@angular/core';
import { Editor, Node, type AnyExtension } from '@tiptap/core';
import { Collaboration } from '@tiptap/extension-collaboration';
import { CollaborationCaret } from '@tiptap/extension-collaboration-caret';
import { Dropcursor, Gapcursor, Placeholder } from '@tiptap/extensions';
import { AngularNodeViewRenderer, type AngularNodeViewComponent } from 'ngx-tiptap';
import { arxticExtensions } from '@arxtic/doc-core';
import type { CollabSession } from './collab/collab-session';
import { RemoteCaretFix } from './collab/remote-caret-fix';
import { CommentHighlights, type CommentHighlightsOptions } from './comments/comment-highlights';
import { CodeHighlight } from './extensions/code-highlight';
import { followingDragHandle } from './extensions/drag-handle';
import { EmojiSuggestion, type EmojiItem } from './extensions/emoji';
import { AcceptedCopy } from './accepted-view';
import { FindReplace } from './extensions/find-replace';
import { ImmediateFocus } from './extensions/focus';
import { PlainTyping, ReadOnlyGuard } from './extensions/guards';
import { ImageUpload, type UploadedImage } from './extensions/image-upload';
import { withMentionSuggestion, type MentionItem } from './extensions/mention';
import { SLASH_ITEMS, SlashCommand, type SlashItem } from './extensions/slash-command';
import { SuggestingMode, type SuggestingModeOptions } from './extensions/suggesting-mode';
import type { SuggestionMenu } from './menus/suggestion-menu';
import { SectionEmbedViewComponent } from './embeds/section-embed-view';
import { LiveSectionViewComponent } from './live-sections/live-section-view';
import {
  CalloutViewComponent,
  DetailsViewComponent,
  detailsContentView,
} from './node-views/container-views';
import { ImageViewComponent } from './node-views/image-view';
import { MermaidViewComponent } from './node-views/mermaid-view';
import { WhiteboardViewComponent } from './node-views/whiteboard-view';

export interface EditorSetup {
  session: CollabSession;
  /**
   * Edit or Suggest access (not View, Comment or a trashed document): the editing tools are added. The editor itself starts
   * read-only; the page turns editing on once the document has synced.
   */
  editable: boolean;
  /** For the Angular node views: the page's injector, so they reach its services (the image cache). */
  injector: Injector;
  uploadImage: (file: File) => Promise<UploadedImage>;
  mentionItems: (query: string, signal?: AbortSignal) => MentionItem[] | Promise<MentionItem[]>;
  pickImage: () => void;
  menus: {
    slash: SuggestionMenu<SlashItem>;
    mention: SuggestionMenu<MentionItem>;
    emoji: SuggestionMenu<EmojiItem>;
  };
  /** The slash menu's items now. */
  slashItems?: () => SlashItem[];
  /** More extensions from the page (its keyboard shortcuts). */
  extensions?: AnyExtension[];
  /** The reader sees the accepted view (Viewers): Find and copying skip what pending suggestions insert. */
  acceptedView?: () => boolean;
  /** Which comment threads are highlighted, and which is current (the page's comments). */
  comments?: CommentHighlightsOptions;
  /** Suggesting mode: the person's suggestion while they suggest, and what to say when a change can't be one. */
  suggesting?: SuggestingModeOptions;
}

/** The node views, by node name. */
const NODE_VIEWS: Record<string, Type<AngularNodeViewComponent>> = {
  mermaid: MermaidViewComponent,
  whiteboard: WhiteboardViewComponent,
  image: ImageViewComponent,
  callout: CalloutViewComponent,
  details: DetailsViewComponent,
  liveSection: LiveSectionViewComponent,
  sectionEmbed: SectionEmbedViewComponent,
};

/** doc-core's schema extensions with the SPA's node views and the `@` suggestion. The schema itself is unchanged. */
export function documentExtensions(
  setup: Pick<EditorSetup, 'injector' | 'editable' | 'mentionItems' | 'menus'>
): AnyExtension[] {
  return arxticExtensions().map((extension) => {
    const view = NODE_VIEWS[extension.name];
    if (view) {
      return (extension as Node).extend({
        // State attributes are bound inside each component from node(); never `attrs`, which keeps stale values.
        addNodeView: () => AngularNodeViewRenderer(view, { injector: setup.injector }),
      });
    }
    if (extension.name === 'detailsContent') {
      return (extension as Node).extend({ addNodeView: () => detailsContentView });
    }
    if (extension.name === 'mention' && setup.editable) {
      return withMentionSuggestion(extension, {
        items: setup.mentionItems,
        render: () => setup.menus.mention.render(),
      });
    }
    return extension;
  });
}

/** A caret or selection colour: only `#rrggbb` (it goes into a style), else none. */
export function caretColor(user: Record<string, unknown>): string | null {
  const color = user['color'];
  return typeof color === 'string' && /^#[0-9a-f]{6}$/i.test(color) ? color : null;
}

/** A person's selection, in their colour; none for read-only users or a colour that isn't `#rrggbb`. */
export function selectionFor(user: Record<string, unknown>): Record<string, string> {
  const color = caretColor(user);
  return user['readOnly'] === true || !color
    ? {}
    : { style: `background-color: ${color}33`, class: 'collaboration-carets__selection' };
}

/** Carets and selections of people who write in the document only (read-only users never have a caret, CONTRACTS C6). */
export function caretFor(user: Record<string, unknown>): HTMLElement {
  const caret = document.createElement('span');
  caret.classList.add('collaboration-carets__caret');
  if (user['readOnly'] === true) {
    caret.hidden = true;
    return caret;
  }
  const color = caretColor(user) ?? 'transparent';
  caret.style.borderColor = color;
  const label = document.createElement('span');
  label.classList.add('collaboration-carets__label');
  label.style.backgroundColor = color;
  label.textContent = typeof user['name'] === 'string' ? user['name'] : '';
  caret.append(label);
  return caret;
}

/**
 * The document editor: doc-core's schema (CONTRACTS C3), collaboration on the session's Y.Doc with carets and the
 * caret fix, and, for editors, the menus, image uploads and drag handle. Read-only editors get none of the
 * editing tools, and their own changes never reach the document (`ReadOnlyGuard`).
 */
export function createDocumentEditor(setup: EditorSetup): Editor {
  const { session, editable } = setup;
  const extensions: AnyExtension[] = [
    ...documentExtensions(setup),
    Collaboration.configure({ document: session.ydoc, provider: session.provider }),
    RemoteCaretFix.configure({ document: session.ydoc }),
    // `extend`, not `configure`: configure deep-merges the default `{name: null, color: null}` into `user`, and this
    // connection announces only `readOnly`. The collab service sets everyone's ID, name and colour from their token.
    CollaborationCaret.extend({
      addOptions() {
        return {
          ...this.parent!(),
          provider: session.provider,
          user: session.awarenessUser,
          render: caretFor,
          selectionRender: selectionFor,
        };
      },
    }),
    Dropcursor.configure({ class: 'editor-dropcursor', width: 2 }),
    Gapcursor,
    PlainTyping,
    ReadOnlyGuard,
    FindReplace.configure({ acceptedView: setup.acceptedView ?? (() => false) }),
    AcceptedCopy.configure({ acceptedView: setup.acceptedView ?? (() => false) }),
    CodeHighlight,
    CommentHighlights.configure(setup.comments ?? {}),
    // Focus at once, not in the next frame: keys typed right after a focus() are otherwise lost.
    ImmediateFocus,
    ...(setup.extensions ?? []),
  ];
  if (editable) {
    extensions.push(
      Placeholder.configure({
        placeholder: ({ node }) =>
          node.type.name === 'heading'
            ? $localize`Heading`
            : $localize`Type / for a live section and other blocks, @ to mention`,
        includeChildren: false,
      }),
      ImageUpload.configure({ upload: setup.uploadImage }),
      SlashCommand.configure({
        items: setup.slashItems ?? (() => SLASH_ITEMS),
        pickImage: setup.pickImage,
        render: () => setup.menus.slash.render(),
      }),
      EmojiSuggestion.configure({ render: () => setup.menus.emoji.render() }),
      ...followingDragHandle(),
      SuggestingMode.configure(setup.suggesting ?? {})
    );
  }
  return new Editor({
    // Until the first sync the local copy is empty: nothing may be added to it (CollabSession.loaded).
    editable: false,
    extensions,
    editorProps: {
      attributes: {
        class: 'editor-content',
        'aria-label': $localize`Document`,
        'aria-multiline': 'true',
        role: 'textbox',
        ...(editable ? {} : { 'aria-readonly': 'true' }),
        spellcheck: 'true',
      },
    },
  });
}
