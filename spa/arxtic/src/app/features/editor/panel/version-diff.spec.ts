import { TestBed } from '@angular/core/testing';
import type { DocDiff, DocDiffBlock } from '@arxtic/doc-core';
import { diffRows, VersionDiffComponent } from './version-diff';

let nextId = 0;
function block(
  status: DocDiffBlock['status'],
  text: string,
  overrides: Partial<DocDiffBlock> = {}
): DocDiffBlock {
  return {
    id: `b${++nextId}`,
    type: 'paragraph',
    status,
    moved: false,
    sectionId: null,
    ...(status === 'added' ? {} : { before: text }),
    ...(status === 'removed' ? {} : { after: text }),
    ...overrides,
  };
}

function diff(blocks: DocDiffBlock[]): DocDiff {
  return {
    blocks,
    added: blocks.filter((b) => b.status === 'added').length,
    removed: blocks.filter((b) => b.status === 'removed').length,
    edited: blocks.filter((b) => b.status === 'edited').length,
    moved: blocks.filter((b) => b.moved).length,
  };
}

const unchanged = (n: number) =>
  Array.from({ length: n }, (_, i) => block('unchanged', `same ${i + 1}`));

function render(value: DocDiff) {
  const fixture = TestBed.createComponent(VersionDiffComponent);
  fixture.componentRef.setInput('diff', value);
  fixture.detectChanges();
  const element = fixture.nativeElement as HTMLElement;
  const summary = () =>
    Array.from(element.querySelectorAll('[data-testid="diff-summary"] span')).map((span) =>
      span.textContent!.trim()
    );
  const folds = () => Array.from(element.querySelectorAll<HTMLButtonElement>('.editor-diff-fold'));
  return { fixture, element, summary, folds };
}

describe('diffRows', () => {
  it('keeps every block when everything changed, and folds everything when nothing did', () => {
    const changed = [block('added', 'a'), block('edited', 'b'), block('removed', 'c')];
    expect(diffRows(diff(changed)).map((r) => r.kind)).toEqual(['block', 'block', 'block']);

    const rows = diffRows(diff(unchanged(4)));
    expect(rows).toHaveLength(1);
    expect(rows[0]).toEqual({ kind: 'unchanged', blocks: expect.any(Array) });
    expect(rows[0]!.kind === 'unchanged' && rows[0].blocks.length).toBe(4);
  });

  it('treats a moved block as a change, and keeps the context it is given on each side', () => {
    const blocks = [...unchanged(3), block('unchanged', 'moved', { moved: true }), ...unchanged(3)];
    const shape = (context?: number) =>
      diffRows(diff(blocks), context).map((r) =>
        r.kind === 'unchanged' ? `fold:${r.blocks.length}` : r.block.after
      );
    expect(shape()).toEqual(['fold:2', 'same 3', 'moved', 'same 1', 'fold:2']);
    expect(shape(0)).toEqual(['fold:3', 'moved', 'fold:3']);
    expect(shape(3)).toEqual(['same 1', 'same 2', 'same 3', 'moved', 'same 1', 'same 2', 'same 3']);
  });

  it('never folds a change at either end, and keeps two nearby changes in one stretch', () => {
    const blocks = [
      block('added', 'first'),
      ...unchanged(1),
      block('removed', 'third'),
      ...unchanged(3),
      block('edited', 'last'),
    ];
    expect(
      diffRows(diff(blocks)).map((r) =>
        r.kind === 'unchanged' ? `fold:${r.blocks.length}` : r.block.status
      )
    ).toEqual(['added', 'unchanged', 'removed', 'unchanged', 'fold:1', 'unchanged', 'edited']);
  });
});

