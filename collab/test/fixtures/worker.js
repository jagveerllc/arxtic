// A conversion worker for the pool's tests: same protocol as src/convert/worker.ts, with tasks that misbehave.
import { parentPort } from 'node:worker_threads';

const tasks = {
  echo: (...args) => args,
  spin: (ms) => {
    const end = Date.now() + ms;
    while (Date.now() < end) {
      // busy: a conversion stuck on crafted input
    }
    return 'done';
  },
  fail: () => {
    const e = new Error('bad input');
    e.name = 'InvalidMarkdownError';
    throw e;
  },
  crash: () => {
    setTimeout(() => {
      throw new Error('worker crashed');
    });
    return new Promise(() => {});
  },
  exit: () => process.exit(3),
};

parentPort.on('message', async (req) => {
  try {
    const value = await tasks[req.task](...req.args);
    parentPort.postMessage({ type: 'result', id: req.id, ok: true, value });
  } catch (e) {
    parentPort.postMessage({ type: 'result', id: req.id, ok: false, error: { name: e.name, message: e.message } });
  }
});

parentPort.postMessage({ type: 'ready' });
