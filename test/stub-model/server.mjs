// @ts-check
// The end-to-end stub model (CONTRACTS C15), for tests only: never shipped, no dependencies. It answers
// OpenAI-compatible chat completions, as the backend's `openai` provider sends them (Ai:BaseUrl
// http://<host>:<port>/v1, Ai:Model e2e-arxtic), and parses the section prompt markup of CONTRACTS C9. It mirrors
// the eval's in-process stub (eval/Arxtic.Eval, StubAiClient).
//
//   POST /v1/chat/completions   (also /chat/completions)
//     model other than e2e-arxtic           404 model_not_found
//     response_format json_schema
//       named source_excerpts               {"excerpts": "<first non-empty line of the CDATA after 'The source:'>"}
//       named assistant_step (C28.6)        the assistant's steps, read from the markup outside CDATA: without a
//                                           <tool_result name="read_document"> yet, {kind: tool, tool: read_document};
//                                           then, by the <request mode>: refine, edits replacing the first <selection>
//                                           block with "Refined by the stub model."; suggest_sections, one proposal on
//                                           the first block read outside live sections; draft, an answer "Drafted by the
//                                           stub model." titled "Stub draft"; check, an answer "Checked by the stub
//                                           model." with an edit replacing the first block read outside live sections
//                                           and headings by "Corrected by the stub model."; ask, an answer "Answered by
//                                           the stub model.". Answers cite the first whole line of s1's <text>, else of
//                                           the first block read (by its id)
//       named workspace_answer (C49.6)      {answer: "Answered from the workspace by the stub model.", citations}: the
//                                           first whole line of the first <block key> passage that has one (by its key)
//       any other name (block_patch)        a C8 patch with one edit, digit-free so it verifies as Ok, with the section
//                                           read as C8's SectionLayout reads it:
//                                             KeepCurrent: replace the first content block after a title heading
//                                               (compared as plain text, as SectionLayout does),
//                                               preferring a placeholder paragraph, with
//                                               "Updated by the stub model, run <word>."; a section holding only its
//                                               title heading gets that inserted after it
//                                             AddItems: insert_after its last block "- Stub item <word>"
//                                           citing s1's first whole line (sources after </section> only), cut at a
//                                           word boundary to 8-200 characters. No section in the prompt: changed
//                                           false. No such line in s1: no citation (the edit is then flagged NoCitation)
//     anything else                         plain text "Stub reply #<n>."
//     usage                                 1,000 prompt + 200 completion tokens, every time
//   POST /v1/embeddings (also /embeddings) (C43.7) model e2e-arxtic-embed (else 404): one unit vector per input, of
//                                           `dimensions` (768): each lowercase word (letters and digits) hashed with
//                                           FNV-1a into a dimension and counted, then normalized, so texts sharing words
//                                           score higher; no words gives (1, 0, ...). usage.prompt_tokens is the word count
//   GET  /v1/models                         the one model
//   GET  /_calls[?schema=&section=&since=]  the calls so far, oldest first (filters: schema name, section id, seq);
//                                           embeddings calls have schema "embeddings" and their inputs as the prompt
//   GET  /health                            200 {"status": "ok"}
//
// The title heading: the section's title is the prompt's "Section: " line (followed by its "Instruction: " line), with
// &amp;, &lt; and &gt; unescaped. Block 0 is the title when it is a heading whose plain text equals the title, both
// trimmed and with whitespace collapsed, case-insensitively, as SectionLayout compares the projection's block text: the
// heading's Markdown without its leading #s, emphasis, code, link and underline markup or backslash escapes, then C2
// normalized (so `## **Pricing**` is the title Pricing). A placeholder paragraph is "_Arxtic fills this in._",
// "*Arxtic fills this in.*" or empty.
//
// <word> is a letter counter (aa, ab, ... az, ba, ... zz, baa, ...) of the patch requests for that section id, so every
// run's text differs without a figure the validator would flag, and concurrent runs of other sections never change a
// section's text: a reply depends only on its request and that count. Plain replies count separately. Node handles
// one request at a time, so every count is assigned exactly once.
//
// Environment: STUB_HOST (127.0.0.1; the prompts in /_calls hold document and source text; not HOST, which shells may
// export with the machine's name), PORT (8080).
import http from 'node:http';
import { pathToFileURL } from 'node:url';

