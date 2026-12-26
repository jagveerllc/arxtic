// The Markdown round-trip corpus. Each case is imported, exported, and imported again:
// - the first export is `out` (or the input itself, with a final newline, when `out` is left out)
// - exporting the re-imported document gives the same Markdown, and the same document (stable)
// - `types` are the top-level node types of the imported document.

export interface CorpusCase {
  name: string;
  md: string;
  out?: string;
  types: string[];
}

const S = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';
const S2 = '2f0e6a4c-1d55-4a0b-8f3e-5b9b2c7d1e22';

export const corpus: CorpusCase[] = [
  // ---- CommonMark and GFM
  { name: 'headings 1 to 3', md: '# One\n\n## Two\n\n### Three', types: ['heading', 'heading', 'heading'] },
  { name: 'deeper headings become level 3', md: '#### Four\n\n###### Six', out: '### Four\n\n### Six\n', types: ['heading', 'heading'] },
  { name: 'setext headings', md: 'Title\n===\n\nSub\n---', out: '# Title\n\n## Sub\n', types: ['heading', 'heading'] },
  { name: 'paragraphs', md: 'First paragraph.\n\nSecond paragraph.', types: ['paragraph', 'paragraph'] },
  { name: 'soft line break', md: 'one line\nnext line', types: ['paragraph'] },
  { name: 'hard line break', md: 'line  \nbreak', out: 'line<br>break\n', types: ['paragraph'] },
  { name: 'line breaks at the edges, together and in a heading', md: '<br>lead<br><br>trail<br>\n\n# Title<br>sub', types: ['paragraph', 'heading'] },
  { name: 'a paragraph with only a line break', md: 'a\n\n<br>\n\nb', types: ['paragraph', 'paragraph', 'paragraph'] },
  { name: 'empty paragraphs between blocks', md: 'a\n\n\n\nb', types: ['paragraph', 'paragraph', 'paragraph'] },
  {
    name: 'inline marks',
    md: 'Text with **bold**, *italic*, <u>underline</u>, ~~strike~~, `code`, ==highlight== and [a link](https://example.com).',
    types: ['paragraph'],
  },
  { name: 'formatting that ends in punctuation right before a letter', md: '<strong>Total:</strong>5 and a<em>(b)</em>c and <del>old.</del>new', types: ['paragraph'] },
  { name: 'two marks inside a word', md: 'x<u><strong>b</strong></u>y', types: ['paragraph'] },
  { name: 'one mark inside a word', md: 'un**believ**able and *a*b', types: ['paragraph'] },
  { name: 'a highlight with an equals sign', md: '<mark>a=b</mark> and ==c==', types: ['paragraph'] },
  { name: 'nested marks', md: '***both*** and **bold *and italic* bold**', types: ['paragraph'] },
  { name: 'bullet list with nesting', md: '- a\n- b\n  - c\n  - d\n- e', types: ['bulletList'] },
  { name: 'ordered list', md: '1. one\n2. two\n3. three', types: ['orderedList'] },
  { name: 'ordered list with a start', md: '5. five\n6. six', types: ['orderedList'] },
  { name: 'ordered list with parentheses', md: '1) one\n2) two', out: '1. one\n2. two\n', types: ['orderedList'] },
  { name: 'code in a step', md: '1. Install\n   ```bash\n   npm i\n     --omit=dev\n   ```\n2. Start', types: ['orderedList'] },
  { name: 'code in a step with a two-digit number', md: '9. nine\n10. ten\n    ```\n    a\n    ```\n11. eleven', types: ['orderedList'] },
  { name: 'a step that starts with code', md: '1. ```bash\n   npm ci\n   ```\n2. Start', out: '1.\n   ```bash\n   npm ci\n   ```\n2. Start\n', types: ['orderedList'] },
  { name: 'a step that starts with a picture', md: '1. ![Page](arxtic-file:0f8fad5b-d9cb-469f-a165-70867728950e)\n2. Start', out: '1.\n   ![Page](arxtic-file:0f8fad5b-d9cb-469f-a165-70867728950e)\n2. Start\n', types: ['orderedList'] },
  { name: 'a step that starts with a list', md: '1. - a\n   - b\n2. Start', out: '1.\n   - a\n   - b\n2. Start\n', types: ['orderedList'] },
  { name: 'a toggle in a step', md: '1. Step\n   <details>\n   <summary>More</summary>\n   \n   Inside\n   \n   </details>\n2. Start', types: ['orderedList'] },
  { name: 'a table right under a step', md: '1. Step\n   | A   | B   |\n   | --- | --- |\n   | 1   | 2   |\n2. Start', types: ['orderedList'] },
  { name: 'brackets in a numbered step', md: '1. [ ] one\n2. [x] two', out: '1. \\[ \\] one\n2. \\[x\\] two\n', types: ['orderedList'] },
  { name: 'lines that start with a letter and a dot', md: 'A. Smith\nB. Jones', types: ['paragraph'] },
  { name: 'star and plus bullets', md: '* star\n* again', out: '- star\n- again\n', types: ['bulletList'] },
  { name: 'task list', md: '- [ ] todo\n- [x] done', types: ['taskList'] },
  { name: 'an empty task', md: '- [ ]', types: ['taskList'] },
  { name: 'empty tasks between others', md: '- [ ] a\n- [x]\n- [ ] b\n  - [ ]', out: '- [ ] a\n- [x] \n- [ ] b\n  - [ ]\n', types: ['taskList'] },
  { name: 'brackets in the code of a task', md: '- [ ] a\n  ```\n  - [ ]\n  ```\n- [ ]', types: ['taskList'] },
  { name: 'an empty item with a space after its marker', md: '- \n- a', out: '-\n- a\n', types: ['bulletList'] },
  { name: 'an empty step', md: '1. a\n2.\n3. c', types: ['orderedList'] },
  { name: 'a divider under a bullet', md: '- a\n  \n  ---\n- b', types: ['bulletList'] },
  { name: 'a divider in an empty item', md: '-\n  ---\n- b', types: ['bulletList'] },
  { name: 'a divider and a table under a task', md: '- [ ] a\n  \n  ---\n- [ ] b\n  \n  | A   | B   |\n  | --- | --- |\n  | 1   | 2   |', types: ['taskList'] },
  { name: 'a picture under a quote in a step', md: '1. a\n   > quoted\n   \n   ![Page](arxtic-file:0f8fad5b-d9cb-469f-a165-70867728950e)', types: ['orderedList'] },
  { name: 'steps that start at 3 under a task', md: '- [ ] a\n  \n  3. c\n  4. d', types: ['taskList'] },
  { name: 'list item with a code block', md: '- item\n  ```\n  code in item\n  ```', types: ['bulletList'] },
  { name: 'list item starting with a code block', md: '-\n  ```\n  code first\n  ```', types: ['bulletList'] },
  { name: 'blockquote', md: '> quoted\n> text\n>\n> - with a list', types: ['blockquote'] },
  { name: 'code block with a language', md: '```ts\nconst a: number = 1;\n```', types: ['codeBlock'] },
  { name: 'tilde fence', md: '~~~\nplain\n~~~', out: '```\nplain\n```\n', types: ['codeBlock'] },
  { name: 'code containing a fence', md: '````md\n```js\ninner\n```\n````', types: ['codeBlock'] },
  { name: 'horizontal rule', md: 'above\n\n---\n\nbelow', types: ['paragraph', 'horizontalRule', 'paragraph'] },
  {
    name: 'table with alignment',
    md: '| Plan | Price |\n| --- | :-: |\n| Starter | $12 |',
    out: '| Plan    | Price |\n| ------- | :-----: |\n| Starter | $12   |\n',
    types: ['table'],
  },
  {
    name: 'table cells with breaks, pipes and code',
    md: '| a | b |\n| - | - |\n| line<br>two | `x|y` |\n| \\| pipe | **b** |',
    out: '| a           | b      |\n| ----------- | ------ |\n| line<br>two | `x\\|y` |\n| \\| pipe     | **b**  |\n',
    types: ['table'],
  },
  {
    name: 'escaped block markers stay text',
    md: '\\# not a heading\n\n1\\. not a list\n\n\\- not a list\n\n\\> not a quote',
    out: '\\# not a heading\n\n1\\. not a list\n\n\\- not a list\n\n&gt; not a quote\n',
    types: ['paragraph', 'paragraph', 'paragraph', 'paragraph'],
  },
  { name: 'a block interrupts a paragraph', md: 'Para\n# Heading\n- item', out: 'Para\n\n# Heading\n\n- item\n', types: ['paragraph', 'heading', 'bulletList'] },
  {
    name: 'bare URLs and autolinks become links',
    md: 'https://example.com and <https://auto.example.com>',
    out: '[https://example.com](https://example.com) and [https://auto.example.com](https://auto.example.com)\n',
    types: ['paragraph'],
  },
  {
    name: 'link destinations with parentheses and spaces',
    md: '[paren](https://en.wikipedia.org/wiki/Foo_(bar)) and [space](<https://example.com/a b>)',
    out: '[paren](<https://en.wikipedia.org/wiki/Foo_(bar)>) and [space](<https://example.com/a b>)\n',
    types: ['paragraph'],
  },
  { name: 'Windows line endings', md: 'line1\r\nline2\r\n\r\npara2', out: 'line1\nline2\n\npara2\n', types: ['paragraph', 'paragraph'] },
  { name: 'empty document', md: '', out: '', types: ['paragraph'] },
  { name: 'image badge inside a link', md: '[![CI](https://x.example/b.svg)](https://y.example)', out: '[CI](https://y.example)\n', types: ['paragraph'] },
  { name: 'image inside link text', md: '[a ![b](https://x.example/i.png) c](https://y.example)', out: '[a b c](https://y.example)\n', types: ['paragraph'] },
  { name: 'italic inside italic', md: '*a *b* c*', out: '*a b c*\n', types: ['paragraph'] },
  { name: 'bold inside bold', md: '**a **b** c**', out: '**a b c**\n', types: ['paragraph'] },
  { name: 'strike inside strike', md: '~~a ~~b~~ c~~', out: '~~a b c~~\n', types: ['paragraph'] },
  // Inline code drops the formatting around it and keeps links (C2, "The code mark").
  { name: 'code inside bold', md: '**bold with `code` inside**', out: '**bold with** `code` **inside**\n', types: ['paragraph'] },
  { name: 'code inside a link', md: '[the `foo()` function](https://x.example)', types: ['paragraph'] },
  { name: 'code running into linked code', md: '`foo`[`bar`](https://x.example)', types: ['paragraph'] },
  { name: 'touching linked code spans', md: '[`a`](https://x.example)[`b`](https://y.example)', types: ['paragraph'] },
  { name: 'code inside italic', md: '*see `npm ci` first*', out: '*see* `npm ci` *first*\n', types: ['paragraph'] },
  { name: 'code inside strike', md: '~~old `x` value~~', out: '~~old~~ `x` ~~value~~\n', types: ['paragraph'] },
  { name: 'code inside highlight', md: '==hi `x`==', out: '==hi== `x`\n', types: ['paragraph'] },
  { name: 'code inside underline', md: '<u>a `b`</u>', out: '<u>a</u> `b`\n', types: ['paragraph'] },
  { name: 'plain == stays text', md: 'a \\=\\=x\\=\\= b', types: ['paragraph'] },
  { name: 'leading spaces and tabs stay text', md: '&#32;   four spaces\n\n&#9;a tab', types: ['paragraph', 'paragraph'] },
  { name: 'list item holding only an image', md: '- ![a](arxtic-file:f1)', out: '-\n  ![a](arxtic-file:f1)\n', types: ['bulletList'] },
  { name: 'list item after a bare marker', md: '-\n  **b**', out: '- **b**\n', types: ['bulletList'] },
  { name: 'same-document fragment links', md: '[See pricing](#pricing) and [top](#)', types: ['paragraph'] },

  // ---- The Arxtic dialect
  { name: 'mermaid fence', md: '```mermaid\ngraph TD; A-->B\n```', types: ['mermaid'] },
  { name: 'mermaid with a tilde fence and capitals', md: '~~~Mermaid\nflowchart LR\n  A --> B\n~~~', out: '```mermaid\nflowchart LR\n  A --> B\n```\n', types: ['mermaid'] },
  { name: 'callout: note', md: '> [!NOTE]\n> Useful information.', types: ['callout'] },
  { name: 'callout: warning with a list', md: '> [!WARNING]\n> Careful\n>\n> - one\n> - two', types: ['callout'] },
  { name: 'callout: tip and caution', md: '> [!TIP]\n> Tip\n\n> [!CAUTION]\n> Danger', types: ['callout', 'callout'] },
  { name: 'callout: important reads as a note', md: '> [!IMPORTANT]\n> Read this', out: '> [!NOTE]\n> Read this\n', types: ['callout'] },
  { name: 'a quoted alert marker stays a quote', md: '> \\[!NOTE\\]\n> literal', types: ['blockquote'] },
  { name: 'details', md: '<details>\n<summary>Summary *here*</summary>\n\nBody **text**\n\n</details>', types: ['details'] },
  {
    name: 'nested details on one line',
    md: '<details><summary>Outer</summary>\n\nA\n\n<details>\n<summary>Inner</summary>\n\nB\n\n</details>\n\n</details>',
    out: '<details>\n<summary>Outer</summary>\n\nA\n\n<details>\n<summary>Inner</summary>\n\nB\n\n</details>\n\n</details>\n',
    types: ['details'],
  },
  { name: 'details without a summary', md: '<details>\nOnly a body\n</details>', out: '<details>\n<summary></summary>\n\nOnly a body\n\n</details>\n', types: ['details'] },
  {
    name: 'live section',
    md: `Intro\n\n<!-- live:${S} -->\n\n## Pricing\n\nStarter is $12.\n\n<!-- /live -->\n\nOutro`,
    types: ['paragraph', 'liveSection', 'paragraph'],
  },
  {
    name: 'two live sections',
    md: `<!-- live:${S} -->\n\nA\n\n<!-- /live -->\n\n<!-- live:${S2} -->\n\nB\n\n<!-- /live -->`,
    types: ['liveSection', 'liveSection'],
  },
  { name: 'empty live section', md: `<!-- live:${S} -->\n<!-- /live -->`, out: `<!-- live:${S} -->\n\n<!-- /live -->\n`, types: ['liveSection'] },
  {
    name: 'live markers inside code in a section stay code',
    md: `<!-- live:${S} -->\n\n\`\`\`\n<!-- live:${S2} -->\n<!-- /live -->\n\`\`\`\n\n<!-- /live -->`,
    types: ['liveSection'],
  },
  {
    name: 'details tags inside inline code',
    md: '<details>\n<summary>Use `<details>`</summary>\n\nText with `<details>` and `</details>` inline.\n\n</details>',
    types: ['details'],
  },
  {
    name: 'a closing details tag inside a code block',
    md: '<details>\n<summary>Code</summary>\n\n```html\n</details>\n```\n\n</details>',
    types: ['details'],
  },
  {
    name: 'a nested live section is unwrapped',
    md: `<!-- live:${S} -->\nA\n<!-- live:${S2} -->\nB\n<!-- /live -->\nC\n<!-- /live -->`,
    out: `<!-- live:${S} -->\n\nA\n\nB\n\nC\n\n<!-- /live -->\n`,
    types: ['liveSection'],
  },
  {
    name: 'a live section inside a quote is unwrapped',
    md: `> <!-- live:${S} -->\n> nested\n> <!-- /live -->`,
    out: '> nested\n',
    types: ['blockquote'],
  },
  {
    name: 'a live marker without a UUID is text',
    md: '<!-- live:not-a-uuid -->\nX\n<!-- /live -->',
    out: '&lt;!-- live:not-a-uuid --&gt;\n\nX\n\n&lt;!-- /live --&gt;\n',
    types: ['paragraph', 'paragraph', 'paragraph'],
  },
  // ---- Embedded sections (C42.1): one top-level line each
  { name: 'an embedded section', md: `Intro\n\n<!-- arxtic:embed ${S2} -->\n\nOutro`, types: ['paragraph', 'sectionEmbed', 'paragraph'] },
  { name: 'a document of only an embed', md: `<!-- arxtic:embed ${S2} -->`, types: ['sectionEmbed'] },
  {
    name: 'the same section embedded twice, beside a live section',
    md: `<!-- arxtic:embed ${S2} -->\n\n<!-- live:${S} -->\n\nA\n\n<!-- /live -->\n\n<!-- arxtic:embed ${S2} -->`,
    types: ['sectionEmbed', 'liveSection', 'sectionEmbed'],
  },
  {
    name: 'an embed line interrupts a paragraph, and its ID is lower-cased',
    md: `Intro\n<!-- arxtic:embed ${S2.toUpperCase()} -->\nOutro`,
    out: `Intro\n\n<!-- arxtic:embed ${S2} -->\n\nOutro\n`,
    types: ['paragraph', 'sectionEmbed', 'paragraph'],
  },
  {
    name: 'an embed inside a live section is dropped',
    md: `<!-- live:${S} -->\n\nA\n\n<!-- arxtic:embed ${S2} -->\n\nB\n\n<!-- /live -->`,
    out: `<!-- live:${S} -->\n\nA\n\nB\n\n<!-- /live -->\n`,
    types: ['liveSection'],
  },
  { name: 'an embed inside a list item is dropped', md: `- a\n\n  <!-- arxtic:embed ${S2} -->\n- b`, out: '- a\n- b\n', types: ['bulletList'] },
  { name: 'an embed inside a quote is dropped', md: `> q\n>\n> <!-- arxtic:embed ${S2} -->`, out: '> q\n', types: ['blockquote'] },
  { name: 'an embed inside a callout is dropped', md: `> [!NOTE]\n> <!-- arxtic:embed ${S2} -->\n> text`, out: '> [!NOTE]\n> text\n', types: ['callout'] },
  {
    name: 'an embed inside details is dropped',
    md: `<details>\n<summary>More</summary>\n\n<!-- arxtic:embed ${S2} -->\n\nHidden.\n\n</details>`,
    out: '<details>\n<summary>More</summary>\n\nHidden.\n\n</details>\n',
    types: ['details'],
  },
  {
    name: 'an embed inside a table cell is text',
    md: `| a |\n| - |\n| <!-- arxtic:embed ${S2} --> |`,
    out: (() => {
      const cell = `&lt;!-- arxtic:embed ${S2} --&gt;`;
      return `| ${'a'.padEnd(cell.length)} |\n| ${'-'.repeat(cell.length)} |\n| ${cell} |\n`;
    })(),
    types: ['table'],
  },
  { name: 'an embed marker without a UUID is text', md: '<!-- arxtic:embed not-a-uuid -->', out: '&lt;!-- arxtic:embed not-a-uuid --&gt;\n', types: ['paragraph'] },
  { name: 'an embed marker as text stays text', md: `&lt;!-- arxtic:embed ${S2} --&gt;`, types: ['paragraph'] },
  { name: 'an embed marker in code is code', md: `\`\`\`\n<!-- arxtic:embed ${S2} -->\n\`\`\``, types: ['codeBlock'] },
  { name: 'image', md: '![A chart](arxtic-file:3b0c9b1e-file)', types: ['image'] },
  {
    name: 'an image inside text splits the paragraph',
    md: 'Before ![chart](arxtic-file:f1) after',
    out: 'Before\n\n![chart](arxtic-file:f1)\n\nafter\n',
    types: ['paragraph', 'image', 'paragraph'],
  },
  {
    name: 'an external image becomes a link',
    md: 'See ![logo](https://example.com/logo.png)',
    out: 'See [logo](https://example.com/logo.png)\n',
    types: ['paragraph'],
  },
  { name: 'mentions', md: 'Ask @[Ada Lovelace](arxtic-user:u-1) about @[Q3 plan](arxtic-document:d-2).', types: ['paragraph'] },
  { name: 'mention labels with brackets', md: '@[Ada \\[the first\\]](arxtic-user:u-1)', types: ['paragraph'] },
  {
    name: 'a mention with a bad id is text',
    md: '@[bad](arxtic-user:has space)',
    out: '@\\[bad\\](arxtic-user:has space)\n',
    types: ['paragraph'],
  },

  // ---- Safety: raw HTML is text, and only some link schemes survive
  {
    name: 'block HTML is literal text',
    md: '<div onclick="x()">raw</div>',
    out: '&lt;div onclick="x()"&gt;raw&lt;/div&gt;\n',
    types: ['paragraph'],
  },
  {
    name: 'inline HTML is literal text',
    md: 'a <b onclick=x>b</b> <script>alert(1)</script> <img src=x onerror=alert(1)>',
    out: 'a &lt;b onclick=x&gt;b&lt;/b&gt; &lt;script&gt;alert(1)&lt;/script&gt; &lt;img src=x onerror=alert(1)&gt;\n',
    types: ['paragraph'],
  },
  {
    name: 'HTML comments are literal text',
    md: '<!-- a comment -->\n\ntext <!-- inline --> more',
    out: '&lt;!-- a comment --&gt;\n\ntext &lt;!-- inline --&gt; more\n',
    types: ['paragraph', 'paragraph'],
  },
  {
    name: 'every inline HTML form is literal text',
    md: 'a <!-- x -- y --> <!--> <!---> </a:b> <a href="javascript:x">z</a> b',
    out: 'a &lt;!-- x -- y --&gt; &lt;!--&gt; &lt;!---&gt; &lt;/a:b&gt; &lt;a href="javascript:x"&gt;z&lt;/a&gt; b\n',
    types: ['paragraph'],
  },
  {
    name: 'the HTML the serializer writes is read back',
    md: '<strong>bold</strong> <em>italic</em> <u>underline</u> and a<br>break',
    out: '**bold** *italic* <u>underline</u> and a<br>break\n',
    types: ['paragraph'],
  },
  {
    name: 'disallowed link schemes lose their href',
    md: '[js](javascript:alert(1)) [data](data:text/html,x) [relative](/x) [mail](mailto:a@example.com)',
    out: 'js data relative [mail](mailto:a@example.com)\n',
    types: ['paragraph'],
  },
  { name: 'arxtic links are allowed', md: '[another doc](arxtic-document:d-9)', types: ['paragraph'] },
];
