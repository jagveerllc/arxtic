// A conversion worker thread: loads doc-core once, then runs one task at a time for the pool.
import { parentPort } from 'node:worker_threads';
import { TASKS, type TaskName } from './tasks.js';

interface Request {
  id: number;
  task: TaskName;
  args: unknown[];
}

const port = parentPort;
if (!port) throw new Error('worker.js runs as a worker thread');

port.on('message', async (req: Request) => {
  try {
    const fn = TASKS[req.task] as (...args: unknown[]) => unknown;
    if (typeof fn !== 'function') throw new TypeError(`Unknown task ${String(req.task)}`);
    // A task may return a promise (the DOCX conversions); one task runs at a time, so awaiting it here is safe.
    port.postMessage({ type: 'result', id: req.id, ok: true, value: await fn(...req.args) });
  } catch (e) {
    const err = e instanceof Error ? e : new Error(String(e));
    port.postMessage({ type: 'result', id: req.id, ok: false, error: { name: err.name, message: err.message } });
  }
});

port.postMessage({ type: 'ready' });