/**
 * @typedef {{ source: string, quote: string }} Citation
 * @typedef {{ op: 'replace' | 'insert_after', block: string, markdown: string, citations: Citation[] }} Edit
 * @typedef {{ changed: boolean, summary: string, edits: Edit[] }} BlockPatch
 * @typedef {{ seq: number, at: string, model: string, schema: string | null, section: string | null,
 *   n: number | null, prompt: string, content: string }} Call
 * @typedef {{ status?: number }} StatusError
 * @typedef {{ id: string, type: string, markdown: string }} Block
 * @typedef {{ section: string | null, mode: string | null, title: string | null, blocks: Block[], end: number }} Section
 */

export const MODEL = 'e2e-arxtic';
export const USAGE = Object.freeze({ prompt_tokens: 1000, completion_tokens: 200, total_tokens: 1200 });
export const EXCERPTS_SCHEMA = 'source_excerpts';
export const MIN_QUOTE = 8;
export const MAX_QUOTE = 200;
const MAX_BODY = 8 * 1024 * 1024;
const CDATA_OPEN = '<![CDATA[';
const CDATA_CLOSE = ']]>';

/**
 * The first non-empty line, trimmed ('' when there is none).
 * @param {string} text
 */
export function firstLine(text) {
  return (
    text
      .split('\n')
      .map((line) => line.trim())
      .find((line) => line.length > 0) ?? ''
  );
}

/**
 * The first whole line, cut at a word boundary to at most 200 characters; following lines are joined on while it is
 * shorter than 8. Null when the text has no such quote.
 * @param {string} text
 * @returns {string | null}
 */
export function firstLineQuote(text) {
  let quote = '';
  for (const line of text.split('\n').map((l) => l.trim())) {
    if (line.length === 0) continue;
    quote = quote.length === 0 ? line : `${quote} ${line}`;
    if (quote.length >= MIN_QUOTE) break;
  }
  if (quote.length > MAX_QUOTE) {
    const cut = quote.lastIndexOf(' ', MAX_QUOTE);
    quote = cut >= MIN_QUOTE ? quote.slice(0, cut) : '';
  }
  return quote.length >= MIN_QUOTE ? quote : null;
}

/**
 * The content of the first CDATA element at or after `from`, with consecutive sections joined (the prompt builder
 * splits a `]]>` in content across two of them).
 * @param {string} text
 */
export function cdataContent(text, from = 0) {
  let at = text.indexOf(CDATA_OPEN, from);
  if (at < 0) return '';
  let content = '';
  while (text.startsWith(CDATA_OPEN, at)) {
    const start = at + CDATA_OPEN.length;
    const end = text.indexOf(CDATA_CLOSE, start);
    if (end < 0) return content + text.slice(start);
    content += text.slice(start, end);
    at = end + CDATA_CLOSE.length;
  }
  return content;
}

/** @type {Record<string, string>} */
const ENTITIES = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", '#10': '\n', '#13': '\r' };

/**
 * Undoes the prompt builder's attribute escaping.
 * @param {string} value
 */
