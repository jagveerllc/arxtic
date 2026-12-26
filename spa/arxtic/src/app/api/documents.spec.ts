import { DOCX_TYPE, importWarnings, isWordFile, snippetParts } from './documents';

describe('snippetParts', () => {
  it('splits a snippet into plain and highlighted runs', () => {
    expect(snippetParts('Starter is <mark>$15</mark> a month, Pro <mark>$40</mark>')).toEqual([
      { text: 'Starter is ', mark: false },
      { text: '$15', mark: true },
      { text: ' a month, Pro ', mark: false },
      { text: '$40', mark: true },
    ]);
  });

  it('decodes entities into text', () => {
    expect(snippetParts('R&amp;D &lt;b&gt; &quot;x&quot; &#39;y&#39; &#x2014;')).toEqual([
      { text: 'R&D <b> "x" \'y\' —', mark: false },
    ]);
  });

  it('keeps nothing but text from any other markup', () => {
    const parts = snippetParts(
      '<img src=x onerror=alert(1)>a<script>alert(2)</script><MARK>b</MARK><a href="javascript:x">c</a><b'
    );

    expect(parts).toEqual([
      { text: 'aalert(2)', mark: false },
      { text: 'b', mark: true },
      { text: 'c', mark: false },
    ]);
    // Rendered with interpolation, an encoded tag stays text too.
    expect(snippetParts('&lt;script&gt;')).toEqual([{ text: '<script>', mark: false }]);
  });

  it('handles empty and unclosed snippets', () => {
    expect(snippetParts('')).toEqual([]);
    expect(snippetParts(null)).toEqual([]);
    expect(snippetParts('<mark>open')).toEqual([{ text: 'open', mark: true }]);
    expect(snippetParts('&#0; &#99999999; &bogus;')).toEqual([
      { text: '&#0; &#99999999; &bogus;', mark: false },
    ]);
  });
});

describe('Word files', () => {
  it('are recognized by their name or type', () => {
    expect(isWordFile({ name: 'Plan.DOCX', type: '' })).toBe(true);
    expect(isWordFile({ name: 'upload', type: DOCX_TYPE })).toBe(true);
    expect(isWordFile({ name: 'notes.md', type: 'text/markdown' })).toBe(false);
    expect(isWordFile({ name: 'old.doc', type: 'application/msword' })).toBe(false);
  });

  it('turn import warnings into one message, at most three of them', () => {
    expect(importWarnings(undefined)).toBeNull();
    expect(importWarnings([])).toBeNull();
    expect(importWarnings(['An EMF image was left out.'])).toBe('An EMF image was left out.');
    expect(importWarnings(['a', 'b', 'c', 'd', 'e'])).toBe('a b c (and 2 more)');
  });
});
