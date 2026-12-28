// PostgreSQL text and jsonb cannot hold NUL or unpaired UTF-16 surrogates. Refuse them before a shared
// change goes live, since a single invalid character would also prevent everyone else's edits from saving.
const LONE_SURROGATE = /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/;
const invalid = (s: string) => s.includes('\0') || LONE_SURROGATE.test(s);

/** Whether an object has a `__proto__` key, which decoding sets as its prototype. */
const hasPrototypeKey = (v: object) => Object.hasOwn(v, '__proto__') || ![Object.prototype, null].includes(Object.getPrototypeOf(v) as object | null);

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
      if (hasPrototypeKey(v)) return true;
      for (const [k, x] of Object.entries(v)) {
        if (invalid(k)) return true;
        stack.push(x);
      }
    }
  }
  return false;
}

/** Whether a decoded value is one that JSON has (or undefined): not a BigInt, bytes, NaN or an infinity. */
export function isJson(value: unknown): boolean {
  const stack = [value];
  while (stack.length) {
    const v = stack.pop();
    if (v === null || v === undefined || typeof v === 'string' || typeof v === 'boolean' || Number.isFinite(v)) continue;
    if (typeof v !== 'object' || ArrayBuffer.isView(v)) return false;
    for (const x of Array.isArray(v) ? v : Object.values(v)) stack.push(x);
  }
  return true;
}