export function unescapeAttribute(value) {
  return value.replace(/&(amp|lt|gt|quot|apos|#10|#13);/g, (_, /** @type {string} */ name) => ENTITIES[name] ?? '');
}

/**
 * The prompt's `<section>` element (C9): its id, its mode, its title (the "Section: " line), its blocks in order with
 * their type and Markdown, and where the element ends. The blocks are read one by one, through each one's CDATA, so
 * nothing in a block's Markdown can pass for markup.
 * @param {string} prompt
 * @returns {Section}
 */
export function sectionOf(prompt) {
  const open = /<section id="([^"]*)"(?: mode="([^"]*)")?[^>]*>/.exec(prompt);
  if (!open) return { section: null, mode: null, title: null, blocks: [], end: prompt.length };
  /** @type {Block[]} */
  const blocks = [];
  const tag = /\s*<block id="([^"]*)"(?: type="([^"]*)")?[^>]*>/y;
  let at = open.index + open[0].length;
  for (;;) {
    tag.lastIndex = at;
    const block = tag.exec(prompt);
    if (!block) break;
    at = tag.lastIndex;
    let markdown = '';
    while (prompt.startsWith(CDATA_OPEN, at)) {
      const close = prompt.indexOf(CDATA_CLOSE, at + CDATA_OPEN.length);
      if (close < 0) {
        at = prompt.length;
        break;
      }
      markdown += prompt.slice(at + CDATA_OPEN.length, close);
      at = close + CDATA_CLOSE.length;
    }
    blocks.push({ id: unescapeAttribute(block[1] ?? ''), type: unescapeAttribute(block[2] ?? ''), markdown });
    if (!prompt.startsWith('</block>', at)) break;
    at += '</block>'.length;
  }
  const close = /\s*<\/section>/y;
  close.lastIndex = at;
  const end = close.exec(prompt) ? close.lastIndex : at;
  return { section: unescapeAttribute(open[1] ?? ''), mode: open[2] ?? null, title: titleOf(prompt.slice(0, open.index)), blocks, end };
}

/**
 * The section's title: the "Section: " line that the "Instruction: " line follows (C9's task lines), with the
 * builder's text escaping (&amp; &lt; &gt;) undone. Null when there is none.
 * @param {string} text the prompt before the section element
 */
export function titleOf(text) {
  /** @type {string | null} */
  let title = null;
  for (const match of text.matchAll(/^Section: (.*)\r?\n(?=Instruction: )/gm)) title = match[1] ?? '';
  return title === null ? null : title.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&');
}

/** @param {string} text */
const collapse = (text) => text.trim().replace(/\s+/g, ' ').toLowerCase();

/**
 * C2 text normalization, as doc-core's `normalizeText` (the projection's block text goes through it): NFKC, curly
 * quotes to straight, en and em dashes to `-`, non-breaking spaces to spaces, whitespace runs to one space, trimmed.
 * @param {string} text
 */
export function normalizeText(text) {
  return text
    .normalize('NFKC')
    .replace(/[\u2018\u2019\u201A\u201B]/g, "'")
    .replace(/[\u201C\u201D\u201E\u201F]/g, '"')
    .replace(/[\u2013\u2014]/g, '-')
    .replace(/\u00A0/g, ' ')
    .replace(/[\t\n\v\f\r \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]+/g, ' ')
    .trim();
}

/** The inline HTML doc-core reads as marks (`<u>` is how it writes underline). */
const INLINE_TAG = /^<\/?(?:u|strong|em)>/i;

/**
 * The text of a line of inline Markdown (C2's dialect, as doc-core writes it): emphasis, strikethrough, highlight and
 * code delimiters and `<u>` tags dropped, links and images reduced to their text (a mention `@[label](…)` to
 * `@label`), backslash escapes undone, and a code span's content kept as it is. doc-core escapes these characters when
 * they are text, so an unescaped one is markup.
 * @param {string} markdown
 * @returns {string}
 */
export function inlineText(markdown) {
  let out = '';
  let i = 0;
  while (i < markdown.length) {
    const c = markdown[i] ?? '';
    const rest = markdown.slice(i);
    if (c === '\\' && /^[!-/:-@[-`{-~]$/.test(markdown[i + 1] ?? '')) {
      out += markdown[i + 1];
      i += 2;
    } else if (c === '`') {
      const fence = /^`+/.exec(rest)?.[0] ?? '`';
      const close = markdown.indexOf(fence, i + fence.length);
      if (close < 0) {
        out += fence;
        i += fence.length;
      } else {
        out += markdown.slice(i + fence.length, close);
        i = close + fence.length;
      }
    } else if (c === '[' || (c === '!' && markdown[i + 1] === '[')) {
      const link = /^!?\[((?:\\.|[^\]\\])*)\]\((?:\\.|[^)\\])*\)/.exec(rest);
      if (link) {
        out += inlineText(link[1] ?? '');
        i += link[0].length;
      } else {
        out += c;
        i += 1;
      }
    } else if (c === '<' && INLINE_TAG.test(rest)) {
      i += /^<[^>]*>/.exec(rest)?.[0].length ?? 1;
    } else if (c === '*' || c === '_' || c === '~') {
      i += /^([*_~])\1*/.exec(rest)?.[0].length ?? 1;
    } else if (rest.startsWith('==')) {
      i += /^=+/.exec(rest)?.[0].length ?? 2;
    } else {
      out += c;
      i += 1;
    }
  }
  return out;
}

