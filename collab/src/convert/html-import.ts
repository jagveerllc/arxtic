// HTML import: HTML → doc-core Markdown → document. Going through the Markdown dialect (C2) means an imported
// file gets exactly the rules every other import gets: only allowed link schemes, images only as arxtic-file,
// raw HTML as text. Turndown parses with domino, a DOM without scripts or network access. Elements the schema
// can't hold lose their markup and keep their text; scripts, styles, forms and media are dropped.
import TurndownService from 'turndown';
import { MENTION_KINDS, canonicalWhiteboard, dropEnd, fenceFor } from '@arxtic/doc-core';

type El = HTMLElement;

const SAFE_ID = /^[A-Za-z0-9_-]{1,64}$/;
const TONES: Record<string, string> = { info: 'NOTE', warning: 'WARNING', success: 'TIP', danger: 'CAUTION' };

const DROPPED = [
  'script', 'style', 'noscript', 'template', 'iframe', 'object', 'embed', 'head', 'title', 'meta', 'link', 'svg',
  'math', 'form', 'button', 'select', 'textarea', 'canvas', 'video', 'audio', 'caption',
] as const;

/** The nearest ancestor (or the element itself) with this tag name. */
function closest(node: Node | null, tag: string): El | null {
  for (let n: Node | null = node; n; n = n.parentNode) {
    if (n.nodeName === tag) return n as El;
  }
  return null;
}

/** The cells of a row, in order (only its own, not those of a nested table). */
const cellsOf = (row: El): El[] => Array.from(row.childNodes).filter((c): c is El => c.nodeName === 'TD' || c.nodeName === 'TH');

function alignment(cell: El): string {
  const value = (cell.getAttribute('align') ?? /text-align:\s*(left|center|right)/i.exec(cell.getAttribute('style') ?? '')?.[1] ?? '').toLowerCase();
  return value === 'center' ? ':---:' : value === 'right' ? '---:' : value === 'left' ? ':---' : '---';
}

/** A whiteboard figure (C2) as its ```whiteboard fence: the scene from `data-whiteboard`, kept as it may be. */
function whiteboardFence(node: El): string {
  const scene = canonicalWhiteboard(node.getAttribute('data-whiteboard'));
  const f = fenceFor(scene);
  return `\n\n${f}whiteboard\n${scene}\n${f}\n\n`;
}

function checkboxOf(item: El): HTMLInputElement | null {
  const box = item.querySelector('input[type="checkbox"]') as HTMLInputElement | null;
  return box && closest(box, 'LI') === item ? box : null;
}

/** The item has no words of its own before the list in it. */
function startsWithList(item: El): boolean {
  const first = Array.from(item.childNodes).find((n) => !(n as { isBlank?: boolean }).isBlank && (n.nodeType !== 3 || n.nodeValue?.trim()));
  return first?.nodeName === 'UL' || first?.nodeName === 'OL';
}