describe('VersionDiffComponent', () => {
  beforeEach(() => TestBed.configureTestingModule({ imports: [VersionDiffComponent] }));

  it('says when nothing changed', () => {
    const view = render(diff(unchanged(2)));
    expect(view.summary()).toEqual(['No changes.']);
    expect(view.folds().map((b) => b.textContent!.trim())).toEqual(['2 unchanged blocks']);
  });

  it('counts what changed, leaving out the kinds of change that did not happen', () => {
    const view = render(
      diff([block('added', 'new'), block('removed', 'old'), block('added', 'more')])
    );
    expect(view.summary()).toEqual(['2 added', '1 removed']);

    const all = render(
      diff([block('edited', 'x'), block('unchanged', 'y', { moved: true }), block('removed', 'z')])
    );
    expect(all.summary()).toEqual(['1 removed', '1 edited', '1 moved']);
  });

  it('shows added and removed blocks whole, and an edit word by word, all as text', () => {
    const edited = block('edited', '', {
      before: 'Price is $15.',
      after: 'Price is $20.',
      words: [
        { op: 'equal', text: 'Price is ' },
        { op: 'delete', text: '$15.' },
        { op: 'insert', text: '$20.' },
      ],
    });
    const view = render(
      diff([block('added', '<b>New</b> text'), edited, block('removed', 'Gone')])
    );
    const added = view.element.querySelector('[data-testid="diff-added"]')!;
    expect(added.querySelector('ins')!.textContent).toBe('<b>New</b> text');
    expect(added.querySelector('b')).toBeNull();
    expect(view.element.querySelector('[data-testid="diff-removed"] del')!.textContent).toBe(
      'Gone'
    );
    const words = view.element.querySelector('[data-testid="diff-edited"] pre')!;
    expect(words.querySelector('del')!.textContent).toBe('$15.');
    expect(words.querySelector('ins')!.textContent).toBe('$20.');
    expect(words.textContent).toBe('Price is $15.$20.');
  });

  it('labels each change with its block type, and says when a block moved', () => {
    const view = render(
      diff([
        block('added', '# Title', { type: 'heading' }),
        block('edited', 'x', { type: 'taskList' }),
        block('removed', 'y', { type: 'someFutureBlock' }),
        block('unchanged', 'z', { moved: true }),
        block('edited', 'w', { moved: true, type: 'table' }),
      ])
    );
    const labels = Array.from(view.element.querySelectorAll('.editor-diff-label')).map((l) =>
      l.textContent!.replace(/\s+/g, ' ').trim()
    );
    expect(labels).toEqual([
      'Heading added',
      'Checklist edited',
      'Block removed',
      'Paragraph · moved',
      'Table edited · moved',
    ]);
  });

  it('opens a folded run on click, and folds it again for another diff', async () => {
    const first = diff([...unchanged(4), block('added', 'new')]);
    const view = render(first);
    expect(view.folds().map((b) => b.textContent!.trim())).toEqual(['3 unchanged blocks']);
    expect(view.element.textContent).not.toContain('same 1');

    view.folds()[0]!.click();
    view.fixture.detectChanges();
    expect(view.folds()).toHaveLength(0);
    expect(view.element.textContent).toContain('same 1');
    expect(view.element.querySelectorAll('[data-status="unchanged"]')).toHaveLength(4);

    view.fixture.componentRef.setInput('diff', diff([...unchanged(2), block('removed', 'old')]));
    view.fixture.detectChanges();
    expect(view.folds().map((b) => b.textContent!.trim())).toEqual(['1 unchanged block']);
  });

  it('draws a whiteboard as it was and as it is, instead of its numbers', () => {
    const board = (...words: string[]) => {
      const items = words.map((t, i) => ({
        id: `t${i}`,
        k: 'text',
        c: 'ink',
        z: 2,
        x: 0,
        y: 0,
        t,
      }));
      return `\`\`\`whiteboard\n${JSON.stringify({ v: 1, h: 900, items })}\n\`\`\``;
    };
    const { element } = render(
      diff([
        block('edited', '', {
          type: 'whiteboard',
          before: board('Plan'),
          after: board('Plan', 'Do'),
        }),
        block('removed', board('Old'), { type: 'whiteboard' }),
      ])
    );
    const drawings = Array.from(element.querySelectorAll('app-whiteboard-drawing svg'));
    expect(drawings.map((svg) => svg.textContent)).toEqual(['Plan', 'PlanDo', 'Old']);
    expect(Array.from(element.querySelectorAll('figcaption')).map((c) => c.textContent)).toEqual([
      'Before',
      'After',
    ]);
    expect(element.textContent).not.toContain('"items"');
  });
});