/**
 * A heading's plain text, as the projection gives SectionLayout: its Markdown without the leading #s, read as inline
 * Markdown, C2 normalized.
 * @param {string} markdown
 */
export function headingText(markdown) {
  return normalizeText(inlineText(markdown.replace(/^\s*#+/, '')));
}

/**
 * Whether a block is the section's title: a heading whose plain text equals the title, whitespace collapsed,
 * case-insensitively (C8's title rule, as SectionLayout compares the projection's block text).
 * @param {Block | undefined} block
 * @param {string | null} title
 */
export function isTitle(block, title) {
  return !!block && title !== null && block.type === 'heading' && collapse(headingText(block.markdown)) === collapse(title);
}

const PLACEHOLDERS = new Set(['_Arxtic fills this in._', '*Arxtic fills this in.*', '']);

/**
 * A placeholder paragraph: exactly the placeholder Markdown, or empty (C8).
 * @param {Block} block
 */
export function isPlaceholder(block) {
  return block.type === 'paragraph' && PLACEHOLDERS.has(block.markdown.trim());
}

/**
 * The n-th word of the letter counter: aa, ab, ... az, ba, ... zz, baa, ...
 * @param {number} n 1 or more
 */
export function word(n) {
  let k = n - 1;
  let letters = '';
  do {
    letters = String.fromCharCode(97 + (k % 26)) + letters;
    k = Math.floor(k / 26);
  } while (k > 0);
  return letters.padStart(2, 'a');
}

/**
 * The `<text>` content of the source with key s1, looked for only after the section element (`from`), so nothing in a
 * block can pass for a source. Null when the prompt has none.
 * @param {string} prompt
 * @param {number} from where the section element ends
 */
export function s1Text(prompt, from = sectionOf(prompt).end) {
  const match = /<source key="s1"[^>]*>\s*<text>/g;
  match.lastIndex = from;
  const found = match.exec(prompt);
  return found ? cdataContent(prompt, found.index + found[0].length) : null;
}

/**
 * The C8 patch for a section prompt; `n` is the section's call number.
 * @param {string} prompt
 * @param {number} n
 * @returns {BlockPatch}
 */
export function blockPatch(prompt, n) {
  const { mode, title, blocks, end } = sectionOf(prompt);
  if (blocks.length === 0) return { changed: false, summary: '', edits: [] };
  const text = s1Text(prompt, end);
  const quote = text === null ? null : firstLineQuote(text);
  const citations = quote === null ? [] : [{ source: 's1', quote }];
  /** @type {Edit} */
  let edit;
  if (mode === 'AddItems') {
    edit = { op: 'insert_after', block: blocks[blocks.length - 1]?.id ?? '', markdown: `- Stub item ${word(n)}`, citations };
  } else {
    const content = isTitle(blocks[0], title) ? blocks.slice(1) : blocks;
    const target = content.find(isPlaceholder) ?? content[0];
    const markdown = `Updated by the stub model, run ${word(n)}.`;
    edit = target
      ? { op: 'replace', block: target.id, markdown, citations }
      : { op: 'insert_after', block: blocks[0]?.id ?? '', markdown, citations };
  }
  return { changed: true, summary: 'Updated by the stub model.', edits: [edit] };
}

// ---- The assistant's steps (C28.6) ----
export const ASSISTANT_SCHEMA = 'assistant_step';

/**
 * The prompt with every CDATA section blanked out (same length), so markup found in it is markup, never text from a
 * document or source.
 * @param {string} prompt
 */
export function markupOf(prompt) {
  return prompt.replace(/<!\[CDATA\[[\s\S]*?\]\]>/g, (m) => ' '.repeat(m.length));
}

/**
 * The citation an answer carries: the first whole line of s1's text, else of the first block read_document gave.
 * @param {string} prompt
 * @param {string} markup
 * @returns {{ key: string, quote: string }[]}
 */
function assistantCitations(prompt, markup) {
  const source = /<source key="s1"[^>]*>\s*<text>/.exec(markup);
  if (source) {
    const quote = firstLineQuote(cdataContent(prompt, source.index + source[0].length));
    if (quote !== null) return [{ key: 's1', quote }];
  }
  for (const block of readBlocks(prompt, markup)) {
    const quote = firstLineQuote(block.markdown);
    if (quote !== null) return [{ key: block.id, quote }];
  }
  return [];
}

/**
 * The blocks of the first read_document result, in order, with whether they are in a live section.
 * @param {string} prompt
 * @param {string} markup
 */
function readBlocks(prompt, markup) {
  const result = /<tool_result name="read_document"[^>]*>/.exec(markup);
  if (!result) return [];
  const end = markup.indexOf('</tool_result>', result.index);
  const pattern = /<block id="([^"]*)"[^>]*?( live_section="[^"]*")?>/g;
  pattern.lastIndex = result.index;
  /** @type {{ id: string, live: boolean, markdown: string }[]} */
  const blocks = [];
  for (let match = pattern.exec(markup); match && (end < 0 || match.index < end); match = pattern.exec(markup)) {
    blocks.push({ id: unescapeAttribute(match[1] ?? ''), live: Boolean(match[2]), markdown: cdataContent(prompt, match.index + match[0].length) });
  }
  return blocks;
}

/**
 * The assistant's next step for a prompt (C28.6). Stateless: what it does follows from the steps in the prompt.
 * @param {string} prompt
 */
export function assistantStep(prompt) {
  const markup = markupOf(prompt);
  const mode = /^\s*<request mode="([a-z_]+)">/.exec(markup)?.[1] ?? 'ask';
  if (!markup.includes('<tool_result name="read_document"')) return { kind: 'tool', tool: 'read_document', args: {} };
  if (mode === 'refine') {
    const selection = markup.indexOf('<selection>');
    const block = selection < 0 ? null : /<block id="([^"]*)"/.exec(markup.slice(selection));
    const id = block ? unescapeAttribute(block[1] ?? '') : (readBlocks(prompt, markup)[0]?.id ?? '');
    return {
      kind: 'edits',
      summary: 'Refined by the stub model.',
      edits: [{ op: 'replace', block: id, markdown: 'Refined by the stub model.', citations: [] }],
    };
  }
  if (mode === 'suggest_sections') {
    const first = readBlocks(prompt, markup).find((b) => !b.live);
    return {
      kind: 'sections',
      sections: [
        {
          title: 'Stub section',
          instruction: 'Keep this current from its sources.',
          mode: 'KeepCurrent',
          blocks: first ? [first.id] : [],
          sources: /<source key="s1"/.test(markup) ? [{ key: 's1' }] : [],
        },
      ],
    };
  }
  const citations = assistantCitations(prompt, markup);
  if (mode === 'check') {
    const blocks = readBlocks(prompt, markup).filter((b) => !b.live);
    const block = blocks.find((b) => !b.markdown.startsWith('#')) ?? blocks[0];
    return {
      kind: 'answer',
      answer: 'Checked by the stub model.',
      citations,
      summary: 'Corrected by the stub model.',
      edits: block ? [{ op: 'replace', block: block.id, markdown: 'Corrected by the stub model.', citations: [] }] : [],
    };
  }
  if (mode === 'draft') return { kind: 'answer', answer: 'Drafted by the stub model.', summary: 'Stub draft', citations, sections: [] };
  return { kind: 'answer', answer: 'Answered by the stub model.', citations };
}
// ---- end of the assistant's steps ----

