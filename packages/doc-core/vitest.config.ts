import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    include: ['test/**/*.test.ts'],
    // One shared, modest machine: a couple of workers is plenty.
    pool: 'threads',
    maxWorkers: 2,
    // CI runs this next to the .NET and image builds on 8 vCPUs, where the large-input tests (a second or two
    // alone) can take several times as long: the default 5 s would fail them for being slow, not wrong.
    testTimeout: 30_000,
  },
});
