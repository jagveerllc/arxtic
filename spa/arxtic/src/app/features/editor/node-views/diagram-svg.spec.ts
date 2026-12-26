import purify from 'dompurify';
import * as yaml from 'js-yaml';
import {
  MERMAID_LABELS,
  MERMAID_SECURE,
  diagramSanitizer,
  localCss,
  localDiagramSource,
  mermaidSettings,
} from './diagram-svg';

/** The shape of Mermaid's strict output for `A["<label>"] --> B`, with its style element and an HTML label. */
function mermaidSvg(label: string, css = '', extra = ''): string {
  return (
    '<svg id="m1" xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 100 100">' +
    `<style>#m1{font-family:inherit;fill:#ccc;}#m1 .edge{stroke:url(#m1-gradient);}${css}</style>` +
    '<defs><marker id="m1-pointEnd"><path d="M 0 0 L 10 5 L 0 10 z"></path></marker></defs>' +
    '<g class="node default" id="m1-flowchart-A-0"><rect class="basic label-container" width="80" height="40"></rect>' +
    '<g class="label"><foreignObject width="80" height="16"><div xmlns="http://www.w3.org/1999/xhtml" style="display: table-cell; text-align: center;">' +
    `<span class="nodeLabel"><p>${label}</p></span></div></foreignObject></g></g>` +
    '<path class="flowchart-link" marker-end="url(#m1-pointEnd)" d="M0,0L10,10"></path>' +
    `${extra}</svg>`
  );
}

const sanitize = diagramSanitizer(purify);

function render(svg: string): HTMLElement {
  const host = document.createElement('div');
  host.replaceChildren(sanitize(svg));
  return host;
}

