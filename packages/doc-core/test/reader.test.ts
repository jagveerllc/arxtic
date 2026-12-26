// C18.2 and C21: what View access and public pages receive. The invariants run over every corpus document: the
// Markdown corpus, suggest-mode patches of every kind (and their partial resolves), hand-built suggestions, and all
// of them again with comment threads laid over them.
import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import {
  acceptedView,
  addCommentMark,
  buildProjection,
  isPublicHref,
  publicView,
  readerView,
  renderHash,
  writeNodeToYDoc,
  yDocToNode,
  type Projection,
} from '../src/index.js';
import { FILE, OTHER, RICH, USER, allCorpora, suggestionCorpus } from './corpora.js';
import { SECTION, doc, find, rangeOf, schema, stateOf } from './helpers.js';

const corpora = allCorpora();
const cases = corpora.map((c) => [c.name, c] as const);

/** What a reader must never receive: suggestion marks, `suggestion` attributes, comment marks. */
function leaks(d: PMNode): string[] {
  const out: string[] = [];
  const check = (n: PMNode) => {
    if (n.attrs['suggestion'] != null) out.push(`${n.type.name} suggestion attribute`);
    for (const m of n.marks) if (['suggestionInsert', 'suggestionDelete', 'comment'].includes(m.type.name)) out.push(`${m.type.name} mark`);
  };
  check(d);
  d.descendants((n) => {
    check(n);
    return true;
  });
  return out;
}

/** The parts of a projection that describe what a reader sees (not the full state's hash, suggestions or threads). */
const readable = (p: Projection) => ({
  outline: p.outline,
  sections: p.sections,
  blocks: p.blocks.map((b) => ({ ...b, pendingSuggestionIds: [] })),
  wordCount: p.wordCount,
  mentions: p.mentions,
  files: p.files,
});

describe('readerView: the invariants (C18.2)', () => {
  it('runs over a corpus that has suggestions and comments in it', () => {
    expect(corpora.length).toBeGreaterThan(200);
    expect(corpora.filter((c) => buildProjection(c.doc).suggestions.length).length).toBeGreaterThan(40);
    expect(corpora.filter((c) => buildProjection(c.doc).threads.length).length).toBeGreaterThan(100);
  });

  it.each(cases)('%s: no suggestion mark or attribute, no comment mark; idempotent; the accepted projection', (_name, c) => {
    const view = readerView(c.doc);
    view.check();
    expect(leaks(view)).toEqual([]);
    expect(readerView(view)).toBe(view);
    expect(readerView(view).eq(readerView(c.doc))).toBe(true);
    const reader = buildProjection(view);
    expect(readable(reader)).toEqual(readable(buildProjection(c.doc)));
    expect(reader.suggestions).toEqual([]);
    expect(reader.threads).toEqual([]);
    // The reader view is the accepted view, less comments.
    expect(readable(buildProjection(acceptedView(c.doc)))).toEqual(readable(reader));
  });

  it.each(cases)('%s: a Yjs round trip of the reader view is the reader view', (_name, c) => {
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, readerView(c.doc));
    expect(yDocToNode(ydoc).eq(readerView(c.doc))).toBe(true);
  });

  it('returns the document itself when there is nothing to hide', () => {
    const d = doc(RICH);
    expect(readerView(d)).toBe(d);
  });

  it('keeps block IDs, live sections and mentions', () => {
    const d = doc(RICH);
    const view = readerView(suggestionCorpus()[0]!.doc);
    expect(buildProjection(view).blocks.map((b) => b.id)).toEqual(buildProjection(d).blocks.map((b) => b.id));
    expect(buildProjection(view).sections).toEqual(buildProjection(d).sections);
    expect(find(view, (n) => n.type.name === 'mention').node.attrs).toMatchObject({ id: USER, label: 'Ann' });
  });
});

