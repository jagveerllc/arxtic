const VISITS_KEY = 'arxtic.visits';
const KEPT = 200;

/**
 * Notes that a document or public page is open now, and says when it last was; call it when it opens and when it is left.
 * Only this browser remembers, the last {@link KEPT} of them.
 */
export function visit(page: string, window: Window | null): number | null {
  try {
    const seen = new Map<string, number>(
      JSON.parse(window?.localStorage.getItem(VISITS_KEY) ?? '[]')
    );
    const last = seen.get(page);
    seen.delete(page);
    seen.set(page, Date.now());
    window?.localStorage.setItem(VISITS_KEY, JSON.stringify([...seen].slice(-KEPT)));
    return typeof last === 'number' ? last : null;
  } catch {
    return null; // Storage can be unavailable; then nothing is marked.
  }
}
