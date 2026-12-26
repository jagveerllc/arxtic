// @ts-check
// The shape of JSON values (CONTRACTS C41.4): the stub's tests compare its answers with the fixtures the backend
// tests read, so the two can't drift apart silently.

/**
 * A value's shape: `string`, `number`, `boolean`, `null`, `[<shape of the first element>]` (or `[]`), or an object of
 * shapes with its keys sorted.
 * @param {unknown} value
 * @returns {unknown}
 */
export function shapeOf(value) {
  if (value === null) return 'null';
  if (Array.isArray(value)) return value.length === 0 ? [] : [shapeOf(value[0])];
  if (typeof value === 'object') {
    return Object.fromEntries(
      Object.keys(/** @type {object} */ (value))
        .sort()
        .map((key) => [key, shapeOf(/** @type {Record<string, unknown>} */ (value)[key])]),
    );
  }
  return typeof value;
}