// ---- Ask your workspace (C49.6) ----
export const WORKSPACE_SCHEMA = 'workspace_answer';
export const WORKSPACE_ANSWER = 'Answered from the workspace by the stub model.';

/**
 * The answer to a question to the workspace: always WORKSPACE_ANSWER, citing the first whole line of the first passage
 * block (in prompt order, by its key) that has one; no citation when none has. Markup inside CDATA is text.
 * @param {string} prompt
 */
export function workspaceAnswer(prompt) {
  const markup = markupOf(prompt);
  const pattern = /<block key="([^"]*)"[^>]*>/g;
  for (let match = pattern.exec(markup); match; match = pattern.exec(markup)) {
    const quote = firstLineQuote(cdataContent(prompt, match.index + match[0].length));
    if (quote !== null) return { answer: WORKSPACE_ANSWER, citations: [{ key: unescapeAttribute(match[1] ?? ''), quote }] };
  }
  return { answer: WORKSPACE_ANSWER, citations: [] };
}
// ---- end of Ask your workspace ----

/**
 * The source digest's excerpts: the first line of the source (the CDATA after "The source:").
 * @param {string} prompt
 */
export function excerpts(prompt) {
  const at = prompt.indexOf('The source:');
  return { excerpts: at < 0 ? '' : firstLine(cdataContent(prompt, at)) };
}

