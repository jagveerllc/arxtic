import { testCitation, testEdit, testSuggestion } from '@/features/editor/live-sections/testing';
import {
  authorLabel,
  citationHref,
  citedSources,
  reasonLabel,
  resolvedLabel,
} from './suggestion-text';

describe('suggestion text', () => {
  it('says why an edit was flagged, also for reasons it doesn’t know', () => {
    expect(reasonLabel('UnsupportedNumber')).toContain('figure');
    expect(reasonLabel('UnsupportedLink')).toContain('link');
    expect(reasonLabel('HiddenCharacters')).toContain('characters');
    expect(reasonLabel('NoCitation')).toContain('No source');
    expect(reasonLabel('SourcesDisagree')).toContain('disagree');
    expect(reasonLabel('SomethingNew')).toBe('Something new.');
  });

  it('names who suggested it', () => {
    expect(authorLabel(testSuggestion(), 'Pricing')).toBe('Live section · Pricing');
    expect(
      authorLabel(
        testSuggestion({ author: { kind: 'Agent', userId: 'u', name: 'Claude (Ada’s agent)' } }),
        null
      )
    ).toBe('Claude (Ada’s agent)');
  });

  it('links citations only to web addresses', () => {
    expect(citationHref(testCitation())).toBe('https://acme.example/pricing');
    expect(citationHref(testCitation({ url: 'javascript:alert(1)' }))).toBeNull();
    expect(citationHref(testCitation({ url: 'data:text/html,<script>' }))).toBeNull();
    expect(citationHref(testCitation({ url: 'not a url' }))).toBeNull();
    expect(citationHref(testCitation({ url: null }))).toBeNull();
  });

  it('lists a source once, with each quote from it once', () => {
    const [found, missing, ...others] = citedSources([
      testEdit({ citations: [testCitation({ quote: 'Pro $20/mo' })] }),
      testEdit({
        citations: [
          testCitation({ quote: 'Pro $20/mo' }),
          testCitation({ quote: '| Team | $29 |' }),
          testCitation({ quote: 'Not there', verified: false }),
        ],
      }),
    ]);
    expect(found!.quotes).toEqual(['Pro $20/mo', 'Team | $29']);
    expect(missing!.quotes).toEqual(['Not there']);
    expect(others).toEqual([]);
  });
});

describe('resolvedLabel', () => {
  it("calls a person's own suggestion they rejected withdrawn, and says what was done to others", () => {
    const author = { kind: 'Person' as const, userId: 'u1', name: 'Ada' };
    const rejectedBy = (id: string) =>
      testSuggestion({ author, status: 'Rejected', resolvedBy: { id, name: 'Someone' } });
    expect(resolvedLabel(rejectedBy('u1'), 'reject')).toBe('Withdrawn');
    expect(resolvedLabel(rejectedBy('u2'), 'reject')).toBe('Rejected');
    expect(resolvedLabel(testSuggestion({ status: 'Accepted' }), 'accept')).toBe('Accepted');
    expect(resolvedLabel(testSuggestion({ status: 'PartiallyAccepted' }), 'reject')).toBe(
      'Rejected'
    );
  });
});

describe('reasonLabel', () => {
  it('says the deletion, scope and section reasons in words (C25)', () => {
    expect(reasonLabel('CumulativeDeletion')).toContain('since someone last reviewed');
    expect(reasonLabel('OutsideScope')).toContain('outside');
    expect(reasonLabel('SectionNode')).toContain('live section');
    expect(reasonLabel('SomethingNew')).toBe('Something new.');
  });
});
