import { visit } from './visits';

describe('visit', () => {
  beforeEach(() => localStorage.clear());

  it('says when a page was open last, and keeps the newest', () => {
    vi.spyOn(Date, 'now').mockReturnValue(1000);
    expect(visit('a', window)).toBeNull();
    vi.spyOn(Date, 'now').mockReturnValue(2000);
    expect(visit('a', window)).toBe(1000);
    for (let i = 0; i < 200; i++) visit(`page ${i}`, window);
    expect(visit('a', window), 'two hundred others came after it').toBeNull();
    vi.restoreAllMocks();
  });

  it('marks nothing without storage, or with something else in it', () => {
    expect(visit('a', null)).toBeNull();
    localStorage.setItem('arxtic.visits', '{');
    expect(visit('a', window)).toBeNull();
  });
});
