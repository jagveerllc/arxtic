import type { Config, DOMPurify } from 'dompurify';
import type * as JsYaml from 'js-yaml';
import type { MermaidConfig } from 'mermaid';
import type { PageTheme } from '@/core/config/page-theme';

/** A diagram never asks for input, so it has no form controls. */
const FORM_TAGS = [
  'form',
  'input',
  'button',
  'select',
  'textarea',
  'option',
  'optgroup',
  'datalist',
  'fieldset',
  'output',
];

/**
 * How Mermaid sanitizes label HTML (`dompurifyConfig`), replacing its default (`FORBID_TAGS: ['style']`). Mermaid
 * lays a diagram out in the live page before returning it, so a label that loads something would load it then:
 * labels get no media, styles, frames or form controls, and no attribute that fetches or styles.
 */
export const MERMAID_LABELS: Config = {
  FORBID_TAGS: [
    'img',
    'image',
    'picture',
    'source',
    'video',
    'audio',
    'track',
    'style',
    'link',
    'iframe',
    'object',
    'embed',
    ...FORM_TAGS,
  ],
  FORBID_ATTR: [
    'style',
    'src',
    'srcset',
    'href',
    'xlink:href',
    'poster',
    'background',
    'action',
    'formaction',
  ],
};

/**
 * Mermaid's secure keys (a diagram's `%%{init}%%` can't set them): its own, and the options that write CSS
 * (`themeCSS`, `fontFamily`, `altFontFamily`, which could hold `url(…)`) or loosen the label sanitizer.
 */
export const MERMAID_SECURE = [
  'secure',
  'securityLevel',
  'startOnLoad',
  'maxTextSize',
  'suppressErrorRendering',
  'maxEdges',
  'themeCSS',
  'fontFamily',
  'altFontFamily',
  'dompurifyConfig',
];

/**
 * Mermaid's settings, the same in the editor and on public pages: the strict security level, the page's theme, labels sanitized with `MERMAID_LABELS`, and the secure keys of `MERMAID_SECURE`. Mermaid 12 changed how diagrams look
 * by default (ELK layout, the `neo` look, labels wrapped at 120 px in nodes at least 120 px wide); Mermaid 11's
 * defaults stay here (dagre, classic, 200 px, no minimum), so diagrams written before look as they did. Mind maps, which
 * Mermaid lays out with cose-bilkent only when no layout is set, are drawn as trees. A diagram can still choose any of
 * these in its front matter (`layout: elk`, `layout: cose-bilkent`, `look: neo`).
 */
export const mermaidSettings = (theme: PageTheme): MermaidConfig => ({
  startOnLoad: false,
  securityLevel: 'strict',
  theme: theme === 'light' ? 'default' : 'dark',
  // Mermaid's own dark label background leaves the text on an arrow just under 4.5:1.
  themeVariables: theme === 'light' ? {} : { edgeLabelBackground: '#1f2937' },
  layout: 'dagre',
  look: 'classic',
  flowchart: { wrappingWidth: 200, minNodeWidth: 0 },
  state: { wrappingWidth: 200, minNodeWidth: 0 },
  fontFamily: 'inherit',
  secure: MERMAID_SECURE,
  dompurifyConfig: MERMAID_LABELS,
});

/**
 * js-yaml, as Mermaid loads shape data with it. Mermaid 12.4.1 bundles 4.3.2; 4.3.3 only writes sequence keys of more
 * than 20 items or 256 characters differently (cut short with `...`), and no such key reads as `img`.
 */
export type Yaml = Pick<typeof JsYaml, 'load' | 'JSON_SCHEMA'>;

/**
 * One shape-data block (`@{ … }`) as Mermaid's flowchart lexer reads it: from `@{` to the first `}` outside a
 * double-quoted string (which has no escapes), with each line break inside a string, and the space after it, read
 * as `<br/>`. Returns the block's end and its text.
 */
function shapeData(source: string, open: number): { end: number; metadata: string } {
  let metadata = '';
  for (let i = open + 2; i < source.length; i++) {
    const c = source[i]!;
    if (c === '"') {
      const close = source.indexOf('"', i + 1);
      const text = source
        .slice(i + 1, close < 0 ? source.length : close)
        .replace(/\n\s*/g, '<br/>');
      metadata += close < 0 ? `"${text}` : `"${text}"`;
      if (close < 0) return { end: source.length, metadata };
      i = close;
    } else if (c === '}') {
      return { end: i + 1, metadata };
    } else {
      metadata += c;
    }
  }
  return { end: source.length, metadata };
}

/** The block's data as Mermaid's flowchart parser loads it (`addVertex`: braces around a one-line block, js-yaml's JSON schema). */
function load(metadata: string, yaml: Yaml): unknown {
  return yaml.load(metadata.includes('\n') ? `${metadata}\n` : `{\n${metadata}\n}`, {
    schema: yaml.JSON_SCHEMA,
  });
}

