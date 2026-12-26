import { region } from '@jagveerllc/platform/i18n';

/** How many there are of something, in the reader's language. */
export const counted = {
  changes: (n: number) => (n === 1 ? $localize`1 change` : $localize`${n}:count: changes`),
  changesWaiting: (n: number) =>
    n === 1 ? $localize`1 change waiting` : $localize`${n}:count: changes waiting`,
  documents: (n: number) => (n === 1 ? $localize`1 document` : $localize`${n}:count: documents`),
  files: (n: number) => (n === 1 ? $localize`1 file` : $localize`${n}:count: files`),
  images: (n: number) => (n === 1 ? $localize`1 image` : $localize`${n}:count: images`),
  liveSections: (n: number) =>
    n === 1 ? $localize`1 live section` : $localize`${n}:count: live sections`,
  open: (n: number) => $localize`${n}:count: open`,
  sections: (n: number) => (n === 1 ? $localize`1 section` : $localize`${n}:count: sections`),
  sources: (n: number) => (n === 1 ? $localize`1 source` : $localize`${n}:count: sources`),
  words: (n: number) => (n === 1 ? $localize`1 word` : $localize`${n}:count: words`),
};

/** "Google Drive, Notion and Slack", or with `disjunction` "Google Drive, Notion or Slack". */
export function listOf(
  names: readonly string[],
  type: Intl.ListFormatType = 'conjunction'
): string {
  return new Intl.ListFormat(region().locale ?? 'en-GB', { type }).format(names);
}

/** A label inside a sentence: "Every day" becomes "every day", and "API key" stays. */
export function inSentence(label: string): string {
  return /^\p{Lu}[\p{Ll} ]/u.test(label) ? label.charAt(0).toLowerCase() + label.slice(1) : label;
}