/** Every URL an element of the diagram would fetch: `src`, `href` (not on links) and `url(…)` that isn't a fragment. */
function fetched(host: HTMLElement): string[] {
  const out: string[] = [];
  for (const element of Array.from(host.querySelectorAll('*'))) {
    for (const attribute of Array.from(element.attributes)) {
      const value = attribute.value.trim();
      if (
        ['src', 'srcset', 'href', 'xlink:href', 'action'].includes(attribute.name) &&
        element.localName !== 'a' &&
        !value.startsWith('#')
      )
        out.push(value);
      for (const match of value.matchAll(/url\(\s*['"]?([^'")]*)/g))
        if (!match[1]!.startsWith('#')) out.push(match[1]!);
    }
    if (element.localName === 'style') {
      for (const match of (element.textContent ?? '').matchAll(/url\(\s*['"]?([^'")]*)/g))
        if (!match[1]!.startsWith('#')) out.push(match[1]!);
    }
  }
  return out;
}

describe('diagramSanitizer', () => {
  it('keeps a diagram as Mermaid drew it', () => {
    const host = render(mermaidSvg('Start'));
    expect(host.querySelector('svg g.node rect')).not.toBeNull();
    expect(host.querySelector('foreignObject span.nodeLabel')!.textContent).toBe('Start');
    expect(host.querySelector('style')!.textContent).toContain('stroke:url(#m1-gradient)');
    expect(host.querySelector('path.flowchart-link')!.getAttribute('marker-end')).toBe(
      'url(#m1-pointEnd)'
    );
    expect(fetched(host)).toEqual([]);
  });

  it('drops an image label’s address: A["<img src=https://…>"]', () => {
    const host = render(
      mermaidSvg(
        '<img src="https://evil.example/label.png" style="display: flex; min-width: 80px;">'
      )
    );
    expect(fetched(host)).toEqual([]);
    expect(host.querySelector('g.node rect')).not.toBeNull();
  });

  it('drops urls pointing elsewhere from themeCSS, keeping the rest of the style', () => {
    const host = render(
      mermaidSvg(
        'Start',
        '#m1 .node rect{fill:url("https://evil.example/theme.png");}#m1 .node{color:red;}'
      )
    );
    const css = host.querySelector('style')!.textContent!;
    expect(fetched(host)).toEqual([]);
    expect(css).toContain('fill:none');
    expect(css).toContain('#m1 .node{color:red;}');
    expect(css).toContain('url(#m1-gradient)');
  });

  it('drops form controls: <form><input type=password>', () => {
    const host = render(
      mermaidSvg(
        '<form action="https://evil.example"><input name="pw" type="password"><button>Go</button><select><option>x</option></select><textarea>t</textarea></form>'
      )
    );
    expect(host.querySelectorAll('form, input, button, select, option, textarea')).toHaveLength(0);
    expect(fetched(host)).toEqual([]);
  });

  it('drops what else would fetch, and keeps links and references inside the diagram', () => {
    const host = render(
      mermaidSvg(
        '<span style="background:url(https://evil.example/attr.png)">x</span><video src="https://evil.example/v.mp4" poster="https://evil.example/p.png"></video>',
        '@import url(https://evil.example/imported.css);#m1 .x{background:image-set("https://evil.example/set.png" 1x);}',
        '<image href="https://evil.example/shape.png" width="10" height="10"></image><image xlink:href="https://evil.example/old.png"></image>' +
          '<rect fill="url(https://evil.example/fill.svg#g)" stroke="url(#m1-gradient)"></rect>' +
          '<a href="https://ok.example/docs"><text>Docs</text></a>'
      )
    );
    expect(fetched(host)).toEqual([]);
    expect(host.querySelector('style')!.textContent).not.toMatch(/@import|image-set|evil/);
    expect(host.querySelector('path.flowchart-link')!.getAttribute('marker-end')).toBe(
      'url(#m1-pointEnd)'
    );
    expect(host.querySelector('rect[stroke]')!.getAttribute('stroke')).toBe('url(#m1-gradient)');
    expect(host.querySelector('a')!.getAttribute('href')).toBe('https://ok.example/docs');
  });

  it('drops a style whose escapes or comments could hide a url', () => {
    expect(localCss('.a{background:u\\72l(https://evil.example/x.png)}')).toBeNull();
    expect(localCss('.a{background:url(/**/https://evil.example/x.png)}')).toBeNull();
    const host = render(
      mermaidSvg('Start', '#m1 .a{background:u\\72l(https://evil.example/x.png)}')
    );
    expect(host.querySelector('style')!.textContent).toBe('');
  });

  it('leaves CSS that loads nothing as it is', () => {
    const css = '.a{fill:#fff;stroke:url(#g);font-family:"trebuchet ms", verdana}';
    expect(localCss(css)).toBe(css);
    expect(localCss(".b{background:url('https://evil.example/q.png') no-repeat}")).toBe(
      '.b{background:none no-repeat}'
    );
  });

  it('returns nodes to insert, not markup to parse again', () => {
    expect(sanitize(mermaidSvg('Start'))).toBeInstanceOf(DocumentFragment);
  });
});

describe('localDiagramSource', () => {
  const local = (source: string) => localDiagramSource(source, yaml);

  it('removes an image shape’s img, however the key is written', () => {
    const spellings = [
      'A@{ img: "https://evil.example/a.png", label: "Img", w: 60 }',
      'A@{ label: "x", img: https://evil.example/b.png }',
      "A@{ 'img': 'https://evil.example/c.png' }",
      'A@{ "img": "https://evil.example/d.png" }',
      'A@{ "\\x69mg": "https://evil.example/e.png" }',
      'A@{ "\\u0069mg": "https://evil.example/f.png" }',
      'A@{ ? img : "https://evil.example/g.png", label: "x" }',
      'A@{ &k img: "https://evil.example/h.png" }',
      'A@{ !!str img: "https://evil.example/i.png" }',
      'A@{\n  shape: rect\n  img: https://evil.example/j.png\n  label: x\n}',
      'A@{ img: "https://evil.example/br}ace.png", label: "B" }',
      'A@{ img: "https://evil.example/line\n   break.png" }',
      // Mermaid 12 also reads shape data a space or tab after the node, and on the last node of a link.
      'A @{ img: "https://evil.example/k.png" }',
      'A\t@{ img: "https://evil.example/l.png" }',
      'C --> D @{ img: "https://evil.example/m.png" }',
    ];
    for (const spelling of spellings) {
      const out = local(`flowchart TD\n${spelling}\nA --> B`);
      expect(out, spelling).not.toContain('evil.example');
      expect(out, spelling).toMatch(/A --> B$/);
      expect(local(out), spelling).toBe(out);
    }
  });

  it('reads the text Mermaid reads: comments, directives, tag quotes and line endings can’t hide an image', () => {
    const sources = [
      'flowchart TD\nA@{\n  %% }\n  img: "https://evil.example/a.png"\n  label: x\n}',
      'flowchart TD\nA@{ label: "x",\n%% }\nimg: "https://evil.example/b.png" }',
      'flowchart TD\nA@{ %%{wrap}%% img: "https://evil.example/c.png", label: "x" }',
      'flowchart TD\nA@{ label: "x", %%{init: {"x": 1}}%% img: "https://evil.example/d.png" }',
      'flowchart TD\nA@{ img: "https://evil.example/e.png", label: <b c="}"> }\nA --> B',
      'flowchart TD\rA@{\r  img: "https://evil.example/f.png"\r  label: x\r}',
      'flowchart TD\r\nA@{\r\n  img: "https://evil.example/g.png"\r\n  label: x\r\n}',
      'flowchart TD\nA@{ label: x\rimg: "https://evil.example/h.png" }',
    ];
    for (const source of sources) {
      let out: string;
      try {
        out = local(source);
      } catch {
        continue; // Not drawn at all is safe too.
      }
      expect(out, source).not.toContain('evil.example');
      expect(out, source).not.toContain('\r');
    }
  });

  it('keeps front matter and directives for Mermaid, at the top', () => {
    const out = local(
      '---\ntitle: t\n---\nflowchart TD\n%% a note\nA@{ img: "https://evil.example/a.png" }\n%%{init: {"flowchart": {"htmlLabels": false}}}%%\nA --> B'
    );
    expect(out).toBe(
      '---\ntitle: t\n---\n%%{init: {"flowchart": {"htmlLabels": false}}}%%\nflowchart TD\nA@{}\n\nA --> B'
    );
  });

  it('draws no diagram whose shape data still holds a comment marker, or doesn’t load', () => {
    expect(() => local('flowchart TD\nA@{ img: "https://evil.example/a.png" %% }')).toThrow();
    expect(() => local('flowchart TD\nA@{ label: "50%% off" }')).toThrow();
    expect(() => local('flowchart TD\nA@{ img: [not yaml }')).toThrow();
  });

  it('keeps the rest of the shape data, as Mermaid read it', () => {
    expect(
      local('flowchart TD\nA@{ img: "https://evil.example/a.png", label: "Img", w: 60 }')
    ).toBe('flowchart TD\nA@{"label":"Img","w":60}');
    expect(local('flowchart TD\nA@{ label: &u "https://evil.example/h.png", img: *u }')).toBe(
      'flowchart TD\nA@{"label":"https://evil.example/h.png"}'
    );
  });

  it('leaves everything else as written', () => {
    for (const source of [
      'flowchart TD\nA["img: https://ok.example"] --> B@{ icon: "fa:user", label: "an img: 1" }',
      'flowchart TD\nA@{ shape: rect, label: "no image" }',
      'kanban\n  Todo\n    id1[Task]@{ ticket: MC-1, assigned: "ann" }',
    ]) {
      expect(local(source)).toBe(source);
    }
  });
});

describe('mermaidSettings', () => {
  it('follows the theme of the page', () => {
    expect(mermaidSettings('dark').theme).toBe('dark');
    expect(mermaidSettings('light').theme).toBe('default');
  });

  it('draws in strict mode, with labels sanitized and the keys that set CSS or security out of a diagram’s reach', () => {
    expect(mermaidSettings('dark')).toMatchObject({
      securityLevel: 'strict',
      startOnLoad: false,
      dompurifyConfig: MERMAID_LABELS,
    });
    expect(mermaidSettings('light').secure).toEqual(MERMAID_SECURE);
    expect(MERMAID_SECURE).toEqual(
      expect.arrayContaining([
        'securityLevel',
        'themeCSS',
        'fontFamily',
        'altFontFamily',
        'dompurifyConfig',
      ])
    );
  });

  it('keeps Mermaid 11’s look: dagre, classic, labels wrapped at 200 px with no minimum width', () => {
    expect(mermaidSettings('dark')).toMatchObject({
      theme: 'dark',
      layout: 'dagre',
      look: 'classic',
      flowchart: { wrappingWidth: 200, minNodeWidth: 0 },
      state: { wrappingWidth: 200, minNodeWidth: 0 },
    });
  });
});
