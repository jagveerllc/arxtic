import { afterEach, describe, expect, it } from 'vitest';
import { ConversionError, ConversionPool } from '../../src/convert/pool.js';
import { createLogger } from '../../src/log.js';

const script = new URL('../fixtures/worker.js', import.meta.url);
const log = createLogger('error', () => undefined);
let pool: ConversionPool | null = null;
const make = (size: number, timeoutMs: number, maxQueue?: number) => (pool = new ConversionPool({ script, size, timeoutMs, log, maxQueue }));

afterEach(async () => {
  await pool?.close();
  pool = null;
});

const failure = (p: Promise<unknown>) => p.then(() => null, (e: unknown) => e as ConversionError);

describe('conversion pool', () => {
  it('runs tasks in workers', async () => {
    const p = make(2, 5000);
    await expect(Promise.all([p.run('echo', [1, 'a']), p.run('echo', [{ b: [2] }])])).resolves.toEqual([[1, 'a'], [{ b: [2] }]]);
  });

  it('stops a task past the time limit without blocking the others, and replaces its worker', async () => {
    const p = make(2, 300);
    const started = Date.now();
    const slow = failure(p.run('spin', [5000]));
    await expect(p.run('echo', ['meanwhile'])).resolves.toEqual(['meanwhile']);
    expect(Date.now() - started).toBeLessThan(2000);
    const error = await slow;
    expect(error).toBeInstanceOf(ConversionError);
    expect(error!.kind).toBe('timeout');
    expect(Date.now() - started).toBeLessThan(4000);
    // Both workers serve again (the stopped one was replaced).
    await expect(Promise.all([p.run('echo', [1]), p.run('echo', [2]), p.run('spin', [10])])).resolves.toEqual([[1], [2], 'done']);
  });

  it('reports what a task threw, with its error name', async () => {
    const p = make(1, 5000);
    const error = await failure(p.run('fail', []));
    expect(error).toMatchObject({ kind: 'failed', message: 'bad input', workerErrorName: 'InvalidMarkdownError' });
    await expect(p.run('echo', ['still fine'])).resolves.toEqual(['still fine']);
  });

  it('fails only the task whose worker crashed or exited', async () => {
    const p = make(1, 5000);
    expect((await failure(p.run('crash', [])))!.kind).toBe('failed');
    expect((await failure(p.run('exit', [])))!.kind).toBe('failed');
    await expect(p.run('echo', ['recovered'])).resolves.toEqual(['recovered']);
  });

  it('refuses work past its queue, and everything once closed', async () => {
    const p = make(1, 5000, 1);
    await p.run('echo', ['started']);
    const running = p.run('spin', [300]);
    const queued = p.run('echo', ['queued']);
    expect((await failure(p.run('echo', ['too many'])))!.kind).toBe('busy');
    await expect(running).resolves.toBe('done');
    await expect(queued).resolves.toEqual(['queued']);
    await p.close();
    expect((await failure(p.run('echo', [])))!.kind).toBe('closed');
  });
});