/** The block's data when it has an `img`; null otherwise, or when it doesn't load (Mermaid refuses it too). */
function withImage(metadata: string, yaml: Yaml): Record<string, unknown> | null {
  let doc: unknown;
  try {
    doc = load(metadata, yaml);
  } catch {
    return null;
  }
  return doc &&
    typeof doc === 'object' &&
    !Array.isArray(doc) &&
    (doc as Record<string, unknown>)['img']
    ? (doc as Record<string, unknown>)
    : null;
}

/** One pass: every block with an `img` is written back as JSON without it. */
function withoutImages(source: string, yaml: Yaml): string {
  let out = '';
  let from = 0;
  for (let at = source.indexOf('@{'); at >= 0; at = source.indexOf('@{', at + 2)) {
    if (at < from) continue;
    const { end, metadata } = shapeData(source, at);
    const doc = withImage(metadata, yaml);
    if (!doc) continue;
    const { img: _img, ...rest } = doc;
    out += `${source.slice(from, at)}@{${JSON.stringify(rest).slice(1, -1)}}`;
    from = end;
  }
  return from === 0 ? source : out + source.slice(from);
}

// Mermaid's own preprocessing (`preprocessDiagram`, Mermaid 12.4.1), so the blocks are split in the text its lexer
// reads: line endings and tag attributes (`cleanupText`), front matter, directives, then comment lines. Mermaid 12 finds
// front matter with a linear scanner (`matchFrontMatter`) that matches exactly what this regex matches.
const FRONT_MATTER = /^([^\S\n\r]*)-{3}\s*[\n\r](.*?)[\n\r]\1-{3}\s*[\n\r]+/s;
// Mermaid's directive pattern. An unclosed `%%{` runs to the end of the text, as it does in Mermaid: the rest of the
// source becomes that directive, so the diagram isn't drawn (the safe direction).
const DIRECTIVE = /%{2}{\s*(?:(\w+)\s*:|(\w+))\s*(?:(\w+)|((?:(?!}%{2}).|\r?\n)*))?\s*(?:}%{2})?/gi;
const COMMENT_LINE = /^\s*%%(?!{)[^\n]+\n?/gm;

/**
 * A source as Mermaid preprocesses it: `head` holds its front matter and directives, which Mermaid reads as
 * configuration wherever they are, and `body` the text Mermaid's lexer then reads. `head + body` preprocesses back to
 * the same body and configuration.
 */
function preprocessed(source: string): { head: string; body: string } {
  const cleaned = source
    .replace(/\r\n?/g, '\n')
    .replace(
      /<(\w+)([^>]*)>/g,
      (_tag, name: string, attributes: string) =>
        `<${name}${attributes.replace(/="([^"]*)"/g, "='$1'")}>`
    );
  const front = FRONT_MATTER.exec(cleaned);
  const rest = front ? cleaned.slice(front[0].length) : cleaned;
  const directives = rest.match(DIRECTIVE) ?? [];
  const body = rest.replace(DIRECTIVE, '').replace(COMMENT_LINE, '').trimStart();
  return { head: (front?.[0] ?? '') + directives.map((d) => `${d}\n`).join(''), body };
}

/**
 * Throws when a shape-data block still holds what Mermaid might read differently (`%%`, or a carriage return), or
 * doesn't load at all (Mermaid would refuse it too).
 */
function requireReadable(body: string, yaml: Yaml): void {
  for (let at = body.indexOf('@{'); at >= 0; at = body.indexOf('@{', at + 2)) {
    const { metadata } = shapeData(body, at);
    if (metadata.includes('%%') || metadata.includes('\r'))
      throw new Error($localize`its shape data can't be read safely.`);
    try {
      load(metadata, yaml);
    } catch {
      throw new Error($localize`its shape data can't be read.`);
    }
  }
}

/**
 * The source Mermaid draws: an image shape's `img` (`A@{ img: "https://…" }`), which Mermaid loads itself while
 * drawing, is removed, so the shape is drawn without it. The source is first preprocessed as Mermaid preprocesses it
 * (so comments, directives and line endings can't hide a block's end), and each shape-data block is read as Mermaid
 * reads it (its lexer, then js-yaml), so no way of writing the key (quoted, escaped, `? img :`, an anchor or a tag)
 * slips past. Blocks written back are checked again until nothing changes. A source that doesn't settle, or whose
 * shape data still holds `%%` or a carriage return or doesn't load, isn't drawn. Mermaid gets this preprocessed text, and the document
 * keeps its source as written.
 */
export function localDiagramSource(source: string, yaml: Yaml): string {
  const { head, body } = preprocessed(source);
  let current = body;
  for (let round = 0; round < 4; round++) {
    const next = withoutImages(current, yaml);
    if (next === current) {
      requireReadable(current, yaml);
      return head + current;
    }
    current = next;
  }
  throw new Error($localize`its shape data can't be read safely.`);
}

/** Attributes that make the browser fetch something. Links (`<a href>`) only navigate, and keep web addresses. */
const FETCHING_ATTRIBUTES = new Set([
  'src',
  'srcset',
  'href',
  'xlink:href',
  'poster',
  'background',
  'action',
  'formaction',
  'data',
  'lowsrc',
  'dynsrc',
]);

/** CSS that fetches: `url(…)` (anything but a `#fragment` in the diagram), `image-set(…)` and `@import`. */
function fetchesElsewhere(css: string): boolean {
  const plain = unescapeCss(css.replace(/\/\*[\s\S]*?(?:\*\/|$)/g, ''));
  if (/@import|image-set\s*\(/i.test(plain)) return true;
  for (const match of plain.matchAll(/url\s*\(\s*(['"]?)([^'")]*)/gi)) {
    if (!match[2]!.trim().startsWith('#')) return true;
  }
  return false;
}

/** CSS with its escapes decoded (`u\72l(` is `url(`), for checking only. */
function unescapeCss(css: string): string {
  return css.replace(
    /\\(?:([0-9a-fA-F]{1,6})[ \t\n\r\f]?|([^\n\r\f0-9a-fA-F]))/g,
    (_, hex: string | undefined, char: string | undefined) =>
      hex ? String.fromCodePoint(Math.min(parseInt(hex, 16) || 0xfffd, 0x10ffff)) : (char ?? '')
  );
}

/**
 * CSS that loads nothing from elsewhere: external `url(…)` and `image-set(…)` become `none`, `@import` goes. Null when
 * that can't be done safely (escapes or comments could hide what the rewrite looks for): the CSS is dropped.
 */
export function localCss(css: string): string | null {
  if (!fetchesElsewhere(css)) return css;
  if (/\\|\/\*/.test(css)) return null;
  const rewritten = css
    .replace(/@import[^;]*;?/gi, '')
    .replace(/(?:-webkit-)?image-set\s*\([^)]*\)/gi, 'none')
    .replace(/url\s*\(\s*(['"]?)([^'")]*)\1\s*\)/gi, (whole, _quote, target: string) =>
      target.trim().startsWith('#') ? whole : 'none'
    );
  return fetchesElsewhere(rewritten) ? null : rewritten;
}

/** Mermaid's own final pass (`securityLevel: 'strict'`), and no form controls. */
const CONFIG: Config = {
  ADD_TAGS: ['foreignobject'],
  ADD_ATTR: ['dominant-baseline'],
  HTML_INTEGRATION_POINTS: { foreignobject: true },
  FORBID_TAGS: FORM_TAGS,
};

/**
 * A second sanitizer pass over the SVG Mermaid renders, before it's inserted: Mermaid's strict level removes scripts
 * and handlers, but keeps images, styles and HTML labels that load from elsewhere. This pass keeps the diagram and
 * drops whatever would fetch: `src` and `href` (other than `#fragment` references) on images, `<image>`, `<use>` and
 * anything else but links; `url(…)` pointing elsewhere in `style` attributes, presentation attributes and `<style>`;
 * and form controls. Its own DOMPurify instance, so Mermaid's hooks and these never meet. Returns nodes to insert,
 * never markup to parse again.
 */
export function diagramSanitizer(createPurify: DOMPurify): (svg: string) => DocumentFragment {
  const purify = createPurify(window);
  purify.addHook('uponSanitizeElement', (node, data) => {
    if (data.tagName === 'style' && node.textContent)
      node.textContent = localCss(node.textContent) ?? '';
  });
  purify.addHook('afterSanitizeAttributes', (node) => {
    if (node.nodeType !== Node.ELEMENT_NODE) return;
    const element = node as Element;
    const link = element.localName === 'a';
    for (const attribute of Array.from(element.attributes)) {
      const name = attribute.name.toLowerCase();
      if (FETCHING_ATTRIBUTES.has(name)) {
        // A link keeps only a web address or a reference inside the diagram; anything else (a protocol-relative
        // `//host`, a relative path, another scheme) loses it.
        const value = attribute.value.trim();
        if (!(value.startsWith('#') || (link && /^https?:\/\//i.test(value))))
          element.removeAttribute(attribute.name);
      } else if (/url\s*\(|image-set|@import|\\/i.test(attribute.value)) {
        const safe = localCss(attribute.value);
        if (safe === null) element.removeAttribute(attribute.name);
        else if (safe !== attribute.value) element.setAttribute(attribute.name, safe);
      }
    }
  });
  // DOMPurify 3.5 types the fragment as possibly null (it never is for a string input): nothing then.
  return (svg) =>
    purify.sanitize(svg, { ...CONFIG, RETURN_DOM_FRAGMENT: true }) ??
    document.createDocumentFragment();
}
