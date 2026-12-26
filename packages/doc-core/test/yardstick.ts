import { markdownToDoc } from '../src/index.js';
import { longMarkdown } from './long-document.js';

export const yardstickMarkdown = longMarkdown(5);
export const recordedYardstickMs = 3;

/** Five-page Markdown import, as in budgets.test. Calibrate on the same machine as the timed operation. */
export function scaledBudget(ms: number): number {
  markdownToDoc(yardstickMarkdown);
  const samples = Array.from({ length: 7 }, () => {
    const start = performance.now();
    markdownToDoc(yardstickMarkdown);
    return performance.now() - start;
  });
  const median = samples.sort((a, b) => a - b)[3]!;
  return ms * Math.max(1, median / recordedYardstickMs);
}