// ---- Embeddings (C43.7) ----
export const EMBED_MODEL = 'e2e-arxtic-embed';
export const EMBEDDINGS_SCHEMA = 'embeddings';
export const EMBED_DIMENSIONS = 768;
const MAX_EMBED_INPUTS = 2048;
const MAX_EMBED_DIMENSIONS = 16000;

/**
 * The lowercase words of a text: runs of letters and digits.
 * @param {string} text
 */
export function embedWords(text) {
  return text.toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? [];
}

/**
 * FNV-1a (32 bits) of a word's UTF-8 bytes.
 * @param {string} word
 */
export function fnv1a(word) {
  let hash = 0x811c9dc5;
  for (const byte of Buffer.from(word, 'utf8')) {
    hash ^= byte;
    hash = Math.imul(hash, 0x01000193) >>> 0;
  }
  return hash >>> 0;
}

/**
 * The stub's embedding of a text: hashed word counts, normalized to a unit vector.
 * @param {string} text
 * @param {number} dimensions
 */
export function embed(text, dimensions = EMBED_DIMENSIONS) {
  const vector = new Array(dimensions).fill(0);
  const words = embedWords(text);
  for (const w of words) vector[fnv1a(w) % dimensions] += 1;
  if (words.length === 0) vector[0] = 1;
  const norm = Math.sqrt(vector.reduce((sum, v) => sum + v * v, 0));
  return vector.map((v) => v / norm);
}

/**
 * The reply to an embeddings request, or the error to send.
 * @param {any} body
 * @returns {{ status: number, message?: string, code?: string, inputs?: string[], reply?: unknown }}
 */
