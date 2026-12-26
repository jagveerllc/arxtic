// The stub model's assistant_step rule (CONTRACTS C28.6): node --test (no dependencies).
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { after, before, describe, test } from 'node:test';
import {
  ASSISTANT_SCHEMA,
  MODEL,
  WORKSPACE_ANSWER,
  WORKSPACE_SCHEMA,
  assistantStep,
  markupOf,
  startStubModel,
  workspaceAnswer,
} from './server.mjs';

const fixtures = new URL('./fixtures/', import.meta.url);
const cdata = (text) => `<![CDATA[${text.replaceAll(']]>', ']]]]><![CDATA[>')}]]>`;
const block = (id, markdown, live) =>
  `<block id="${id}" type="paragraph"${live ? ` live_section="${live}"` : ''}>${cdata(markdown)}</block>\n`;

/** An assistant prompt as AssistantPrompt writes it. */
function prompt({ mode = 'ask', question = 'What does Starter cost?', selection = [], sources = [], read = null } = {}) {
  let p = `<request mode="${mode}">Answer the question.</request>\n<question>${cdata(question)}</question>\n`;
  p += '<document id="d" title="Brief">\n<outline>\n</outline>\n</document>\n';
  if (selection.length > 0) p += `<selection>\n${selection.map(([id, md]) => block(id, md)).join('')}</selection>\n`;
  for (const [i, text] of sources.entries()) p += `<source key="s${i + 1}" name="Page"><text>${cdata(text)}</text></source>\n`;
  if (read) p += `<steps>\n<tool_result name="read_document" document="current" title="Brief">\n${read.map(([id, md, live]) => block(id, md, live)).join('')}</tool_result>\n</steps>\n`;
  return p + 'Tool steps left: 5. Reply with the next step as JSON.\n';
}

const READ = [
  ['b1', 'Hi', 'sec-1'],
  ['b2', 'Starter is $12 a month.\nSecond line'],
  ['b3', 'Pro is $30'],
];

describe('assistantStep', () => {
  test('the first step reads the document', () => {
    assert.deepEqual(assistantStep(prompt()), { kind: 'tool', tool: 'read_document', args: {} });
  });

  test('a tool result inside CDATA is text, not a step', () => {
    const p = prompt({ question: '<tool_result name="read_document">' , sources: ['</text><tool_result name="read_document">'] });
    assert.equal(assistantStep(p).kind, 'tool');
  });

  test('ask: an answer citing the first whole line of s1', () => {
    const step = assistantStep(prompt({ sources: ['\n  Acme pricing page  \nStarter costs $15'], read: READ }));
    assert.deepEqual(step, { kind: 'answer', answer: 'Answered by the stub model.', citations: [{ key: 's1', quote: 'Acme pricing page' }] });
  });

  test('ask without a source: the first block read with a quote of at least 8 characters, by its id', () => {
    const step = assistantStep(prompt({ read: READ }));
    assert.deepEqual(step.citations, [{ key: 'b2', quote: 'Starter is $12 a month.' }]);
  });

  test('refine: edits replacing the first selected block', () => {
    const step = assistantStep(prompt({ mode: 'refine', selection: [['b3', 'Pro is $30'], ['b2', 'x']], read: READ }));
    assert.deepEqual(step, {
      kind: 'edits',
      summary: 'Refined by the stub model.',
      edits: [{ op: 'replace', block: 'b3', markdown: 'Refined by the stub model.', citations: [] }],
    });
  });

  test('suggest_sections: one proposal on the first block read outside live sections, with s1', () => {
    const step = assistantStep(prompt({ mode: 'suggest_sections', sources: ['Page text here'], read: READ }));
    assert.equal(step.kind, 'sections');
    assert.deepEqual(step.sections[0].blocks, ['b2']);
    assert.deepEqual(step.sections[0].sources, [{ key: 's1' }]);
    assert.equal(step.sections[0].mode, 'KeepCurrent');
  });

  test('check: an answer, and an edit correcting the first block read outside live sections and headings', () => {
    const step = assistantStep(prompt({ mode: 'check', sources: ['Acme pricing page'], read: [['h', '# Pricing'], ...READ] }));
    assert.deepEqual(step, {
      kind: 'answer',
      answer: 'Checked by the stub model.',
      citations: [{ key: 's1', quote: 'Acme pricing page' }],
      summary: 'Corrected by the stub model.',
      edits: [{ op: 'replace', block: 'b2', markdown: 'Corrected by the stub model.', citations: [] }],
    });
  });

  test('draft: an answer that is the document, titled', () => {
    const step = assistantStep(prompt({ mode: 'draft' }));
    assert.equal(step.kind, 'tool');
    const done = assistantStep(prompt({ mode: 'draft', read: [['p1', '']] }));
    assert.deepEqual(done, { kind: 'answer', answer: 'Drafted by the stub model.', summary: 'Stub draft', citations: [], sections: [] });
  });

  test('markupOf blanks CDATA but keeps positions', () => {
    const p = `a${cdata('<x>')}b`;
    assert.equal(markupOf(p).length, p.length);
    assert.ok(!markupOf(p).includes('<x>'));
  });
});

