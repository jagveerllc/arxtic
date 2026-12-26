// The numbers of a Word file's lists. Word goes on counting past whatever stands between two steps (a picture, a table,
// a paragraph), but mammoth ends the list there, starts the next one at 1, and doesn't tell which list a step is in. So
// the numbers are counted here, from the file's own XML, and every paragraph in a list carries them to the HTML in front of
// its text (`2.3`: the third step under the second), where `readNumbers` turns the first ones of a list into its start.
const OPEN = '\uE000';
const CLOSE = '\uE001';
const MAX_LEVEL = 8;

interface XmlElement {
  /** The start tag, for its attributes. */
  tag: string;
  inner: string;
  /** Where the element ends in the text. */
  end: number;
}

/** The elements `<w:name>` of an XML text in order, found without backtracking: the file isn't trusted. */
function* elements(xml: string, name: string): Generator<XmlElement> {
  const close = `</w:${name}>`;
  let at = 0;
  for (;;) {
    const start = xml.indexOf(`<w:${name}`, at);
    const tagEnd = start < 0 ? -1 : xml.indexOf('>', start);
    if (tagEnd < 0) return;
    const tag = xml.slice(start, tagEnd + 1);
    at = tagEnd + 1;
    // `<w:num` also starts `<w:numbering>`.
    if (!/[\s/>]/.test(tag[name.length + 3]!)) continue;
    if (tag.endsWith('/>')) {
      yield { tag, inner: '', end: at };
      continue;
    }
    const end = xml.indexOf(close, at);
    if (end < 0) return;
    yield { tag, inner: xml.slice(at, end), end: end + close.length };
    at = end + close.length;
  }
}

const attribute = (tag: string, name: string): string | undefined => new RegExp(`\\sw:${name}=["']([^"']*)["']`).exec(tag)?.[1];
/** The `w:val` of the first `<w:name>` in an XML text. */
const value = (xml: string, name: string): string | undefined => {
  for (const { tag } of elements(xml, name)) return attribute(tag, 'val');
  return undefined;
};

/**
 * What numbering.xml and styles.xml say: where each list's levels start (null: a level of bullets), and the list and level
 * of a paragraph style.
 */
function readLists(numbering: string, styles: string) {
  const levels = new Map<string, number | null>();
  const styleLevels = new Map<string, string>();
  for (const abstract of elements(numbering, 'abstractNum')) {
    const id = attribute(abstract.tag, 'abstractNumId');
    for (const { tag, inner } of elements(abstract.inner, 'lvl')) {
      const level = attribute(tag, 'ilvl') ?? '0';
      levels.set(`${id}:${level}`, value(inner, 'numFmt') === 'bullet' ? null : Number(value(inner, 'start') ?? 1));
      const style = value(inner, 'pStyle');
      if (style) styleLevels.set(style, level);
    }
  }
  const starts = new Map<string, number | null>();
  for (const { tag, inner } of elements(numbering, 'num')) {
    const id = attribute(tag, 'numId');
    const abstract = value(inner, 'abstractNumId');
    for (let level = 0; level <= MAX_LEVEL; level++) starts.set(`${id}:${level}`, levels.get(`${abstract}:${level}`) ?? null);
    for (const override of elements(inner, 'lvlOverride')) {
      const start = value(override.inner, 'startOverride');
      if (start && starts.get(`${id}:${attribute(override.tag, 'ilvl')}`) !== null) starts.set(`${id}:${attribute(override.tag, 'ilvl')}`, Number(start));
    }
  }
  const styleLists = new Map<string, string>();
  for (const { tag, inner } of elements(styles, 'style')) {
    const list = value(inner, 'numId');
    if (list) styleLists.set(attribute(tag, 'styleId') ?? '', list);
  }
  return { starts, styleLevels, styleLists };
}

/** The document's XML with the numbers of every paragraph that is in a list in front of its text. */
export function markNumbers(document: string, numbering: string, styles: string): string {
  const { starts, styleLevels, styleLists } = readLists(numbering, styles);
  /** The numbers of each list's last step, one per level. */
  const steps = new Map<string, (number | null)[]>();
  let out = '';
  let from = 0;
  for (const { inner, end } of elements(document, 'pPr')) {
    // A tracked change of the paragraph holds the old properties, a `w:pPr` too: the paragraph's own end after it.
    const own = document.startsWith('</w:pPrChange>', end) ? document.indexOf('</w:pPr>', end) + '</w:pPr>'.length : end;
    const style = value(inner, 'pStyle') ?? '';
    const list = value(inner, 'numId') ?? styleLists.get(style);
    const level = Number(value(inner, 'ilvl') ?? styleLevels.get(style) ?? 0);
    if (!list || own < end || !(level >= 0 && level <= MAX_LEVEL)) continue;
    const start = (at: number) => starts.get(`${list}:${at}`) ?? null;
    const last = steps.get(list) ?? [];
    // A step starts the levels under it again.
    const step = Array.from({ length: level + 1 }, (_, at) => last[at] ?? (at < level ? start(at) : null));
    if (start(level) !== null) step[level] = (last[level] ?? start(level)! - 1) + 1;
    steps.set(list, step);
    out += `${document.slice(from, own)}<w:r><w:t>${OPEN}${step.join('.')}${CLOSE}</w:t></w:r>`;
    from = own;
  }
  return out + document.slice(from);
}

const LISTS = new RegExp(`((?:<[ou]l><li>)+)${OPEN}([\\d.-]*)${CLOSE}|<([ou]l)>|</[ou]l>`, 'g');
const NUMBERS = new RegExp(`${OPEN}[\\d.-]*${CLOSE}`, 'g');

/**
 * mammoth's HTML with each list starting at its first step's number, and the numbers gone from the text. A step that goes
 * on under one in an earlier list has a list without words around it: that one gets the number of the step it stands for.
 */
export function readNumbers(html: string): string {
  const open: string[] = [];
  return html
    .replace(LISTS, (tag: string, lists?: string, numbers?: string, list?: string) => {
      if (list) open.push(list);
      if (list || !lists) return list ? tag : `</${open.pop()}>`;
      const names = lists.match(/[ou]l/g)!;
      const steps = numbers!.split('.');
      return names
        .map((name, i) => {
          const number = steps.at(i - names.length);
          open.push(number ? 'ol' : name);
          return number ? `<ol start="${number}"><li>` : `<${name}><li>`;
        })
        .join('');
    })
    .replace(NUMBERS, '');
}
