// A small worker_threads pool for conversions (CONTRACTS C7: import, export and markdownToDoc run off the event
// loop with a time limit), so one large or crafted document can't stall every open document. A task that runs
// past the limit has its worker terminated and replaced; a worker that crashes or runs out of memory fails only
// its own task.
import { Worker, type ResourceLimits, type Transferable } from 'node:worker_threads';
import { errorFields, type Logger } from '../log.js';

export type ConversionErrorKind = 'timeout' | 'memory' | 'failed' | 'busy' | 'closed';

/** Each worker's heap (C7 "Conversion memory"; the chart's memory limit counts it per conversion thread). */
export const WORKER_HEAP_MB = 256;
export const WORKER_YOUNG_HEAP_MB = 32;

export class ConversionError extends Error {
  constructor(
    readonly kind: ConversionErrorKind,
    message: string,
    /** The error's name inside the worker (for example InvalidMarkdownError), when it threw one. */
    readonly workerErrorName?: string,
  ) {
    super(message);
    this.name = 'ConversionError';
  }
}

export interface PoolOptions {
  script: URL;
  size: number;
  timeoutMs: number;
  log: Logger;
  /** Tasks waiting for a worker before new ones are refused (ConversionError busy). */
  maxQueue?: number;
  resourceLimits?: ResourceLimits;
}

interface Job {
  task: string;
  args: unknown[];
  transfer: Transferable[];
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
}

interface Slot {
  worker: Worker;
  ready: boolean;
  job: Job | null;
  jobId: number;
  timer: NodeJS.Timeout | null;
}

type WorkerMessage =
  | { type: 'ready' }
  | { type: 'result'; id: number; ok: true; value: unknown }
  | { type: 'result'; id: number; ok: false; error: { name: string; message: string } };

/** A worker that keeps failing to start is retried after this long, not in a tight loop. */
const RESPAWN_DELAY_MS = 1000;

export class ConversionPool {
  private readonly slots = new Set<Slot>();
  private readonly queue: Job[] = [];
  private nextJobId = 1;
  private closed = false;
  private startFailures = 0;

  constructor(private readonly opts: PoolOptions) {
    for (let i = 0; i < opts.size; i++) this.spawn();
  }

  /** Runs a task in a worker. Rejects with ConversionError (timeout, failed, busy or closed). */
  run<T>(task: string, args: unknown[], transfer: Transferable[] = []): Promise<T> {
    if (this.closed) return Promise.reject(new ConversionError('closed', 'The service is shutting down.'));
    if (this.queue.length >= (this.opts.maxQueue ?? 100)) {
      return Promise.reject(new ConversionError('busy', 'Too many conversions are waiting; try again shortly.'));
    }
    return new Promise<T>((resolve, reject) => {
      this.queue.push({ task, args, transfer, resolve: resolve as (v: unknown) => void, reject });
      this.dispatch();
    });
  }

  async close(): Promise<void> {
    this.closed = true;
    for (const job of this.queue.splice(0)) job.reject(new ConversionError('closed', 'The service is shutting down.'));
    await Promise.all([...this.slots].map((s) => this.retire(s, new ConversionError('closed', 'The service is shutting down.'))));
  }

  private spawn(): void {
    if (this.closed) return;
    const worker = new Worker(this.opts.script, {
      resourceLimits: this.opts.resourceLimits ?? { maxOldGenerationSizeMb: WORKER_HEAP_MB, maxYoungGenerationSizeMb: WORKER_YOUNG_HEAP_MB },
    });
    const slot: Slot = { worker, ready: false, job: null, jobId: 0, timer: null };
    this.slots.add(slot);
    worker.on('message', (msg: WorkerMessage) => this.onMessage(slot, msg));
    worker.on('error', (e) => {
      const outOfMemory = (e as { code?: string }).code === 'ERR_WORKER_OUT_OF_MEMORY';
      this.opts.log.warn(outOfMemory ? 'a conversion ran out of memory; its worker was stopped' : 'a conversion worker failed', errorFields(e));
      const error = outOfMemory
        ? new ConversionError('memory', 'The document is too large to convert.')
        : new ConversionError('failed', `The conversion failed: ${e.message}`);
      void this.retire(slot, error, !slot.ready && !outOfMemory);
    });
    worker.on('exit', (code) => {
      if (this.slots.has(slot)) {
        this.opts.log.warn('a conversion worker exited', { code });
        void this.retire(slot, new ConversionError('failed', 'The conversion failed: its worker stopped.'), !slot.ready);
      }
    });
  }

  private onMessage(slot: Slot, msg: WorkerMessage): void {
    if (msg.type === 'ready') {
      slot.ready = true;
      this.startFailures = 0;
      this.dispatch();
      return;
    }
    if (!slot.job || msg.id !== slot.jobId) return;
    const job = slot.job;
    this.release(slot);
    if (msg.ok) job.resolve(msg.value);
    else job.reject(new ConversionError('failed', msg.error.message, msg.error.name));
    this.dispatch();
  }

  private dispatch(): void {
    for (const slot of this.slots) {
      if (!this.queue.length) return;
      if (!slot.ready || slot.job) continue;
      const job = this.queue.shift()!;
      slot.job = job;
      slot.jobId = this.nextJobId++;
      // The limit counts the task itself, not the wait for a worker or its start-up.
      slot.timer = setTimeout(() => {
        this.opts.log.warn('a conversion took too long; its worker was stopped', { task: job.task, timeoutMs: this.opts.timeoutMs });
        void this.retire(slot, new ConversionError('timeout', `The conversion took longer than ${this.opts.timeoutMs / 1000} s.`));
      }, this.opts.timeoutMs);
      try {
        slot.worker.postMessage({ id: slot.jobId, task: job.task, args: job.args }, job.transfer);
      } catch (e) {
        this.release(slot);
        job.reject(new ConversionError('failed', `The conversion couldn't start: ${(e as Error).message}`));
      }
    }
  }

  private release(slot: Slot): void {
    if (slot.timer) clearTimeout(slot.timer);
    slot.timer = null;
    slot.job = null;
  }

  /** Stops a worker, fails its task, and starts a replacement (unless the pool is closed). */
  private async retire(slot: Slot, reason: ConversionError, failedToStart = false): Promise<void> {
    if (!this.slots.delete(slot)) return;
    const job = slot.job;
    this.release(slot);
    job?.reject(reason);
    await slot.worker.terminate().catch(() => undefined);
    if (this.closed) return;
    if (failedToStart) {
      this.startFailures++;
      if (this.startFailures >= this.opts.size * 3) {
        // Workers can't start at all (a broken install): fail what's waiting rather than queue forever.
        for (const waiting of this.queue.splice(0)) waiting.reject(new ConversionError('failed', 'Conversion workers can\'t start.'));
      }
      setTimeout(() => this.spawn(), RESPAWN_DELAY_MS).unref();
    } else {
      this.spawn();
    }
  }
}
