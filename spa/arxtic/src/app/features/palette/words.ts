import { language } from '@jagveerllc/platform/i18n';
import { paletteShortcuts, type ShortcutGroup } from '@jagveerllc/platform/palette';

/**
 * The words that the search box finds a page or an action by besides its label. In another language that is its English
 * name too: the key, `new-document` as "new document".
 */
export function withEnglish(key: string, keywords = ''): string {
  return language() === 'en' ? keywords : `${keywords} ${key.replace(/-/g, ' ')}`.trim();
}

export const shortcuts = (): readonly ShortcutGroup[] => [
  ...paletteShortcuts(),
  {
    title: $localize`Writing`,
    shortcuts: [
      { label: $localize`Blocks: headings, lists, tables, live sections`, chords: ['/'] },
      { label: $localize`Mention a person or a document`, chords: ['@'] },
      { label: $localize`Emoji`, chords: [':'] },
      { label: $localize`Bold`, chords: ['Mod+B'] },
      { label: $localize`Italic`, chords: ['Mod+I'] },
      { label: $localize`Underline`, chords: ['Mod+U'] },
      { label: $localize`Strikethrough`, chords: ['Mod+Shift+S'] },
      { label: $localize`Inline code`, chords: ['Mod+E'] },
      { label: $localize`Highlight`, chords: ['Mod+Shift+H'] },
      {
        label: $localize`Link`,
        chords: ['Mod+K'],
        note: $localize`To search from the text, press Alt+F10 first, then Mod+K.`,
      },
      { label: $localize`Heading 1`, chords: ['Mod+Alt+1'] },
      { label: $localize`Heading 2`, chords: ['Mod+Alt+2'] },
      { label: $localize`Heading 3`, chords: ['Mod+Alt+3'] },
      { label: $localize`Bulleted list`, chords: ['Mod+Shift+8'] },
      { label: $localize`Numbered list`, chords: ['Mod+Shift+7'] },
      { label: $localize`Task list`, chords: ['Mod+Shift+9'] },
      { label: $localize`Quote`, chords: ['Mod+Shift+B'] },
      { label: $localize`Code block`, chords: ['Mod+Alt+C'] },
      { label: $localize`Line break`, chords: ['Shift+Enter'] },
      { label: $localize`Undo`, chords: ['Mod+Z'] },
      { label: $localize`Redo`, chords: ['Mod+Shift+Z', 'Mod+Y'] },
    ],
  },
  {
    title: $localize`In a document`,
    shortcuts: [
      { label: $localize`Find and replace`, chords: ['Mod+F'] },
      { label: $localize`Comment on the selection`, chords: ['Mod+Alt+M'] },
      { label: $localize`Move to the toolbar`, chords: ['Alt+F10'] },
      { label: $localize`Send a comment or an assistant request`, chords: ['Mod+Enter'] },
    ],
  },
];