export function embeddingsReply(body) {
  if (body === null || typeof body !== 'object' || Array.isArray(body)) return { status: 400, message: 'The body is not a JSON object.', code: 'invalid_json' };
  if (body.model !== EMBED_MODEL) return { status: 404, message: `The model \`${body.model}\` does not exist; use ${EMBED_MODEL}.`, code: 'model_not_found' };
  const inputs = typeof body.input === 'string' ? [body.input] : body.input;
  if (!Array.isArray(inputs) || inputs.length === 0 || inputs.length > MAX_EMBED_INPUTS || !inputs.every((i) => typeof i === 'string'))
    return { status: 400, message: `input is a string or 1 to ${MAX_EMBED_INPUTS} strings.`, code: 'invalid_input' };
  const dimensions = body.dimensions ?? EMBED_DIMENSIONS;
  if (!Number.isInteger(dimensions) || dimensions < 1 || dimensions > MAX_EMBED_DIMENSIONS)
    return { status: 400, message: `dimensions is an integer from 1 to ${MAX_EMBED_DIMENSIONS}.`, code: 'invalid_dimensions' };
  if (body.encoding_format !== undefined && body.encoding_format !== 'float')
    return { status: 400, message: 'The stub model only returns float embeddings.', code: 'invalid_encoding_format' };
  const words = inputs.reduce((sum, i) => sum + embedWords(i).length, 0);
  return {
    status: 200,
    inputs,
    reply: {
      object: 'list',
      data: inputs.map((input, index) => ({ object: 'embedding', index, embedding: embed(input, dimensions) })),
      model: EMBED_MODEL,
      usage: { prompt_tokens: words, total_tokens: words },
    },
  };
}
// ---- end of embeddings ----

/**
 * The text of a chat message (a string, or OpenAI content parts).
 * @param {unknown} content
 */
function messageText(content) {
  if (typeof content === 'string') return content;
  if (Array.isArray(content)) return content.map((part) => (typeof part?.text === 'string' ? part.text : '')).join('');
  return '';
}