function createService(): TurndownService {
  const service = new TurndownService({
    headingStyle: 'atx',
    hr: '---',
    bulletListMarker: '-',
    codeBlockStyle: 'fenced',
    emDelimiter: '*',
    strongDelimiter: '**',
    linkStyle: 'inlined',
    // A whiteboard with no words is "blank" to Turndown, which would drop it before any rule sees it.
    blankReplacement: (_content, node) =>
      node.nodeName === 'FIGURE' && (node as El).hasAttribute('data-whiteboard')
        ? whiteboardFence(node as El)
        : (node as { isBlock?: boolean }).isBlock
          ? '\n\n'
          : '',
  });
  service.remove((node) => (DROPPED as readonly string[]).includes(node.nodeName.toLowerCase()));

  // Text must not read as markup in doc-core's dialect: `<` could start a live-section or details marker, and
  // `==` is highlight.
  const escape = service.escape.bind(service);
  service.escape = (text: string) => escape(text).replace(/</g, '\\<').replace(/==/g, '\\=\\=');

  service.addRule('lineBreak', { filter: 'br', replacement: () => '<br>' });
  service.addRule('strikethrough', {
    filter: ['del', 's', 'strike' as keyof HTMLElementTagNameMap],
    replacement: (content) => (content.trim() ? `~~${content}~~` : content),
  });
  service.addRule('underline', {
    filter: ['u', 'ins'],
    replacement: (content) => (content.trim() ? `<u>${content}</u>` : content),
  });
  service.addRule('highlight', {
    filter: ['mark'],
    replacement: (content) => (content.trim() ? `==${content}==` : content),
  });

  service.addRule('mermaid', {
    filter: (node) =>
      node.nodeName === 'PRE' &&
      (node.hasAttribute('data-mermaid') || /\blanguage-mermaid\b/.test(node.querySelector('code')?.getAttribute('class') ?? '')),
    replacement: (_content, node) => {
      const code = dropEnd(node.textContent ?? '', '\n');
      const f = fenceFor(code);
      return `\n\n${f}mermaid\n${code}\n${f}\n\n`;
    },
  });

  // A whiteboard copied or exported from Arxtic (C2): its scene is in data-whiteboard, the SVG is only its drawing.
  service.addRule('whiteboard', {
    filter: (node) => node.nodeName === 'FIGURE' && node.hasAttribute('data-whiteboard'),
    replacement: (_content, node) => whiteboardFence(node as El),
  });

  service.addRule('callout', {
    filter: (node) => node.nodeName === 'ASIDE' && node.hasAttribute('data-callout'),
    replacement: (content, node) => {
      const tone = TONES[(node as El).getAttribute('data-tone') ?? ''] ?? 'NOTE';
      const body = content.trim().split('\n').map((line) => (line ? `> ${line}` : '>')).join('\n');
      return `\n\n> [!${tone}]\n${body}\n\n`;
    },
  });

  service.addRule('summary', { filter: ['summary'], replacement: () => '' });
  service.addRule('details', {
    filter: ['details'],
    replacement: (content, node) => {
      const summary = Array.from(node.childNodes).find((c) => c.nodeName === 'SUMMARY');
      const title = service.escape((summary?.textContent ?? '').replace(/\s+/g, ' ').trim());
      return `\n\n<details>\n<summary>${title}</summary>\n\n${content.trim()}\n\n</details>\n\n`;
    },
  });

  service.addRule('mention', {
    filter: (node) => node.nodeName === 'SPAN' && node.hasAttribute('data-mention'),
    replacement: (content, node) => {
      const el = node as El;
      const kind = el.getAttribute('data-kind');
      const id = el.getAttribute('data-mention-id') ?? '';
      if (!MENTION_KINDS.some((k) => k === kind) || !SAFE_ID.test(id)) return content;
      const label = service.escape((el.getAttribute('data-label') ?? el.textContent ?? '').replace(/^@/, '').replace(/\s+/g, ' ').trim());
      return `@[${label}](arxtic-${kind}:${id})`;
    },
  });

  service.addRule('fileImage', {
    filter: (node) => node.nodeName === 'IMG' && SAFE_ID.test(node.getAttribute('data-file-id') ?? ''),
    replacement: (_content, node) => {
      const el = node as El;
      const alt = service.escape((el.getAttribute('alt') ?? '').replace(/\s+/g, ' ').trim());
      return `![${alt}](arxtic-file:${el.getAttribute('data-file-id')})`;
    },
  });

  // Lists, with task items: `- [x] text` when the item's own first control is a checkbox.
  service.addRule('listItem', {
    filter: 'li',
    replacement: (content, node, options) => {
      const item = node as El;
      const parent = item.parentNode as El | null;
      let prefix = `${options.bulletListMarker} `;
      if (parent?.nodeName === 'OL') {
        const start = Number.parseInt(parent.getAttribute('start') ?? '', 10);
        const index = Array.from(parent.children).indexOf(item);
        prefix = `${(Number.isFinite(start) ? start : 1) + index}. `;
      }
      const box = checkboxOf(item);
      let body = content.trimStart();
      if (body.endsWith('\n')) body = `${dropEnd(body, '\n')}\n`;
      if (box) body = `[${box.hasAttribute('checked') ? 'x' : ' '}] ${body}`;
      const indent = ' '.repeat(prefix.length);
      body = body.replace(/\n/g, `\n${indent}`);
      // `- 1. a` would read as an item with the words `1. a`.
      if (startsWithList(item)) body = `\n${indent}${body}`;
      return prefix + body + (item.nextSibling && !/\n$/.test(body) ? '\n' : '');
    },
  });
  service.addRule('checkbox', { filter: (node) => node.nodeName === 'INPUT', replacement: () => '' });

  // GFM tables. A table without a header row gets an empty one, as doc-core's own round trip does.
  service.addRule('tableCell', {
    filter: ['th', 'td'],
    replacement: (content) => ` ${content.trim().replace(/\n+/g, '<br>').replace(/\|/g, '\\|')} |`,
  });
  service.addRule('tableRow', {
    filter: 'tr',
    replacement: (content, node) => {
      const row = node as El;
      const line = `|${content}\n`;
      const table = closest(row.parentNode, 'TABLE');
      if (!table || table.querySelector('tr') !== row) return line;
      const cells = cellsOf(row);
      const separator = `|${cells.map((c) => ` ${alignment(c)} |`).join('')}\n`;
      if (cells.length > 0 && cells.every((c) => c.nodeName === 'TH')) return line + separator;
      return `|${cells.map(() => '  |').join('')}\n${separator}${line}`;
    },
  });
  // Table sections are only wrappers: as blocks they'd put a blank line between the header row and the body, which
  // splits the GFM table.
  service.addRule('tableSection', {
    filter: ['thead', 'tbody', 'tfoot'],
    replacement: (content) => content,
  });
  service.addRule('table', {
    filter: 'table',
    replacement: (content) => `\n\n${dropEnd(content.replace(/^\n+/, ''), '\n')}\n\n`,
  });

  return service;
}

let service: TurndownService | null = null;

/** HTML (a fragment or a whole page) as Markdown in doc-core's dialect. */
export function htmlToMarkdown(html: string): string {
  service ??= createService();
  return service.turndown(html);
}
