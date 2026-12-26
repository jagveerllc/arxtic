// The stub model's embeddings (CONTRACTS C43.7): node --test (no dependencies).
import assert from 'node:assert/strict';
import { after, before, describe, test } from 'node:test';
import { EMBED_DIMENSIONS, EMBED_MODEL, EMBEDDINGS_SCHEMA, embed, embeddingsReply, embedWords, fnv1a, startStubModel } from './server.mjs';

const cosine = (a, b) => a.reduce((sum, v, i) => sum + v * b[i], 0);

describe('embed', () => {
  test('FNV-1a matches the published values', () => {
    assert.equal(fnv1a(''), 0x811c9dc5);
    assert.equal(fnv1a('a'), 0xe40c292c);
    assert.equal(fnv1a('hello'), 0x4f9f2cab);
  });

  test('words are lowercase runs of letters and digits', () => {
    assert.deepEqual(embedWords('Starter: $12/mo, Über-plan v2'), ['starter', '12', 'mo', 'über', 'plan', 'v2']);
  });

  test('a unit vector of the asked size, the same every time', () => {
    const v = embed('The Starter plan costs twelve dollars', 64);
    assert.equal(v.length, 64);
    assert.ok(Math.abs(cosine(v, v) - 1) < 1e-12);
    assert.deepEqual(embed('The Starter plan costs twelve dollars', 64), v);
    assert.equal(embed('anything').length, EMBED_DIMENSIONS);
  });

  test('text sharing words scores higher than unrelated text', () => {
    const query = embed('Starter plan price');
    const related = embed('The Starter plan price is twelve dollars a month.');
    const unrelated = embed('Our offices are closed on public holidays.');
    assert.ok(cosine(query, related) > cosine(query, unrelated));
  });

  test('a text without words is the first axis', () => {
    const v = embed('  ... !!! ', 8);
    assert.deepEqual(v, [1, 0, 0, 0, 0, 0, 0, 0]);
  });
});

describe('embeddingsReply', () => {
  test('one embedding per input, in order, with the word count as usage', () => {
    const result = embeddingsReply({ model: EMBED_MODEL, input: ['alpha beta', 'gamma'], dimensions: 16, encoding_format: 'float' });
    assert.equal(result.status, 200);
    const reply = /** @type {any} */ (result.reply);
    assert.deepEqual(reply.data.map((d) => d.index), [0, 1]);
    assert.deepEqual(reply.data[1].embedding, embed('gamma', 16));
    assert.deepEqual(reply.usage, { prompt_tokens: 3, total_tokens: 3 });
  });

  test('a string input is one input', () => {
    const reply = /** @type {any} */ (embeddingsReply({ model: EMBED_MODEL, input: 'alpha' }).reply);
    assert.equal(reply.data.length, 1);
    assert.equal(reply.data[0].embedding.length, EMBED_DIMENSIONS);
  });

  test('refusals', () => {
    assert.equal(embeddingsReply({ model: 'e2e-arxtic', input: 'x' }).status, 404);
    assert.equal(embeddingsReply({ model: EMBED_MODEL, input: [] }).status, 400);
    assert.equal(embeddingsReply({ model: EMBED_MODEL, input: [1] }).status, 400);
    assert.equal(embeddingsReply({ model: EMBED_MODEL, input: 'x', dimensions: 0 }).status, 400);
    assert.equal(embeddingsReply({ model: EMBED_MODEL, input: 'x', encoding_format: 'base64' }).status, 400);
    assert.equal(embeddingsReply([]).status, 400);
  });
});

describe('POST /v1/embeddings', () => {
  /** @type {Awaited<ReturnType<typeof startStubModel>>} */
  let stub;
  let base = '';
  before(async () => {
    stub = await startStubModel(0, '127.0.0.1');
    const address = /** @type {import('node:net').AddressInfo} */ (stub.server.address());
    base = `http://127.0.0.1:${address.port}`;
  });
  after(() => new Promise((resolve) => stub.server.close(resolve)));

  const post = (body) => fetch(`${base}/v1/embeddings`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

  test('answers as OpenAI does and logs the call', async () => {
    const response = await post({ model: EMBED_MODEL, input: ['Starter plan', 'Pro plan'], dimensions: 32 });
    assert.equal(response.status, 200);
    const body = await response.json();
    assert.equal(body.object, 'list');
    assert.equal(body.model, EMBED_MODEL);
    assert.equal(body.data.length, 2);
    assert.equal(body.data[0].embedding.length, 32);
    assert.equal(body.usage.prompt_tokens, 4);

    const calls = await (await fetch(`${base}/_calls?schema=${EMBEDDINGS_SCHEMA}`)).json();
    assert.equal(calls.length, 1);
    assert.equal(calls[0].prompt, 'Starter plan\nPro plan');
    assert.equal(calls[0].n, 2);
  });

  test('another model is not found, and GET is refused', async () => {
    const missing = await post({ model: 'text-embedding-3-small', input: 'x' });
    assert.equal(missing.status, 404);
    assert.equal((await missing.json()).error.code, 'model_not_found');
    assert.equal((await fetch(`${base}/v1/embeddings`)).status, 405);
  });

  test('a chat completion is still logged apart', async () => {
    const response = await fetch(`${base}/v1/chat/completions`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ model: 'e2e-arxtic', messages: [{ role: 'user', content: 'hi' }] }),
    });
    assert.equal(response.status, 200);
    const calls = await (await fetch(`${base}/_calls?schema=${EMBEDDINGS_SCHEMA}`)).json();
    assert.ok(calls.every((c) => c.schema === EMBEDDINGS_SCHEMA));
  });
});
