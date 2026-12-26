import { describe, expect, it } from 'vitest';
import { createLogger, errorFields } from '../../src/log.js';

function lines(level: Parameters<typeof createLogger>[0], use: (log: ReturnType<typeof createLogger>) => void): Record<string, unknown>[] {
  const written: string[] = [];
  use(createLogger(level, (line) => written.push(line)));
  return written.map((line) => {
    expect(line.endsWith('\n') && !line.slice(0, -1).includes('\n'), 'one object per line').toBe(true);
    return JSON.parse(line) as Record<string, unknown>;
  });
}

describe('the log', () => {
  it('says how serious a line is as log services name it', () => {
    const written = lines('info', (log) => {
      log.debug('left out');
      log.info('stored', { documentId: 'd1' });
      log.warn('tried again');
      log.error('broken', errorFields(new Error('two\nlines')));
    });
    expect(written.map((l) => [l['severity'], l['message']])).toEqual([['INFO', 'stored'], ['WARNING', 'tried again'], ['ERROR', 'broken']]);
    expect(written[0]).toMatchObject({ documentId: 'd1', time: expect.any(String) as string });
    expect(written[2]).toMatchObject({ error: { message: 'two\nlines' } });
  });

  it("keeps a line's own time, severity and message whatever its fields are", () => {
    const loop: Record<string, unknown> = {};
    loop['self'] = loop;
    const written = lines('info', (log) => {
      log.error('broken', { message: 'theirs', severity: 'INFO', time: 'never' });
      log.info('odd', loop);
    });
    expect(written[0]).toMatchObject({ severity: 'ERROR', message: 'broken' });
    expect(written[0]!['time']).not.toBe('never');
    expect(written[1]).toMatchObject({ message: 'odd', note: 'fields could not be serialized' });
  });
});
