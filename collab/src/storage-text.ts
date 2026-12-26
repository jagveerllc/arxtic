// PostgreSQL text and jsonb cannot hold NUL or unpaired UTF-16 surrogates. Refuse them before a shared
// change goes live, since a single invalid character would also prevent everyone else's edits from saving.
const LONE_SURROGATE = /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/;
const invalid = (s: string) => s.includes('\0') || LONE_SURROGATE.test(s);

/** Inspect decoded Yjs or JSON values, including keys. Avoid recursion and spreading large arrays. */
export function malformedText(value: unknown): boolean {
  if (typeof value === 'string') return invalid(value);
  const stack = [value];
  while (stack.length) {
    const v = stack.pop();
    if (typeof v === 'string') {
      if (invalid(v)) return true;
    } else if (Array.isArray(v)) {
      for (const x of v) stack.push(x);
    } else if (v && typeof v === 'object' && !ArrayBuffer.isView(v)) {
      for (const [k, x] of Object.entries(v)) {
        if (invalid(k)) return true;
        stack.push(x);
      }
    }
  }
  return false;
}
