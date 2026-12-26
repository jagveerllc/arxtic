// Generates Arxtic.Tests/Fixtures/doc-core-suggest-patch.json from the real doc-core (packages/doc-core/dist):
// a live section, then a suggest-mode patch with an in-place replace and two insert_after edits.
// Usage: node make-fixture.mjs <path to packages/doc-core>
import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
const root = path.resolve(process.argv[2]);
const core = await import(pathToFileURL(path.join(root, 'dist/index.js')).href);
const require = createRequire(path.join(root, 'package.json'));
const { EditorState } = require('@tiptap/pm/state');
const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';
const SUGGESTION = 'a6f0b9a6-1111-4c3a-8d7e-000000000001';
let n = 0;
const schema = core.getArxticSchema();
const strip = (json) => { const { attrs, content, ...rest } = json; const out = { ...rest };
  if (attrs) { const { id, ...kept } = attrs; out.attrs = kept; } if (content) out.content = content.map(strip); return out; };
const md = `# Brief\n\n<!-- live:${SECTION} -->\n\nStarter is $12.\n\nPro is $30.\n\n<!-- /live -->\n`;
const doc = core.assignBlockIds(schema.nodeFromJSON(strip(core.markdownToDoc(md))), () => `b${++n}`);
const before = core.buildProjection(doc);
const [starter, pro] = before.sections[0].blocks;
const hash = before.blocks.find((b) => b.id === starter).hash;
const state = EditorState.create({ schema, doc });
const r = core.applyBlockPatch(state, { sectionId: SECTION, suggestionId: SUGGESTION, mode: 'suggest', edits: [
  { op: 'replace', block: starter, markdown: 'Starter is $15.', baseHash: hash },
  { op: 'insert_after', block: starter, markdown: 'Team is $50.' },
  { op: 'insert_after', block: pro, markdown: 'Scale is $90.' },
] });
const after = state.apply(r.tr).doc;
const projection = core.buildProjection(after);
const partial = core.resolveSuggestion(EditorState.create({ schema, doc: after }), SUGGESTION, 'accept', [r.editBlocks[2][0]]);
process.stdout.write(JSON.stringify({ section: SECTION, suggestion: SUGGESTION, blocksBefore: [starter, pro], applied: r.applied,
  editBlocks: r.editBlocks, projection, acceptOne: { blocks: [r.editBlocks[2][0]], resolvedBlocks: partial.resolvedBlocks, remainingBlocks: partial.remainingBlocks } }, null, 2) + '\n');
