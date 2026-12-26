import type { ConnectFailureReason } from '@/api/sources';
import { connectResultMessage } from './providers';

describe('connectResultMessage', () => {
  it('says the account is connected', () => {
    expect(connectResultMessage('google', 'connected', null)).toEqual({
      level: 'success',
      text: 'Google connected.',
    });
    expect(connectResultMessage('nonsense', 'connected', null)).toEqual({
      level: 'success',
      text: 'Account connected.',
    });
  });

  it('has its own words for every reason the callback can give', () => {
    const reasons: ConnectFailureReason[] = [
      'invalid_state',
      'forbidden',
      'denied',
      'token_exchange_failed',
      'not_configured',
      'pending_approval',
    ];
    const texts = reasons.map((reason) => connectResultMessage('github', 'error', reason)!.text);

    expect(new Set(texts).size).toBe(reasons.length);
    for (const [i, text] of texts.entries()) {
      expect(text).not.toContain(reasons[i]);
    }
    expect(connectResultMessage('github', 'error', 'pending_approval')!.level).toBe('warning');
    expect(connectResultMessage('google', 'error', 'denied')).toEqual({
      level: 'warning',
      text: "Google didn't give access, so nothing was connected.",
    });
  });

  it('never repeats an unknown reason or provider from the URL', () => {
    const message = connectResultMessage('<b>evil</b>', 'error', '<img src=x onerror=alert(1)>')!;

    expect(message).toEqual({ level: 'error', text: "The account couldn't be connected." });
  });

  it('ignores a URL without a result', () => {
    expect(connectResultMessage('google', null, null)).toBeNull();
    expect(connectResultMessage('google', 'maybe', null)).toBeNull();
  });
});
