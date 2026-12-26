// Generates Arxtic.Tests/Fixtures/doc-core-large-deletion.json from the real doc-core (packages/doc-core/dist): direct
// patches of a live section, each with what doc-core's sectionDeletion says it removes (the collab service's
// large-deletion measure, C7). CollabFakeFidelityTests checks that LiveCollabClient refuses the same ones.
// Usage: node make-deletion-fixture.mjs <path to packages/doc-core>
import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
const root = path.resolve(process.argv[2]);
const core = await import(pathToFileURL(path.join(root, 'dist/index.js')).href);
const require = createRequire(path.join(root, 'package.json'));
const { EditorState } = require('@tiptap/pm/state');
const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';
const SUGGESTION = 'a6f0b9a6-1111-4c3a-8d7e-000000000002';
const schema = core.getArxticSchema();
const strip = (json) => { const { attrs, content, ...rest } = json; const out = { ...rest };
  if (attrs) { const { id, ...kept } = attrs; out.attrs = kept; } if (content) out.content = content.map(strip); return out; };

const OLD = 'The Starter plan costs fifteen dollars for five seats and includes email support.';
const words = OLD.replace('.', '').split(' ');
const one = (markdown) => ({ blocks: [OLD], edits: [{ op: 'replace', index: 0, markdown }] });
const CASES = [
  ['a rewording that keeps every word', one('For five seats, the **Starter** plan costs fifteen dollars, and includes email support.')],
  ['a trim of four words', one('The Starter plan costs fifteen dollars for five seats.')],
  ['a cut to one word', one('Starter.')],
  ['the words in a link title', one(`[Plans](https://x.example "${OLD}")`)],
  ['the words in a reference definition', one(`Plans [a].\n\n[a]: https://x.example "${OLD}"`)],
  ['the words in a reference definition in a list', one(`- Plans\n- [a]: # "${OLD}"`)],
  ['the words in a label that spans lines', one(`Plans.\n\n[${words.slice(0, 7).join(' ')}\n${words.slice(7).join(' ')}]: #`)],
  ['the words in a cell past the header row', one(`| Plans |\n| --- |\n| Soon | ${OLD} |`)],
  ['the words in a Mermaid comment', one('```mermaid\ngraph TD\n%% ' + OLD + '\nA[Plans]\n```')],
  ['the words after a quote reference in a title', one(`Plans [a].\n\n[a]: # "Soon &#34; ${OLD}"`)],
  ['the words after a pipe reference in an extra cell', one(`| Plans |\n| --- |\n| Soon | Soon &#124; ${OLD} |`)],
  ['the words struck through', one(`~~${OLD}~~`)],
  ['the placeholder filled', { blocks: ['## Plans', '_Arxtic fills this in._'], edits: [{ op: 'replace', index: 1, markdown: OLD }] }],
  ['the placeholder filled and the heading deleted', { blocks: ['## Plans', '_Arxtic fills this in._'],
    edits: [{ op: 'replace', index: 1, markdown: OLD }, { op: 'delete', index: 0 }] }],
];

const cases = CASES.map(([name, { blocks, edits }]) => {
  const md = `# Brief\n\n<!-- live:${SECTION} -->\n\n${blocks.join('\n\n')}\n\n<!-- /live -->\n`;
  let n = 0;
  const doc = core.assignBlockIds(schema.nodeFromJSON(strip(core.markdownToDoc(md))), () => `b${++n}`);
  const projection = core.buildProjection(doc);
  const ids = projection.sections[0].blocks;
  if (ids.length !== blocks.length) throw new Error(`${name}: ${ids.length} blocks`);
  const hashOf = (id) => projection.blocks.find((b) => b.id === id).hash;
  const state = EditorState.create({ schema, doc });
  const r = core.applyBlockPatch(state, { sectionId: SECTION, suggestionId: SUGGESTION, mode: 'direct', edits: edits.map((e) => ({
    op: e.op, block: ids[e.index], ...(e.markdown !== undefined ? { markdown: e.markdown } : {}), baseHash: hashOf(ids[e.index]) })) });
  if (r.conflicts.length) throw new Error(`${name}: ${JSON.stringify(r.conflicts)}`);
  const { removed, total } = core.sectionDeletion(doc, state.apply(r.tr).doc, SECTION);
  return { name, blocks, edits, removed, total };
});
process.stdout.write(JSON.stringify({ section: SECTION, maxDeletionShare: 0.4, cases }, null, 2) + '\n');