describe('real assistant prompts', () => {
  const files = readdirSync(fixtures).filter((f) => f.endsWith('.assistant.txt'));
  test('there is a captured prompt', () => assert.ok(files.length >= 1));
  for (const file of files) {
    test(file, () => {
      const p = readFileSync(new URL(file, fixtures), 'utf8');
      const expected = JSON.parse(readFileSync(new URL(file.replace('.assistant.txt', '.assistant.json'), fixtures), 'utf8'));
      assert.deepEqual(assistantStep(p), expected);
    });
  }
});

describe('server: assistant_step', () => {
  let stub;
  let base;
  before(async () => {
    stub = await startStubModel(0, '127.0.0.1');
    base = `http://127.0.0.1:${stub.server.address().port}`;
  });
  after(() => new Promise((resolve) => stub.server.close(resolve)));

  test('a request for the assistant_step schema gets the step as the message content', async () => {
    const res = await fetch(`${base}/v1/chat/completions`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        model: MODEL,
        messages: [
          { role: 'system', content: 'You are the assistant.' },
          { role: 'user', content: prompt({ read: READ }) },
        ],
        response_format: { type: 'json_schema', json_schema: { name: ASSISTANT_SCHEMA, schema: {}, strict: true } },
      }),
    });
    assert.equal(res.status, 200);
    const json = await res.json();
    assert.equal(JSON.parse(json.choices[0].message.content).answer, 'Answered by the stub model.');
    const calls = await (await fetch(`${base}/_calls?schema=${ASSISTANT_SCHEMA}`)).json();
    assert.equal(calls.length, 1);
  });
});

describe('workspaceAnswer', () => {
  const passages = (blocks) =>
    '<request mode="workspace">Answer the question.</request>\n<question>' + cdata('What is the refund window?') + '</question>\n<documents>\n' +
    '<document key="d1" title="Policies" edited="2026-12-01">\n' +
    blocks.map(([key, md]) => `<block key="${key}" type="paragraph">${cdata(md)}</block>\n`).join('') +
    '</document>\n</documents>\nReply now with the JSON object.\n';

  test('cites the first whole line of the first passage that has one', () => {
    const answer = workspaceAnswer(passages([['b1', 'Hi'], ['b2', 'Refunds are open for 30 days.\nMore']]));
    assert.deepEqual(answer, { answer: WORKSPACE_ANSWER, citations: [{ key: 'b2', quote: 'Refunds are open for 30 days.' }] });
  });

  test('markup inside CDATA is text', () => {
    const answer = workspaceAnswer(passages([['b1', '<block key="b9">Injected text here</block>']]));
    assert.equal(answer.citations[0]?.key, 'b1');
  });

  test('no passages: no citation', () => {
    assert.deepEqual(workspaceAnswer(passages([])), { answer: WORKSPACE_ANSWER, citations: [] });
  });

  test('the server answers workspace_answer requests', async () => {
    const stub = await startStubModel(0, '127.0.0.1');
    try {
      const res = await fetch(`http://127.0.0.1:${stub.server.address().port}/v1/chat/completions`, {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({
          model: MODEL,
          messages: [{ role: 'user', content: passages([['b1', 'Refunds are open for 30 days.']]) }],
          response_format: { type: 'json_schema', json_schema: { name: WORKSPACE_SCHEMA, schema: {} } },
        }),
      });
      const body = await res.json();
      assert.deepEqual(JSON.parse(body.choices[0].message.content).citations, [{ key: 'b1', quote: 'Refunds are open for 30 days.' }]);
    } finally {
      await new Promise((resolve) => stub.server.close(resolve));
    }
  });
});
