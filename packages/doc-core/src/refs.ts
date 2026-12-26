// References that point outside a document, for archive import and export (CONTRACTS C48).
//
// Import: Markdown from other tools links to files next to it (`![](images/a.png)`, `[Plan](../Plan.md)`, Obsidian's
// `[[Plan]]`). C2 drops relative hrefs, so `markdownToDocWithRefs` collects them instead: each becomes a placeholder,
// `arxtic-import:<n>` (an image's `fileId`, or a link's `href`), listed with its target for the caller to resolve.
//
// Export: an archive writes a document's images and links to other documents of the archive as relative paths, so
// other tools follow them; `docToMarkdown(doc, {paths})` writes the paths the caller gives.
//
// Both are module state set around one synchronous parse or serialize (the parser calls the node specs' own hooks),
// so nothing else can run in between.

/** A placeholder's prefix: `arxtic-import:<n>`. C2 allows the `arxtic-*:` schemes, so it survives the parse. */
export const IMPORT_REF_PREFIX = 'arxtic-import:';

/** The most references one document collects; past it, relative links and images are dropped as C2 drops them. */
export const MAX_IMPORT_REFS = 10_000;

/** The longest target kept (a longer one is dropped as C2 drops a relative href). */
export const MAX_IMPORT_REF_LENGTH = 2048;

/** A reference the import found: an image or a link to a relative target, or an Obsidian `[[wikilink]]` (by name). */
export interface ImportRef {
  /** `arxtic-import:<n>`: where it is in the document (an image's `fileId`, a link's `href`). */
  ref: string;
  kind: 'image' | 'link';
  /** The target as written: a relative path or URL (`../a%20b/c.md#x`), or a wikilink's name (`Plan#Goals`). */
  target: string;
  /** An Obsidian wikilink (`[[Plan]]`, `![[a.png]]`): its target is a name, found anywhere in the archive. */
  wiki?: boolean;
}

/** Paths an export writes instead of IDs (C48): each already relative to the document and URL-encoded. */
export interface ExportPaths {
  /** File ID → path, for images (`![alt](path)`). */
  files?: Readonly<Record<string, string>>;
  /** Document ID → path, for links to documents (`[text](arxtic-document:<id>)` becomes `[text](path)`). */
  documents?: Readonly<Record<string, string>>;
}

let collecting: ImportRef[] | null = null;
let writing: ExportPaths | null = null;

// eslint-disable-next-line no-control-regex
const CONTROL = /[\u0000-\u001F\u007F-\u009F]/;
const SCHEME = /^[A-Za-z][A-Za-z0-9+.-]*:/;

/** Whether `href` is a relative target: no scheme, not a `#fragment`, not `//host` (that has a host). */
export function isRelativeTarget(href: unknown): href is string {
  if (typeof href !== 'string') return false;
  const h = href.trim();
  return (
    h.length > 0 && h.length <= MAX_IMPORT_REF_LENGTH && !CONTROL.test(h) && !SCHEME.test(h) && !h.startsWith('#') && !h.startsWith('//')
  );
}

/** While collecting, registers a relative target and returns its placeholder; otherwise (or when full) null. */
export function importRef(href: unknown, kind: ImportRef['kind'], wiki = false): string | null {
  if (!collecting || collecting.length >= MAX_IMPORT_REFS) return null;
  if (typeof href !== 'string') return null;
  if (wiki ? !href.trim() || href.length > MAX_IMPORT_REF_LENGTH || CONTROL.test(href) : !isRelativeTarget(href)) return null;
  const ref = `${IMPORT_REF_PREFIX}${collecting.length}`;
  collecting.push(wiki ? { ref, kind, target: href.trim(), wiki: true } : { ref, kind, target: href.trim() });
  return ref;
}

/** Runs `fn` (a synchronous parse) collecting the relative references it meets. */
export function withImportRefs<T>(fn: () => T): { result: T; refs: ImportRef[] } {
  const previous = collecting;
  const refs: ImportRef[] = [];
  collecting = refs;
  try {
    return { result: fn(), refs };
  } finally {
    collecting = previous;
  }
}

/** The path an export writes for a file or a document, when it gives one. */
export function exportPath(kind: 'file' | 'document', id: unknown): string | undefined {
  if (!writing || typeof id !== 'string') return undefined;
  const map = kind === 'file' ? writing.files : writing.documents;
  const path = map && Object.prototype.hasOwnProperty.call(map, id) ? map[id] : undefined;
  return typeof path === 'string' && path && !CONTROL.test(path) ? path : undefined;
}

/** Runs `fn` (a synchronous serialize) writing these paths. */
export function withExportPaths<T>(paths: ExportPaths | undefined, fn: () => T): T {
  if (!paths) return fn();
  const previous = writing;
  writing = paths;
  try {
    return fn();
  } finally {
    writing = previous;
  }
}

/**
 * A path as a Markdown link destination: in `<...>` when it holds spaces, parentheses or angle brackets (only angle
 * brackets and backslashes need care there), so it reads back unchanged.
 */
export function markdownDestination(path: string): string {
  if (!/[\s()<>\\]/.test(path)) return path;
  return `<${path.replace(/\\/g, '\\\\').replace(/</g, '%3C').replace(/>/g, '%3E')}>`;
}