/** A stub model with its own counters and call log. `handle` serves one request. */
export function createStubModel() {
  /** @type {Call[]} */
  const calls = [];
  /** @type {Map<string, number>} */
  const perSection = new Map();
  let plain = 0;
  let seq = 0;
  let completions = 0;

  /** @param {http.ServerResponse} res @param {number} status @param {unknown} body */
  const send = (res, status, body) => {
    res.writeHead(status, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(body));
  };
  /** @param {http.ServerResponse} res @param {number} status @param {string} message @param {string} code */
  const error = (res, status, message, code, type = 'invalid_request_error') =>
    send(res, status, { error: { message, type, param: null, code } });

  /** @param {http.IncomingMessage} req @returns {Promise<string>} */
  const read = (req) =>
    new Promise((resolve, reject) => {
      /** @type {Buffer[]} */
      const chunks = [];
      let size = 0;
      req.on('data', (/** @type {Buffer} */ chunk) => {
        size += chunk.length;
        if (size > MAX_BODY) {
          reject(Object.assign(new Error('The request body is too large.'), { status: 413 }));
          req.destroy();
        } else chunks.push(chunk);
      });
      req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
      req.on('error', reject);
    });

  /** @param {any} body */
  function complete(body) {
    const prompt = /** @type {any[]} */ (body.messages ?? [])
      .filter((m) => m?.role === 'user')
      .map((m) => messageText(m.content))
      .join('\n');
    const format = body.response_format;
    const schema = format?.type === 'json_schema' ? (format.json_schema?.name ?? '') : null;
    let content;
    let section = null;
    let n = null;
    if (schema === EXCERPTS_SCHEMA) {
      content = JSON.stringify(excerpts(prompt));
    } else if (schema === ASSISTANT_SCHEMA) {
      content = JSON.stringify(assistantStep(prompt));
    } else if (schema === WORKSPACE_SCHEMA) {
      content = JSON.stringify(workspaceAnswer(prompt));
    } else if (schema !== null) {
      section = sectionOf(prompt).section;
      const key = section ?? '';
      n = (perSection.get(key) ?? 0) + 1;
      perSection.set(key, n);
      content = JSON.stringify(blockPatch(prompt, n));
    } else {
      n = ++plain;
      content = `Stub reply #${n}.`;
    }
    calls.push({ seq: ++seq, at: new Date().toISOString(), model: body.model, schema, section, n, prompt, content });
    return {
      id: `chatcmpl-stub-${++completions}`,
      object: 'chat.completion',
      created: Math.floor(Date.now() / 1000),
      model: MODEL,
      choices: [{ index: 0, message: { role: 'assistant', content, refusal: null }, finish_reason: 'stop' }],
      usage: { ...USAGE },
    };
  }

  /** @param {http.IncomingMessage} req @param {http.ServerResponse} res */
  async function handle(req, res) {
    const url = new URL(req.url ?? '/', 'http://stub');
    const path = url.pathname;
    if (req.method === 'GET' && path === '/health') return send(res, 200, { status: 'ok' });
    if (req.method === 'GET' && path === '/_calls') {
      const schema = url.searchParams.get('schema');
      const section = url.searchParams.get('section');
      const since = Number(url.searchParams.get('since') ?? 0);
      return send(
        res,
        200,
        calls.filter(
          (c) => c.seq > since && (schema === null || c.schema === schema) && (section === null || c.section === section)
        )
      );
    }
    if (req.method === 'GET' && (path === '/v1/models' || path === '/models')) {
      return send(res, 200, { object: 'list', data: [{ id: MODEL, object: 'model', created: 0, owned_by: 'arxtic-e2e' }] });
    }
    // ---- Embeddings (C43.7) ----
    if (path === '/v1/embeddings' || path === '/embeddings') {
      if (req.method !== 'POST') return error(res, 405, 'Use POST.', 'method_not_allowed');
      let body;
      try {
        body = JSON.parse(await read(req));
      } catch (e) {
        const status = /** @type {StatusError} */ (e).status;
        return status ? error(res, status, /** @type {Error} */ (e).message, 'too_large') : error(res, 400, 'The body is not JSON.', 'invalid_json');
      }
      const result = embeddingsReply(body);
      if (result.status !== 200) return error(res, result.status, result.message ?? '', result.code ?? 'invalid_request');
      const inputs = result.inputs ?? [];
      calls.push({ seq: ++seq, at: new Date().toISOString(), model: body.model, schema: EMBEDDINGS_SCHEMA, section: null, n: inputs.length,
        prompt: inputs.join('\n'), content: '' });
      return send(res, 200, result.reply);
    }
    // ---- end of embeddings ----
    if (path !== '/v1/chat/completions' && path !== '/chat/completions') return error(res, 404, `No route ${path}.`, 'not_found');
    if (req.method !== 'POST') return error(res, 405, 'Use POST.', 'method_not_allowed');

    /** @type {any} */
    let body;
    try {
      body = JSON.parse(await read(req));
    } catch (e) {
      const status = /** @type {StatusError} */ (e).status;
      return status
        ? error(res, status, /** @type {Error} */ (e).message, 'too_large')
        : error(res, 400, 'The body is not JSON.', 'invalid_json');
    }
    if (body === null || typeof body !== 'object' || Array.isArray(body)) return error(res, 400, 'The body is not a JSON object.', 'invalid_json');
    if (body.model !== MODEL) return error(res, 404, `The model \`${body.model}\` does not exist; use ${MODEL}.`, 'model_not_found');
    if (!Array.isArray(body.messages) || body.messages.length === 0) return error(res, 400, 'messages is required.', 'invalid_messages');
    if (body.stream === true) return error(res, 400, 'The stub model does not stream.', 'stream_unsupported');
    return send(res, 200, complete(body));
  }

  return { handle, calls };
}

/**
 * Starts the server; resolves once it listens.
 * @returns {Promise<{ server: http.Server, handle: (req: http.IncomingMessage, res: http.ServerResponse) => Promise<void>, calls: Call[] }>}
 */
export function startStubModel(port = Number(process.env.PORT ?? 8080), host = process.env.STUB_HOST || '127.0.0.1') {
  const stub = createStubModel();
  const server = http.createServer((req, res) => {
    stub.handle(req, res).catch((e) => {
      if (!res.headersSent) res.writeHead(500, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: { message: String(e instanceof Error ? e.message : e), type: 'server_error', code: 'internal' } }));
    });
  });
  return new Promise((resolve) => server.listen(port, host, () => resolve({ server, ...stub })));
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const { server } = await startStubModel();
  const address = server.address();
  console.log(`stub model ${MODEL} on :${typeof address === 'object' && address ? address.port : ''}`);
  const stop = () => server.close(() => process.exit(0));
  process.on('SIGTERM', stop);
  process.on('SIGINT', stop);
}
