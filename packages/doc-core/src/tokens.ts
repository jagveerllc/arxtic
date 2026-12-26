// Word tokens (C3) and the alignment of lists and table rows.
import { diffArrays } from 'diff';

/**
 * C3 word tokens: words (letters, digits, marks and `_`, with inner apostrophes or hyphens, as in "don't" and
 * "e-mail"), runs of whitespace, and single punctuation characters.
 */
const WORD = /\s+|[\p{L}\p{N}\p{M}_]+(?:['’-][\p{L}\p{N}\p{M}_]+)*|[^\s]/gu;

/**
 * jsdiff's `maxEditLength` for word diffs and alignments: past this many changes (a wholesale rewrite) the diff
 * gives up and the caller replaces the whole text or pairs by position. Without it a 5,000-word rewrite took
 * almost 10 s.
 */
export const MAX_EDIT_LENGTH = 1000;

export function wordTokens(text: string): string[] {
  return text.match(WORD) ?? [];
}

/** Dice similarity of two texts' word tokens (whitespace left out): 1 for the same words, 0 for none shared. */
export function similarity(a: string, b: string): number {
  const words = (s: string) => wordTokens(s.toLowerCase()).filter((t) => t.trim());
  const wa = words(a);
  const wb = words(b);
  if (!wa.length && !wb.length) return 1;
  if (!wa.length || !wb.length) return 0;
  const counts = new Map<string, number>();
  for (const w of wa) counts.set(w, (counts.get(w) ?? 0) + 1);
  let common = 0;
  for (const w of wb) {
    const n = counts.get(w) ?? 0;
    if (n > 0) {
      common++;
      counts.set(w, n - 1);
    }
  }
  return (2 * common) / (wa.length + wb.length);
}

/** One step of an alignment: an old item kept (and maybe edited), an old item removed, or a new item added. */
export type AlignStep = { old: number; new: number } | { old: number; new?: undefined } | { old?: undefined; new: number };

/** Items this similar or more pair up as an edit rather than a removal plus an addition. */
const PAIR_THRESHOLD = 0.5;
/** Gaps larger than this pair up by position instead of by best similarity. */
const MAX_DP_CELLS = 10_000;

/**
 * Aligns two lists of item texts: items with the same text anchor the alignment (longest common
 * subsequence); between anchors, items pair up in order by best total similarity, and the rest are removed or
 * added. In each gap removals come before additions, so applying the steps from the end never empties a
 * container.
 */
export function alignItems(oldTexts: string[], newTexts: string[]): AlignStep[] {
  const steps: AlignStep[] = [];
  let i = 0;
  let j = 0;
  let olds: number[] = [];
  let news: number[] = [];
  const flush = () => {
    steps.push(...pairRun(olds, news, oldTexts, newTexts));
    olds = [];
    news = [];
  };
  // Past MAX_EDIT_LENGTH the whole list is one gap, paired by similarity (or by position, when large).
  const diff = diffArrays(oldTexts, newTexts, { maxEditLength: MAX_EDIT_LENGTH }) ?? [
    { value: oldTexts, count: oldTexts.length, removed: true, added: false },
    { value: newTexts, count: newTexts.length, removed: false, added: true },
  ];
  for (const part of diff) {
    const n = part.count ?? part.value.length;
    if (part.removed) for (let k = 0; k < n; k++) olds.push(i++);
    else if (part.added) for (let k = 0; k < n; k++) news.push(j++);
    else {
      flush();
      for (let k = 0; k < n; k++) steps.push({ old: i++, new: j++ });
    }
  }
  flush();
  return steps;
}

/** Pairs old and new items of one gap in order, maximizing total similarity (removals before additions). */
function pairRun(olds: number[], news: number[], oldTexts: string[], newTexts: string[]): AlignStep[] {
  const n = olds.length;
  const m = news.length;
  if (!n || !m) return [...olds.map((o) => ({ old: o })), ...news.map((nw) => ({ new: nw }))];
  const sim = (a: number, b: number) => similarity(oldTexts[olds[a]!]!, newTexts[news[b]!]!);
  let pairs: [number, number][] = [];
  if (n * m > MAX_DP_CELLS) {
    for (let k = 0; k < Math.min(n, m); k++) if (sim(k, k) >= PAIR_THRESHOLD) pairs.push([k, k]);
  } else {
    // score[a][b]: best total similarity pairing the first a olds with the first b news.
    const score = Array.from({ length: n + 1 }, () => new Float64Array(m + 1));
    for (let a = 1; a <= n; a++) {
      for (let b = 1; b <= m; b++) {
        const s = sim(a - 1, b - 1);
        score[a]![b] = Math.max(score[a - 1]![b]!, score[a]![b - 1]!, s >= PAIR_THRESHOLD ? score[a - 1]![b - 1]! + s : 0);
      }
    }
    // Walking back, a tie leaves the later new item unpaired, so an old item pairs with the earliest match.
    for (let a = n, b = m; a > 0 && b > 0; ) {
      const s = sim(a - 1, b - 1);
      if (score[a]![b] === score[a]![b - 1]) b--;
      else if (s >= PAIR_THRESHOLD && score[a]![b] === score[a - 1]![b - 1]! + s) {
        pairs.push([a - 1, b - 1]);
        a--;
        b--;
      } else a--;
    }
    pairs = pairs.reverse();
  }
  // Emit in order: before each pair, the unpaired olds (removals) and then the unpaired news (additions).
  const out: AlignStep[] = [];
  let a = 0;
  let b = 0;
  for (const [pa, pb] of [...pairs, [n, m] as [number, number]]) {
    for (; a < pa; a++) out.push({ old: olds[a]! });
    for (; b < pb; b++) out.push({ new: news[b]! });
    if (pa < n && pb < m) {
      out.push({ old: olds[pa]!, new: news[pb]! });
      a = pa + 1;
      b = pb + 1;
    }
  }
  return out;
}
