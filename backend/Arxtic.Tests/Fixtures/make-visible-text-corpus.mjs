// Generates Arxtic.Tests/Fixtures/visible-text-corpus.json from the real doc-core (packages/doc-core/dist): patch
// Markdown samples built from the dialect's inline and block constructs, each word unique ("wab", "wac"...), with the
// text doc-core shows for each: random samples from two seeds, and character references to Markdown's structural
// characters inside definitions, cells, titles, destinations, images, fences, comments, strikethrough and autolinks.
// VisibleTextCorpusTests checks that VisibleText never counts a word doc-core hides.
// Usage: node make-visible-text-corpus.mjs <path to packages/doc-core>. Seeded, so it writes the same corpus.
import { writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
const dc = await import(pathToFileURL(path.join(path.resolve(process.argv[2]), 'dist/index.js')).href);
const schema = dc.getArxticSchema();
let seed = 3;
const rnd = () => ((seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648);
const pick = (a) => a[Math.floor(rnd() * a.length)];
let n = 0;
const letters = (k) => { let s = ''; do { s = String.fromCharCode(97 + (k % 26)) + s; k = Math.floor(k / 26); } while (k > 0); return s; };
const w = () => 'w' + letters(++n);
const I = [
  () => w(), () => `*${w()}*`, () => `**${w()}**`, () => `_${w()}_`, () => `***${w()}***`, () => `~~${w()}~~`, () => `~${w()}~`,
  () => `==${w()}==`, () => `<u>${w()}</u>`, () => `<strong>${w()}</strong>`, () => `<em>${w()}</em>`, () => '`' + w() + '`', () => '`` ' + w() + ' ``',
  () => `[${w()}](https://x.example/${w()} "${w()}")`, () => `[${w()}](<https://x.example/${w()} ${w()}>)`, () => `[${w()}](https://x.example/${w()} '${w()}')`, () => `[${w()}](https://x.example/${w()} (${w()}))`,
  () => `[${w()}][${w()}]`, () => `[${w()}][]`, () => `[${w()}]`, () => `![${w()}](https://x.example/${w()}.png "${w()}")`, () => `![${w()}](arxtic-file:f1)`,
  () => `[![${w()}](https://i.example/x.png)](https://y.example/${w()})`, () => `<https://${w()}.example/${w()}>`, () => `<${w()}@x.example>`, () => `https://${w()}.example/${w()}`,
  () => `www.${w()}.example`, () => `${w()}@${w()}.example`, () => `@[${w()}](arxtic-user:u1)`, () => `@[${w()}](arxtic-document:../x)`, () => `<span title="${w()}">${w()}</span>`,
  () => `<!-- ${w()} -->`, () => `&amp;${w()}`, () => `&#x41;${w()}`, () => `${w()}&nbsp;${w()}`, () => `\\*${w()}\\*`, () => `\\[${w()}\\](${w()})`, () => `${w()}<br>${w()}`,
  () => `${w()}  \n${w()}`, () => `[^${w()}]`, () => `<${w()}>`, () => `<x-${w()} a="${w()}">`, () => `$${w()}$`, () => `:${w()}:`, () => `{#${w()}}`, () => `${w()}\\`,
  () => `[${w()}](${w()})`, () => `[${w()}](#${w()})`, () => `[${w()}](javascript:${w()})`, () => `![${w()}]`, () => `[${w()}](https://a.example/(${w()}))`, () => `[${w()}`, () => `${w()}]( ${w()} )`,
];
const inl = (k = 1 + Math.floor(rnd() * 3)) => Array.from({ length: k }, () => pick(I)()).join(' ');
const B = [
  () => inl(), () => `# ${inl()}`, () => `###### ${inl()}`, () => `${inl()}\n===`, () => `${inl()}\n---`,
  () => `- ${inl()}\n- ${inl()}`, () => `1. ${inl()}`, () => `- [ ] ${inl()}`, () => `* ${inl()}\n  ${inl()}`, () => `- ${inl()}\n  - ${inl()}`,
  () => `> ${inl()}`, () => `> > ${inl()}`, () => `> - ${inl()}`, () => `- > ${inl()}`, () => `> [!NOTE]\n> ${inl()}`, () => `> ${inl()}\n${inl()}`,
  () => `<details>\n<summary>${inl()}</summary>\n\n${inl()}\n\n</details>`,
  () => `| ${inl(1)} | ${inl(1)} |\n|---|---|\n| ${inl(1)} | ${inl(1)} |`, () => `| ${inl(1)} |\n|---|\n| ${inl(1)} | ${inl(1)} |`, () => `| ${inl(1)} | ${inl(1)} |\n|---|---|\n| ${inl(1)} |`,
  () => `| ${inl(1)} | ${inl(1)} |\n|---|\n| ${inl(1)} |`, () => `| ${inl(1)} |\n|---|---|\n| ${inl(1)} | ${inl(1)} |`, () => `| ${w()} \\| ${w()} |\n|---|\n| ${w()} \\| ${w()} | ${w()} |`,
  () => `| \`${w()}|${w()}\` |\n|---|\n| ${w()} | ${w()} |`, () => `> | ${w()} |\n> |---|\n> | ${w()} | ${w()} |`, () => `${w()} | ${w()}\n--- | ---\n${w()} | ${w()} | ${w()}`,
  () => `- | ${w()} |\n  |---|\n  | ${w()} | ${w()} |`, () => `|${w()}|\n|:-:|\n|${w()}|${w()}|${w()}|`, () => `| ${w()} |\n| --- |\n| ${w()} | ${w()} |\n\n${w()}`,
  () => '```\n' + w() + '\n```', () => '~~~\n' + w() + '\n~~~', () => '```mermaid\ngraph TD\nA[' + w() + ']\n```', () => `    ${w()}`, () => '```\n' + w(),
  () => `[${w()}]: https://x.example "${w()}"`, () => `- [${w()}]: <> "${w()}"`, () => `> [${w()}]: # "${w()}"`, () => `> - [${w()}]: # '${w()}'`, () => `- > [${w()}]: # "${w()}"`,
  () => `1. - [${w()}]: # (${w()})`, () => `   [${w()}]: #\n   "${w()}"`, () => `- ${w()}\n\n  [${w()}]: # "${w()}"`, () => `[${w()}]:\n# "${w()}"`, () => `[${w()}]: # "${w()}\n${w()}"`,
  () => `[${w()}]: #\n'${w()}'`, () => `* * [${w()}]: # "${w()}"`, () => `+ [${w()}]: #${w()}`, () => `1) [${w()}]: <#${w()}> "${w()}"`, () => `>- [${w()}]: # "${w()}"`, () => ` > > 2. [${w()}]: # "${w()}"`,
  () => `- [ ] [${w()}]: # "${w()}"`, () => `[${w()}]: # "${w()}" ${w()}`, () => `[${w()}]:# "${w()}"`, () => `[${w()} ${w()}]: # "${w()}"`, () => `[${w()}\n${w()}]: # "${w()}"`,
  () => `<div>\n${inl()}\n</div>`, () => `<!-- ${w()}\n${w()} -->`, () => '---', () => `[^${w()}]: ${w()}`, () => `<pre>${w()}</pre>`, () => `<details open>\n<summary>${w()}</summary>\n\n${w()}\n\n</details>`,
];
/** The text doc-core shows for a sample: its text, mentions' labels, line breaks as spaces; no diagrams or images. */
function shown(md) {
  let blocks;
  try {
    blocks = dc.markdownToBlocks(md).map((b) => schema.nodeFromJSON(b));
  } catch {
    return null;
  }
  const parts = [];
  const visit = (node) => {
    if (node.isText) parts.push(node.text);
    else if (node.type.name === 'mention') parts.push('@' + (node.attrs.label ?? ''));
    else if (node.type.name === 'hardBreak') parts.push(' ');
    else if (node.type.name === 'mermaid' || node.type.name === 'image') return;
    else { parts.push(' '); node.forEach(visit); parts.push(' '); }
  };
  blocks.forEach(visit);
  return parts.join('');
}

const cases = [];
for (const start of [3, 21]) {
  seed = start;
  for (let i = 0; i < 800; i++) {
    const md = Array.from({ length: 1 + Math.floor(rnd() * 4) }, () => pick(B)()).join(rnd() < 0.85 ? '\n\n' : '\n');
    const text = shown(md);
    if (text !== null) cases.push({ md, shown: text });
  }
}

// References to structural characters: a reference is a character, never syntax.
const REFERENCES = ['&#93;', '&#x5D;', '&#91;', '&#10;', '&#13;', '&#92;', '&#124;', '&#x7C;', '&#58;', '&#96;', '&#126;', '&#60;', '&#62;',
  '&#34;', '&quot;', '&#35;', '&#42;', '&#45;', '&#61;', '&#40;', '&#41;', '&#33;', '&lt;', '&gt;', '&amp;'];
const old = 'wold wolder woldest';
const TEMPLATES = [
  (e) => `[wold${e}wolder woldest]: # "x"`,
  (e) => `[wold wolder]${e} # "woldest"`,
  (e) => `[wold]: # "wolder${e}woldest"`,
  (e) => `- [wold${e}wolder]: # "woldest"`,
  (e) => `> [wold${e}wolder]: <> "woldest"`,
  (e) => `[wold${e}\nwolder]: # "woldest"`,
  (e) => `| Contact ${e} x |\n|---|\n| ok | ${old} |`,
  (e) => `| Contact |\n|---${e}|\n| ok | ${old} |`,
  (e) => `| Contact |\n|---|\n| ok ${e} | ${old} |`,
  (e) => `- | Contact ${e} |\n  |---|\n  | ok | ${old} |`,
  (e) => `[x](https://a.example "wold${e}wolder woldest")`,
  (e) => `[x](https://a.example/wold${e}wolder-woldest)`,
  (e) => `![wold${e}wolder](https://a.example/x.png) woldest`,
  (e) => `[x][wold${e}wolder woldest]`,
  (e) => '```mermaid\ngraph TD\n%% wold' + e + 'wolder woldest\n```',
  (e) => `<!-- wold${e}wolder woldest -->`,
  (e) => `~~wold${e}wolder woldest~~`,
  (e) => `<https://wold${e}wolder.example/woldest>`,
];
for (const reference of REFERENCES) {
  for (const template of TEMPLATES) {
    const md = 'Contact support for details.\n\n' + template(reference);
    const text = shown(md);
    if (text !== null) cases.push({ md, shown: text });
  }
}
writeFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), 'visible-text-corpus.json'), JSON.stringify(cases));
console.log('cases', cases.length);