describe('publicView (C21)', () => {
  const d = doc(RICH);
  const pub = publicView(d);

  const json = JSON.stringify(pub.toJSON());
  const hrefs = (n: PMNode) => {
    const out: string[] = [];
    n.descendants((c) => {
      for (const m of c.marks) if (m.type.name === 'link') out.push(String(m.attrs['href']));
      return true;
    });
    return out;
  };

  it('turns mentions into their text, with no user or document ID', () => {
    expect(json).not.toContain(USER);
    expect(json).not.toContain(OTHER);
    expect(json).not.toContain('"mention"');
    expect(buildProjection(pub).blocks[1]!.text).toContain('Intro by @Ann, see pricing and @the plan.');
  });

  it('turns arxtic-* links into their text, and keeps http, mailto and #fragment links', () => {
    const withLinks = doc(
      `[web](https://example.com) [mail](mailto:a@example.com) [frag](#pricing) [doc](arxtic-document:${OTHER}) [file](arxtic-file:${FILE}) [x](ARXTIC-USER:${USER})`,
    );
    expect(hrefs(withLinks)).toHaveLength(6);
    expect(hrefs(publicView(withLinks))).toEqual(['https://example.com', 'mailto:a@example.com', '#pricing']);
    expect(buildProjection(publicView(withLinks)).blocks[0]!.text).toBe('web mail frag doc file x');
  });

  it('drops links whose href is not allowed, even in content that skipped repairDoc', () => {
    const p = doc('Click here please.');
    const r = rangeOf(p, 'b1', 'here');
    const forged = stateOf(p).tr.addMark(r.from, r.to, schema.marks['link']!.create({ href: 'javascript:alert(1)' })).doc;
    expect(hrefs(publicView(forged))).toEqual([]);
    expect(isPublicHref('javascript:alert(1)')).toBe(false);
    expect(isPublicHref('//evil.example')).toBe(false);
    expect(isPublicHref('#ok')).toBe(true);
  });

  it('keeps image file IDs for the API to map, and the reader view otherwise', () => {
    expect(find(pub, (n) => n.type.name === 'image').node.attrs['fileId']).toBe(FILE);
    expect(buildProjection(pub).files).toEqual([FILE]);
    expect(buildProjection(pub).sections).toEqual(buildProjection(d).sections);
  });

  it.each(cases)('%s: no suggestion, comment, mention or arxtic-* link reaches a public page', (_name, c) => {
    const view = publicView(c.doc);
    view.check();
    expect(leaks(view)).toEqual([]);
    // (Text may say anything; nodes and attributes are what could point into the workspace.)
    const nodes: string[] = [];
    view.descendants((n) => {
      nodes.push(n.type.name, JSON.stringify(n.attrs), ...n.marks.map((m) => JSON.stringify(m.attrs)));
      return true;
    });
    expect(nodes.join('\n')).not.toMatch(/^mention$|arxtic-/m);
    expect(hrefs(view).every((h) => isPublicHref(h))).toBe(true);
    expect(publicView(view).eq(view)).toBe(true);
  });
});

describe('renderHash (C21)', () => {
  it('is unchanged by pending suggestions and comments', () => {
    let checked = 0;
    for (const c of corpora) {
      if (!c.base) continue;
      expect(renderHash(c.doc), c.name).toBe(renderHash(c.base));
      checked++;
    }
    expect(checked).toBeGreaterThan(20);
  });

  it('changes with anything a reader can see, and is stable through Yjs', () => {
    const d = doc(RICH);
    const hash = renderHash(d);
    expect(hash).toMatch(/^[0-9a-f]{64}$/);
    const r = rangeOf(d, 'b2', 'Intro');
    expect(renderHash(stateOf(d).tr.insertText('An ', r.from).doc)).not.toBe(hash);
    expect(renderHash(stateOf(d).tr.addMark(r.from, r.to, schema.marks['bold']!.create()).doc)).not.toBe(hash);
    const commented = stateOf(d).apply(addCommentMark(stateOf(d), 'd0c00001-1111-4c3a-8d7e-000000000001', r.from, r.to)).doc;
    expect(renderHash(commented)).toBe(hash);
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, commented);
    expect(renderHash(yDocToNode(ydoc))).toBe(hash);
    // A section's content counts too.
    const section = find(d, (n) => n.type.name === 'liveSection' && n.attrs['sectionId'] === SECTION);
    expect(renderHash(stateOf(d).tr.insertText('x', section.pos + 2).doc)).not.toBe(hash);
  });
});
