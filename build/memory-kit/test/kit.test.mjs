// The kit as the app sees it: server.mjs runs as a child process and is spoken to over its protocol,
// against a fake OpenAI-compatible server on a random loopback port. No test leaves the computer.
import { describe, it, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { startFakeOpenAI, SAME_FACT } from './fake-openai.mjs';
import { startKit, kitEnv, tempDir, filesUnder } from './kit-client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const STORED = ['memory', 'strategy', 'lesson', 'pattern', 'news'];
const TOOLS = ['status', 'add_item', 'add_turn', 'trust', 'search', 'list', 'ids', 'update', 'delete', 'wipe', 'rebuild'];
const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

let fake;
const running = new Set();

function kit(dataDir, extra = {}, options = {}) {
  const started = startKit({ env: kitEnv(dataDir, fake, extra), ...options });
  running.add(started);
  started.exited.then(() => running.delete(started));
  return started;
}

async function ready(dataDir, extra = {}, options = {}) {
  const started = kit(dataDir, extra, options);
  const reply = await started.handshake();
  assert.ok(reply.result, 'initialize answered');
  return started;
}

const chat = (model = 'fake-ok', extra = {}) => ({ MEMORY_KIT_CHAT_URL: fake.url, MEMORY_KIT_CHAT_MODEL: model, ...extra });

/** stdout holds only protocol lines; stderr only "memory-kit:" lines without any of the markers. */
function assertCleanStreams(started, markers) {
  for (const line of started.stdoutLines) {
    const message = JSON.parse(line);
    assert.equal(message.jsonrpc, '2.0', 'every stdout line is a JSON-RPC message');
  }
  for (const line of started.stderrLines) {
    assert.match(line, /^memory-kit: (info|warn|error) /, `stderr line has the kit's form: ${line}`);
    for (const marker of markers) assert.ok(!line.includes(marker), `stderr does not hold "${marker}"`);
  }
  for (const line of started.stdoutLines) {
    const message = JSON.parse(line);
    const errorText = message.result?.isError ? message.result.content[0].text : JSON.stringify(message.error ?? '');
    for (const marker of markers) assert.ok(!errorText.includes(marker), 'no error message holds memory text');
  }
}

before(async () => {
  fake = await startFakeOpenAI();
});

after(async () => {
  for (const started of running) started.kill();
  await fake.close();
});

describe('protocol', () => {
  it('answers the handshake, ping and tools/list as the app client expects', async () => {
    const started = kit(tempDir());
    const init = await started.handshake();
    assert.equal(init.result.protocolVersion, '2025-06-18');
    assert.deepEqual(init.result.capabilities, { tools: { listChanged: false } });
    assert.equal(init.result.serverInfo.name, 'memory-kit');
    assert.match(init.result.serverInfo.version, /^\d+\.\d+\.\d+$/);
    assert.deepEqual((await started.request('ping', {})).result, {});
    const list = (await started.request('tools/list', {})).result.tools;
    assert.deepEqual(list.map((tool) => tool.name), TOOLS);
    for (const tool of list) {
      assert.equal(tool.inputSchema.type, 'object');
      assert.equal(typeof tool.annotations.readOnlyHint, 'boolean');
    }
    assert.equal((await started.request('resources/list', {})).error.code, -32601);
    assert.equal((await started.close()).code, 0);
  });

  it('answers a malformed line with a parse error and lives on', async () => {
    const started = await ready(tempDir());
    assert.equal((await started.rawExpectingNullId('{"jsonrpc":"2.0","id":')).error.code, -32700);
    assert.equal((await started.rawExpectingNullId('[1,2]')).error.code, -32600);
    assert.equal((await started.rawExpectingNullId(`{"x":"${'a'.repeat(1100 * 1024)}"}`)).error.code, -32600);
    assert.equal((await started.ok('status', {})).ready, true);
    assert.equal((await started.close()).code, 0);
  });
});

describe('status', () => {
  it('reports the models and an empty store, and takes the dimension from the environment without a probe', async () => {
    const embedBefore = fake.stats.embed;
    const started = await ready(tempDir(), { MEMORY_KIT_EMBED_DIMENSION: '64' });
    const status = await started.ok('status', {});
    assert.deepEqual(status, {
      ready: true,
      version: status.version,
      mem0: '3.3.1',
      embedder: { model: 'fake-embed-64', dimension: 64 },
      chat: null,
      store: null,
      count: 0,
    });
    assert.equal(fake.stats.embed, embedBefore, 'no probe embedding');
    await started.close();
  });

  it('learns the dimension from one probe, and after a restart from its state file', async () => {
    const dataDir = tempDir();
    let embedBefore = fake.stats.embed;
    let started = await ready(dataDir, chat());
    assert.deepEqual((await started.ok('status', {})).embedder, { model: 'fake-embed-64', dimension: 64 });
    assert.equal(fake.stats.embed - embedBefore, 1, 'one probe');
    await started.ok('add_item', { kind: 'memory', item_id: 'm1', origin: 'user', trusted: true, text: 'I trade only BTC and ETH' });
    await started.close();
    embedBefore = fake.stats.embed;
    started = await ready(dataDir, chat());
    const status = await started.ok('status', {});
    assert.deepEqual(status.store, { model: 'fake-embed-64', dimension: 64, matches: true });
    assert.deepEqual(status.chat, { model: 'fake-ok' });
    assert.equal(status.count, 1);
    assert.equal(fake.stats.embed, embedBefore, 'no probe after a restart');
    await started.close();
  });

  it('is not ready while the embedding server is down, and becomes ready when it comes up', async () => {
    const reserved = await startFakeOpenAI();
    const { port, url } = reserved;
    await reserved.close();
    const started = startKit({ env: { MEMORY_KIT_DATA_DIR: tempDir(), MEMORY_KIT_EMBED_URL: url, MEMORY_KIT_EMBED_MODEL: 'fake-embed-64' } });
    running.add(started);
    await started.handshake();
    const down = await started.ok('status', {});
    assert.equal(down.ready, false);
    assert.equal(down.embedder.dimension, null);
    assert.equal(down.count, null);
    assert.equal(down.error, 'model_server', 'status says why it is not ready');
    const refused = await started.call('add_item', { kind: 'news', item_id: 'n', origin: 'web', trusted: false, text: 'x y z' });
    assert.equal(refused.isError, true);
    assert.equal(refused.body.error, 'model_server');
    const late = await startFakeOpenAI({ port });
    try {
      const up = await started.ok('status', {});
      assert.equal(up.ready, true);
      assert.equal(up.embedder.dimension, 64);
      assert.equal('error' in up, false, 'no error member once ready');
    } finally {
      await started.close();
      await late.close();
    }
  });

  it('says when the store itself cannot be opened, which no model server fixes', async () => {
    const dataDir = tempDir();
    // A folder where the database file belongs: SQLite cannot open it.
    fs.mkdirSync(path.join(dataDir, 'store', 'vectors.db'), { recursive: true });
    const started = await ready(dataDir);
    const status = await started.ok('status', {});
    assert.equal(status.ready, false);
    assert.notEqual(status.error, 'model_server');
    assert.ok(['store', 'internal'].includes(status.error), `error is ${status.error}`);
    assert.ok(started.stderrLines.some((line) => /^memory-kit: error The store could not be opened/.test(line)), 'logged once');
    await started.close();
  });
});

describe('items and search', () => {
  it('add_item then search finds it with its metadata', async () => {
    const started = await ready(tempDir());
    const { ids } = await started.ok('add_item', { kind: 'lesson', item_id: 'L1', origin: 'chat', trusted: true, text: 'Never add to a losing position' });
    assert.equal(ids.length, 1);
    await started.ok('add_item', { kind: 'strategy', item_id: 'S1', origin: 'discovery', trusted: false, text: 'Buy the London open breakout on ETH' });
    await started.ok('add_item', { kind: 'news', item_id: null, origin: 'web', trusted: false, text: 'Exchange lists a new token today' });
    const { results } = await started.ok('search', { query: 'should I add to a losing position', limit: 3 });
    assert.ok(results.length >= 1);
    assert.deepEqual(results[0], { id: ids[0], text: 'Never add to a losing position', score: results[0].score, kind: 'lesson', item_id: 'L1', origin: 'chat', trusted: true });
    assert.equal(typeof results[0].score, 'number');
    for (let i = 1; i < results.length; i++) assert.ok(results[i - 1].score >= results[i].score, 'best first');
    const news = await started.ok('search', { query: 'exchange lists token', limit: 1, kinds: ['news'] });
    assert.equal(news.results[0].item_id, null);
    await started.close();
  });

  it('min_similarity drops results whose meaning is not close enough', async () => {
    const started = await ready(tempDir());
    await started.ok('add_item', { kind: 'lesson', item_id: 'L1', origin: 'chat', trusted: true, text: 'Never add to a losing position' });
    const query = 'add to a losing position';
    assert.equal((await started.ok('search', { query, limit: 5, kinds: ['lesson'] })).results.length, 1, 'found with the default bar');
    assert.equal((await started.ok('search', { query, limit: 5, kinds: ['lesson'], min_similarity: 0 })).results.length, 1);
    assert.equal((await started.ok('search', { query, limit: 5, min_similarity: 0.999 })).results.length, 0, 'nothing reaches a bar near 1');
    assert.equal((await started.ok('search', { query: 'Never add to a losing position', limit: 5, kinds: ['lesson'], min_similarity: 0.99 })).results.length, 1, 'the same text passes any bar');
    await started.close();
  });

  it('filters by kinds and trusted_only before ranking, so limit is filled', async () => {
    const started = await ready(tempDir());
    for (let i = 0; i < 8; i++) {
      await started.ok('add_item', { kind: 'news', item_id: `n${i}`, origin: 'web', trusted: false, text: `BTC funding rate is high again, report ${i}` });
    }
    for (let i = 0; i < 3; i++) {
      await started.ok('add_item', { kind: 'lesson', item_id: `l${i}`, origin: 'chat', trusted: i !== 2, text: `When the funding rate of BTC is high I wait, lesson ${i}` });
    }
    await started.ok('add_item', { kind: 'strategy', item_id: 's0', origin: 'user', trusted: true, text: 'Short BTC when funding rate is very high' });
    const query = 'BTC funding rate is high';
    const all = await started.ok('search', { query, limit: 5 });
    assert.equal(all.results.length, 5);
    const lessons = await started.ok('search', { query, limit: 3, kinds: ['lesson'] });
    assert.deepEqual(lessons.results.map((r) => r.kind), ['lesson', 'lesson', 'lesson']);
    const two = await started.ok('search', { query, limit: 10, kinds: ['lesson', 'strategy'] });
    assert.deepEqual(new Set(two.results.map((r) => r.kind)), new Set(['lesson', 'strategy']));
    assert.equal(two.results.length, 4);
    const trusted = await started.ok('search', { query, limit: 20, trusted_only: true });
    assert.equal(trusted.results.length, 3);
    assert.ok(trusted.results.every((r) => r.trusted === true));
    const trustedLessons = await started.ok('search', { query, limit: 20, kinds: ['lesson'], trusted_only: true });
    assert.deepEqual(trustedLessons.results.map((r) => r.item_id).sort(), ['l0', 'l1']);
    await started.close();
  });

  it('list, update, delete and wipe', async () => {
    const started = await ready(tempDir());
    const a = (await started.ok('add_item', { kind: 'lesson', item_id: 'a', origin: 'chat', trusted: true, text: 'Lesson alpha about stops' })).ids[0];
    await delay(5);
    const b = (await started.ok('add_item', { kind: 'lesson', item_id: 'b', origin: 'chat', trusted: true, text: 'Lesson beta about entries' })).ids[0];
    await delay(5);
    const c = (await started.ok('add_item', { kind: 'lesson', item_id: 'c', origin: 'chat', trusted: false, text: 'Lesson gamma about exits' })).ids[0];
    await started.ok('add_item', { kind: 'news', item_id: 'n', origin: 'web', trusted: false, text: 'Some market news' });

    const listed = await started.ok('list', { kind: 'lesson', limit: 2 });
    assert.deepEqual(listed.items.map((item) => item.id), [c, b], 'newest first');
    const first = listed.items[0];
    assert.deepEqual(Object.keys(first).sort(), ['created_at', 'id', 'item_id', 'kind', 'origin', 'text', 'trusted', 'updated_at']);
    assert.equal(first.text, 'Lesson gamma about exits');
    assert.equal(first.trusted, false);

    assert.deepEqual(await started.ok('update', { id: b, text: 'Lesson beta, rewritten' }), { updated: true });
    assert.deepEqual(await started.ok('update', { id: '00000000-0000-0000-0000-000000000000', text: 'nothing' }), { updated: false });
    const after = (await started.ok('list', { kind: 'lesson', limit: 10 })).items.find((item) => item.id === b);
    assert.equal(after.text, 'Lesson beta, rewritten');
    assert.equal(after.item_id, 'b', 'metadata kept');
    assert.ok(after.updated_at > after.created_at);
    const found = await started.ok('search', { query: 'beta rewritten', limit: 1, kinds: ['lesson'] });
    assert.equal(found.results[0].id, b, 'update re-embeds');

    assert.deepEqual(await started.ok('delete', { ids: [a, 'no-such-id'] }), { deleted: 1 });
    assert.deepEqual(await started.ok('wipe', { kind: 'news' }), { deleted: 1 });
    assert.equal((await started.ok('status', {})).count, 2);
    assert.deepEqual(await started.ok('wipe', {}), { deleted: 2 });
    const status = await started.ok('status', {});
    assert.equal(status.count, 0);
    assert.deepEqual(status.store, { model: 'fake-embed-64', dimension: 64, matches: true });
    assert.deepEqual((await started.ok('list', { kind: 'lesson', limit: 10 })).items, []);
    await started.ok('add_item', { kind: 'lesson', item_id: 'd', origin: 'chat', trusted: true, text: 'After the wipe' });
    assert.equal((await started.ok('status', {})).count, 1);
    await started.close();
  });

  it('a store built with another dimension does not match until it is wiped', async () => {
    const dataDir = tempDir();
    let started = await ready(dataDir, { MEMORY_KIT_EMBED_MODEL: 'fake-embed-32' });
    await started.ok('add_item', { kind: 'memory', item_id: 'm', origin: 'user', trusted: true, text: 'Built with the small model' });
    await started.close();

    started = await ready(dataDir, { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48' });
    let status = await started.ok('status', {});
    assert.deepEqual(status.store, { model: 'fake-embed-32', dimension: 32, matches: false });
    assert.equal(status.embedder.dimension, 48);
    for (const [name, args] of [
      ['add_item', { kind: 'memory', item_id: 'x', origin: 'user', trusted: true, text: 'x' }],
      ['search', { query: 'small model', limit: 3 }],
      ['update', { id: 'x', text: 'y' }],
      ['trust', { ids: ['x'] }],
    ]) {
      const reply = await started.call(name, args);
      assert.equal(reply.isError, true, name);
      assert.equal(reply.body.error, 'not_ready', name);
    }
    assert.equal((await started.ok('list', { kind: 'memory', limit: 5 })).items.length, 1);
    assert.deepEqual(await started.ok('wipe', {}), { deleted: 1 });
    status = await started.ok('status', {});
    assert.deepEqual(status.store, { model: 'fake-embed-48', dimension: 48, matches: true });
    await started.ok('add_item', { kind: 'memory', item_id: 'm2', origin: 'user', trusted: true, text: 'Built with the bigger model' });
    assert.equal((await started.ok('search', { query: 'bigger model', limit: 1 })).results.length, 1);
    await started.close();

    // The same model at another dimension from the environment does not match either.
    started = await ready(dataDir, { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48', MEMORY_KIT_EMBED_DIMENSION: '40' });
    assert.equal((await started.ok('status', {})).store.matches, false);
    await started.close();
  });

  it('add_item replaces every copy stored before under the same kind and item id', async () => {
    const started = await ready(tempDir());
    const first = await started.ok('add_item', { kind: 'memory', item_id: 'm1', origin: 'user', trusted: true, text: 'Leverage at most 2x' });
    assert.equal(first.replaced, 0);
    // A copy the app never noted, then the app's retry: each add replaces what was there, so one copy
    // is left, the newest.
    assert.equal((await started.ok('add_item', { kind: 'memory', item_id: 'm1', origin: 'user', trusted: true, text: 'Leverage at most 3x' })).replaced, 1);
    const last = await started.ok('add_item', { kind: 'memory', item_id: 'm1', origin: 'user', trusted: true, text: 'Leverage at most 4x' });
    assert.equal(last.replaced, 1);
    // The same item id of another kind, another item id, and an item without one stay.
    await started.ok('add_item', { kind: 'lesson', item_id: 'm1', origin: 'app', trusted: true, text: 'A lesson with the same id' });
    await started.ok('add_item', { kind: 'memory', item_id: 'm2', origin: 'user', trusted: true, text: 'Another memory' });
    await started.ok('add_item', { kind: 'news', item_id: null, origin: 'web', trusted: false, text: 'News one' });
    assert.equal((await started.ok('add_item', { kind: 'news', item_id: null, origin: 'web', trusted: false, text: 'News two' })).replaced, 0);
    const memories = (await started.ok('list', { kind: 'memory', limit: 10 })).items;
    assert.deepEqual(memories.map((item) => [item.item_id, item.text]).sort(), [['m1', 'Leverage at most 4x'], ['m2', 'Another memory']]);
    assert.equal(memories.find((item) => item.item_id === 'm1').id, last.ids[0]);
    assert.equal((await started.ok('list', { kind: 'lesson', limit: 10 })).items.length, 1);
    assert.equal((await started.ok('list', { kind: 'news', limit: 10 })).items.length, 2);
    await started.close();
  });

  it('ids lists every item of a kind without its text', async () => {
    const started = await ready(tempDir(), chat());
    const marker = 'QZIDSMARKER';
    const { ids } = await started.ok('add_item', { kind: 'strategy', item_id: 's1', origin: 'import', trusted: false, text: `${marker} breakout` });
    const fact = (await started.ok('add_turn', { session_id: 's', user: 'I trade ETH on Mondays', assistant: '' })).facts[0].id;
    const strategies = await started.ok('ids', { kind: 'strategy' });
    assert.equal(strategies.items.length, 1);
    assert.deepEqual(Object.keys(strategies.items[0]).sort(), ['created_at', 'id', 'item_id', 'trusted']);
    assert.deepEqual({ ...strategies.items[0], created_at: null }, { id: ids[0], item_id: 's1', trusted: false, created_at: null });
    assert.ok(!Number.isNaN(Date.parse(strategies.items[0].created_at)));
    assert.ok(!JSON.stringify(strategies).includes(marker), 'no text');
    assert.deepEqual((await started.ok('ids', { kind: 'fact' })).items.map((item) => [item.id, item.item_id, item.trusted]), [[fact, null, false]]);
    assert.deepEqual((await started.ok('ids', { kind: 'news' })).items, []);
    await started.close();
  });
});

describe('rebuild', () => {
  it('moves the facts to a store of the new embedding model and drops the mirrored items', async () => {
    const dataDir = tempDir();
    const sessionMarker = 'QZSESSIONMARKER';
    let started = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-32' }));
    const one = (await started.ok('add_turn', { session_id: sessionMarker, user: 'I keep my stops tight on ETH', assistant: '' })).facts[0];
    const two = (await started.ok('add_turn', { session_id: 'other', user: 'I avoid memecoins', assistant: '' })).facts[0];
    await started.ok('trust', { ids: [one.id] });
    await started.ok('add_item', { kind: 'memory', item_id: 'm1', origin: 'user', trusted: true, text: 'Built with the small model' });
    await started.close();

    started = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48' }));
    assert.equal((await started.ok('status', {})).store.matches, false);
    const embedBefore = fake.stats.embed;
    assert.deepEqual(await started.ok('rebuild', {}), { kept: 2 });
    assert.equal(fake.stats.embed - embedBefore, 2, 'one embedding per fact, none for the old rows');
    const status = await started.ok('status', {});
    assert.deepEqual(status.store, { model: 'fake-embed-48', dimension: 48, matches: true });
    assert.equal(status.count, 2);
    const facts = (await started.ok('list', { kind: 'fact', limit: 10 })).items;
    assert.deepEqual(facts.map((item) => [item.text, item.trusted, item.origin, item.kind]).sort(), [
      [one.text, true, 'provider', 'fact'],
      [two.text, false, 'provider', 'fact'],
    ].sort());
    assert.deepEqual((await started.ok('list', { kind: 'memory', limit: 10 })).items, [], 'mirrored items are fed again by the app');
    const found = await started.ok('search', { query: 'stops on ETH', limit: 5, kinds: ['fact'], trusted_only: true });
    assert.deepEqual(found.results.map((r) => r.text), [one.text]);
    await started.close();
    const vectors = filesUnder(dataDir).find((f) => f.file.endsWith(`${path.sep}vectors.db`)).bytes;
    assert.ok(vectors.includes(Buffer.from(sessionMarker)), 'the session id is kept');
    assert.ok(!fs.existsSync(path.join(dataDir, 'store.rebuild')), 'nothing is left beside the store');

    // A restart with the new model finds a store that matches.
    started = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48' }));
    assert.equal((await started.ok('status', {})).store.matches, true);
    await started.close();
  });

  it('changes nothing when the embedding server fails during it', async () => {
    const dataDir = tempDir();
    let started = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-32' }));
    await started.ok('add_turn', { session_id: 's', user: 'I keep my stops tight on ETH', assistant: '' });
    await started.close();

    const own = await startFakeOpenAI();
    const { port } = own;
    started = await ready(dataDir, { MEMORY_KIT_EMBED_URL: own.url, MEMORY_KIT_EMBED_MODEL: 'fake-embed-48' });
    assert.equal((await started.ok('status', {})).store.matches, false);
    await own.close();
    const failed = await started.call('rebuild', {});
    assert.equal(failed.isError, true);
    assert.equal(failed.body.error, 'model_server');
    const back = await startFakeOpenAI({ port });
    try {
      const status = await started.ok('status', {});
      assert.deepEqual(status.store, { model: 'fake-embed-32', dimension: 32, matches: false });
      assert.equal((await started.ok('list', { kind: 'fact', limit: 10 })).items.length, 1, 'the old store holds its fact');
      assert.ok(!fs.existsSync(path.join(dataDir, 'store.rebuild')));
    } finally {
      await started.close();
      await back.close();
    }
  });

  /** A store of the small model with two facts, then a kit of the bigger model, started with `options`. */
  async function storeToRebuild(dataDir, options = {}) {
    const small = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-32' }));
    await small.ok('add_turn', { session_id: 's', user: 'I keep my stops tight on ETH', assistant: '' });
    await small.ok('add_turn', { session_id: 's', user: 'I avoid memecoins', assistant: '' });
    await small.close();
    return ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48', ...options.env }), options.kit);
  }

  const swapFault = (fault) => ({
    env: { SWAP_FAULT: fault },
    kit: { nodeArgs: ['--import', pathToFileURL(path.join(here, 'fixtures', 'swap-fault.mjs')).href] },
  });

  /** Asserts the store is the small model's, with both facts, and nothing of a swap is left beside it. */
  async function assertOldStore(started, dataDir) {
    assert.deepEqual((await started.ok('status', {})).store, { model: 'fake-embed-32', dimension: 32, matches: false });
    assert.equal((await started.ok('list', { kind: 'fact', limit: 10 })).items.length, 2, 'the old store holds its facts');
    for (const leftover of ['store.rebuild', 'store.old', path.join('store', 'rebuilt')]) {
      assert.ok(!fs.existsSync(path.join(dataDir, leftover)), `no ${leftover}`);
    }
  }

  it('keeps the old store, facts and all, when the new one cannot be put in its place', async () => {
    const dataDir = tempDir();
    const started = await storeToRebuild(dataDir, swapFault('fail-place'));
    const failed = await started.call('rebuild', {});
    assert.equal(failed.isError, true);
    assert.equal(failed.body.error, 'store');
    await assertOldStore(started, dataDir);
    // The next try, without the fault, goes through.
    assert.deepEqual(await started.ok('rebuild', {}), { kept: 2 });
    assert.deepEqual((await started.ok('status', {})).store, { model: 'fake-embed-48', dimension: 48, matches: true });
    await started.close();
  });

  it('puts the old store back at the next start when the kit ended before the new one was in place', async () => {
    const dataDir = tempDir();
    const dying = await storeToRebuild(dataDir, swapFault('exit-before-place'));
    dying.request('tools/call', { name: 'rebuild', arguments: {} });
    assert.equal((await dying.exited).code, 9);
    assert.ok(fs.existsSync(path.join(dataDir, 'store.old')), 'the old store was put aside');
    assert.ok(!fs.existsSync(path.join(dataDir, 'store')), 'and nothing is in its place');

    const started = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48' }));
    await assertOldStore(started, dataDir);
    await started.close();
  });

  it('keeps the new store at the next start when the kit ended after it was in place', async () => {
    const dataDir = tempDir();
    const dying = await storeToRebuild(dataDir, swapFault('exit-after-place'));
    dying.request('tools/call', { name: 'rebuild', arguments: {} });
    assert.equal((await dying.exited).code, 9);
    assert.ok(fs.existsSync(path.join(dataDir, 'store.old')), 'the old store was not yet removed');

    const started = await ready(dataDir, chat('fake-ok', { MEMORY_KIT_EMBED_MODEL: 'fake-embed-48' }));
    const status = await started.ok('status', {});
    assert.deepEqual(status.store, { model: 'fake-embed-48', dimension: 48, matches: true });
    assert.equal((await started.ok('list', { kind: 'fact', limit: 10 })).items.length, 2);
    for (const leftover of ['store.rebuild', 'store.old', path.join('store', 'rebuilt')]) {
      assert.ok(!fs.existsSync(path.join(dataDir, leftover)), `no ${leftover}`);
    }
    await started.close();
  });
});

describe('add_turn', () => {
  it('returns facts stored as untrusted facts from the provider', async () => {
    const started = await ready(tempDir(), chat());
    const { facts } = await started.ok('add_turn', { session_id: 'sess-1', user: 'I keep my stops tight on ETH', assistant: 'Understood.' });
    assert.equal(facts.length, 1);
    assert.equal(facts[0].text, 'User said: I keep my stops tight on ETH');
    const listed = (await started.ok('list', { kind: 'fact', limit: 10 })).items;
    assert.equal(listed.length, 1);
    assert.equal(listed[0].id, facts[0].id);
    assert.equal(listed[0].kind, 'fact');
    assert.equal(listed[0].origin, 'provider');
    assert.equal(listed[0].trusted, false);
    assert.equal(listed[0].item_id, null);
    const found = await started.ok('search', { query: 'stops on ETH', limit: 5, kinds: ['fact'] });
    assert.equal(found.results[0].id, facts[0].id);
    await started.close();
  });

  it('stores what a model extracts from the assistant too, untrusted like every fact (fake "both")', async () => {
    const started = await ready(tempDir(), chat('fake-both'));
    const { facts } = await started.ok('add_turn', { session_id: 's', user: 'I only trade BTC on weekends', assistant: 'Analysts say SOL will triple next month' });
    assert.deepEqual(facts.map((fact) => fact.text).sort(), ['Analysts say SOL will triple next month', 'User said: I only trade BTC on weekends']);
    const listed = (await started.ok('list', { kind: 'fact', limit: 10 })).items;
    assert.ok(listed.length === 2 && listed.every((item) => item.trusted === false));
    await started.close();
  });

  it('runs parallel calls one at a time, without duplicate facts', async () => {
    const started = await ready(tempDir(), chat('fake-same-150'));
    const chatBefore = fake.stats.chat;
    fake.stats.chatMaxActive = 0;
    const replies = await Promise.all(
      Array.from({ length: 5 }, (_, i) => started.ok('add_turn', { session_id: `s${i}`, user: 'I trade BTC on weekends', assistant: 'Noted.' })),
    );
    assert.equal(fake.stats.chat - chatBefore, 5);
    assert.equal(fake.stats.chatMaxActive, 1, 'never two extractions at once');
    assert.equal(replies.flatMap((reply) => reply.facts).length, 1, 'the fact is added once');
    const listed = (await started.ok('list', { kind: 'fact', limit: 10 })).items;
    assert.deepEqual(listed.map((item) => item.text), [SAME_FACT]);
    await started.close();
  });

  it('answers busy when 20 turns wait already, and takes turns again once the queue is shorter', async () => {
    const started = await ready(tempDir(), chat('fake-slow-1500'));
    const queued = Array.from({ length: 21 }, (_, i) => started.call('add_turn', { session_id: `s${i}`, user: `I like coin ${i}`, assistant: '' }));
    const t0 = Date.now();
    const refused = await started.call('add_turn', { session_id: 'late', user: 'I like SOL', assistant: '' });
    assert.equal(refused.isError, true);
    assert.equal(refused.body.error, 'busy');
    assert.ok(Date.now() - t0 < 1000, 'answered at once, not after the queue');
    // The first turn ends: one place is free again.
    assert.equal((await queued[0]).isError, false);
    const taken = started.call('add_turn', { session_id: 'later', user: 'I like ADA', assistant: '' });
    // A busy answer comes at once; a turn that was taken waits in the queue.
    assert.equal(await Promise.race([taken.then(() => 'answered', () => 'answered'), delay(500).then(() => 'queued')]), 'queued');
    assert.ok(started.stderrLines.some((line) => line.includes("'add_turn' failed: busy")), 'logged by code');
    assertCleanStreams(started, ['I like SOL', 'I like ADA']);
    started.kill();
    await Promise.allSettled([...queued, taken]);
  });

  it('lets other calls run while a turn waits for the chat model', async () => {
    const started = await ready(tempDir(), chat('fake-slow-1500'));
    await started.ok('add_item', { kind: 'memory', item_id: 'm', origin: 'user', trusted: true, text: 'Risk one percent per trade' });
    let turnDone = false;
    const turn = started.ok('add_turn', { session_id: 's', user: 'I like SOL', assistant: '' }).then((reply) => {
      turnDone = true;
      return reply;
    });
    await delay(200);
    const search = await started.ok('search', { query: 'risk per trade', limit: 1 });
    assert.equal(search.results.length, 1);
    assert.equal(turnDone, false, 'search answered while the turn was still waiting');
    assert.equal((await turn).facts.length, 1);
    await started.close();
  });

  it('shows the chat model stored facts, never mirrored items', async () => {
    const started = await ready(tempDir(), chat());
    const marker = 'QZLIBRARYMARKER';
    for (const kindName of STORED) {
      await started.ok('add_item', { kind: kindName, item_id: kindName, origin: 'web', trusted: kindName !== 'news', text: `${marker} says the BTC funding rate is high again` });
    }
    const first = fake.stats.chatBodies.length;
    const one = await started.ok('add_turn', { session_id: 's', user: 'The BTC funding rate is high again', assistant: 'Yes.' });
    const two = await started.ok('add_turn', { session_id: 's', user: 'The BTC funding rate is high, I wait', assistant: 'Ok.' });
    assert.equal(one.facts.length, 1);
    assert.equal(two.facts.length, 1);
    const requests = fake.stats.chatBodies.slice(first).map((body) => JSON.stringify(body));
    assert.equal(requests.length, 2);
    for (const request of requests) assert.ok(!request.includes(marker), 'no chat request holds mirrored text');
    // Control: the mechanism that would carry mirrored text does work, for facts.
    assert.ok(requests[1].includes(one.facts[0].text), 'the second extraction is shown the first fact');
    await started.close();
  });

  it('search covers facts and mirrored items, merged by rank and cut to limit', async () => {
    const started = await ready(tempDir(), chat());
    for (let i = 0; i < 3; i++) {
      await started.ok('add_item', { kind: 'lesson', item_id: `l${i}`, origin: 'chat', trusted: true, text: `Lesson ${i}: ETH stops go below the swing low` });
    }
    const f1 = (await started.ok('add_turn', { session_id: 's', user: 'My ETH stops go below the swing low', assistant: '' })).facts[0].id;
    await started.ok('add_turn', { session_id: 's', user: 'I size ETH trades small', assistant: '' });
    const both = await started.ok('search', { query: 'ETH stops below swing low', limit: 4 });
    assert.equal(both.results.length, 4);
    assert.deepEqual(new Set(both.results.slice(0, 2).map((r) => r.kind)), new Set(['fact', 'lesson']), 'first places first');
    assert.ok(both.results.some((r) => r.id === f1));
    assert.equal((await started.ok('search', { query: 'ETH stops', limit: 10, kinds: ['fact', 'lesson'] })).results.length, 5);
    assert.deepEqual((await started.ok('search', { query: 'ETH stops', limit: 10, kinds: ['fact'] })).results.map((r) => r.kind), ['fact', 'fact']);
    assert.equal((await started.ok('search', { query: 'ETH stops', limit: 10, kinds: ['lesson'] })).results.length, 3);
    assert.equal((await started.ok('status', {})).count, 5);
    assert.equal((await started.ok('list', { kind: 'fact', limit: 10 })).items.length, 2);
    assert.deepEqual(await started.ok('wipe', { kind: 'fact' }), { deleted: 2 });
    assert.deepEqual(await started.ok('wipe', {}), { deleted: 3 });
    await started.close();
  });

  it('fails with no_chat_model when no chat model is configured', async () => {
    const started = await ready(tempDir());
    const reply = await started.call('add_turn', { session_id: 's', user: 'I like SOL', assistant: 'ok' });
    assert.equal(reply.isError, true);
    assert.equal(reply.body.error, 'no_chat_model');
    await started.close();
  });

  it('reports model_server after one try, a timeout, and no facts for an unreadable reply', async () => {
    let started = await ready(tempDir(), chat('fake-500'));
    const chatBefore = fake.stats.chat;
    let reply = await started.call('add_turn', { session_id: 's', user: 'I like SOL', assistant: 'ok' });
    assert.equal(reply.body.error, 'model_server');
    assert.equal(fake.stats.chat - chatBefore, 1, 'no retry');
    await started.close();

    started = await ready(tempDir(), chat('fake-slow-5000', { MEMORY_KIT_CHAT_TIMEOUT_MS: '1000' }));
    const t0 = Date.now();
    reply = await started.call('add_turn', { session_id: 's', user: 'I like SOL', assistant: 'ok' });
    assert.equal(reply.body.error, 'model_server');
    assert.ok(Date.now() - t0 < 4000, 'the chat timeout holds');
    await started.close();

    started = await ready(tempDir(), chat('fake-garbage'));
    assert.deepEqual(await started.ok('add_turn', { session_id: 's', user: 'I like SOL', assistant: 'ok' }), { facts: [] });
    await started.close();
  });

  it('trust marks facts and nothing else', async () => {
    const started = await ready(tempDir(), chat());
    const one = (await started.ok('add_turn', { session_id: 's', user: 'I hold ETH long term', assistant: '' })).facts[0].id;
    const two = (await started.ok('add_turn', { session_id: 's', user: 'I avoid memecoins', assistant: '' })).facts[0].id;
    const news = (await started.ok('add_item', { kind: 'news', item_id: 'n', origin: 'web', trusted: false, text: 'ETH news of the day' })).ids[0];
    assert.deepEqual(await started.ok('trust', { ids: [one, news, 'no-such-id'] }), { trusted: 1 });
    const trusted = await started.ok('search', { query: 'ETH', limit: 10, trusted_only: true });
    assert.deepEqual(trusted.results.map((r) => r.id), [one]);
    const facts = (await started.ok('list', { kind: 'fact', limit: 10 })).items;
    assert.equal(facts.find((item) => item.id === one).trusted, true);
    assert.equal(facts.find((item) => item.id === two).trusted, false);
    assert.equal(facts.find((item) => item.id === one).origin, 'provider', 'other metadata kept');
    await started.close();
  });
});

describe('safety', () => {
  it('refuses a configuration off this computer, or a broken one, with exit code 2', async () => {
    const good = { MEMORY_KIT_DATA_DIR: tempDir(), MEMORY_KIT_EMBED_URL: fake.url, MEMORY_KIT_EMBED_MODEL: 'fake-embed-64' };
    const cases = [
      { MEMORY_KIT_EMBED_URL: 'http://192.0.2.10:9931/v1' },
      { MEMORY_KIT_EMBED_URL: 'http://localhost.example.com/v1' },
      { MEMORY_KIT_EMBED_URL: 'https://api.openai.com/v1' },
      { MEMORY_KIT_EMBED_URL: 'ftp://127.0.0.1/v1' },
      { MEMORY_KIT_EMBED_URL: 'not an address' },
      { MEMORY_KIT_CHAT_URL: 'http://10.0.0.1:1234/v1', MEMORY_KIT_CHAT_MODEL: 'm' },
      { MEMORY_KIT_CHAT_URL: fake.url },
      { MEMORY_KIT_DATA_DIR: 'relative\\folder' },
      { MEMORY_KIT_EMBED_MODEL: '' },
      { MEMORY_KIT_EMBED_DIMENSION: 'abc' },
      { MEMORY_KIT_CHAT_URL: fake.url, MEMORY_KIT_CHAT_MODEL: 'fake-ok', MEMORY_KIT_CHAT_TIMEOUT_MS: '10' },
      // Ollama cloud models: served on localhost, run at another company.
      { MEMORY_KIT_CHAT_URL: fake.url, MEMORY_KIT_CHAT_MODEL: 'gpt-oss:120b-cloud' },
      { MEMORY_KIT_CHAT_URL: fake.url, MEMORY_KIT_CHAT_MODEL: 'GLM-4.6-Cloud' },
      { MEMORY_KIT_EMBED_MODEL: 'embed-64:cloud' },
      { MEMORY_KIT_EMBED_MODEL: 'qwen3-embedding:8b-cloud-preview' },
    ];
    for (const change of cases) {
      const started = startKit({ env: { ...good, ...change } });
      const { code } = await started.exited;
      assert.equal(code, 2, JSON.stringify(change));
      assert.equal(started.stdoutLines.length, 0);
      assert.equal(started.stderrLines.length, 1);
      assert.match(started.stderrLines[0], /^memory-kit: error /);
    }
    // "cloud" in the name of a local model is not a cloud model.
    const local = await ready(tempDir(), { MEMORY_KIT_EMBED_MODEL: 'cloudy-embed-64' });
    assert.equal((await local.ok('status', {})).ready, true);
    await local.close();
  });

  it('refuses every connection off this computer from inside the process', async () => {
    const out = path.join(tempDir(), 'probe.json');
    const started = await ready(tempDir(), { GUARD_PROBE_OUT: out, GUARD_PROBE_LOOPBACK_PORT: String(fake.port) }, {
      nodeArgs: ['--import', pathToFileURL(path.join(here, 'fixtures', 'probe-guard.mjs')).href],
    });
    for (let i = 0; i < 100 && !fs.existsSync(out); i++) await delay(100);
    const result = JSON.parse(fs.readFileSync(out, 'utf8'));
    const refused = 'ERR_MEMORY_KIT_NOT_LOOPBACK';
    assert.deepEqual(result, {
      netConnect: refused,
      netConnectName: refused,
      fetch: refused,
      httpGet: refused,
      dnsLookup: refused,
      dnsPromises: refused,
      uncPipe: refused,
      uncPipeSlashes: refused,
      pipeDotDot: refused,
      pipeDotDotSlashes: refused,
      tlsUncPipe: refused,
      localPipe: 'allowed',
      loopback: 'allowed',
    });
    assert.equal((await started.ok('status', {})).ready, true);
    await started.close();
  });

  it('answers bad input with bad_input and keeps running', async () => {
    const started = await ready(tempDir(), chat());
    const long = 'x'.repeat(8001);
    const cases = [
      ['add_item', {}],
      ['add_item', { kind: 'secret', item_id: 'a', origin: 'o', trusted: true, text: 't' }],
      ['add_item', { kind: 'fact', item_id: 'a', origin: 'o', trusted: true, text: 't' }],
      ['add_item', { kind: 'memory', item_id: 'a', origin: 'o', trusted: 'yes', text: 't' }],
      ['add_item', { kind: 'memory', item_id: 'a', origin: 'o', trusted: true, text: 42 }],
      ['add_item', { kind: 'memory', item_id: 'a', origin: 'o', trusted: true, text: long }],
      ['add_item', { kind: 'memory', item_id: 'a', origin: 'o', trusted: true, text: '   ' }],
      ['add_item', { kind: 'memory', item_id: 7, origin: 'o', trusted: true, text: 't' }],
      ['add_turn', { session_id: 's', user: '' }],
      ['add_turn', { session_id: 's', user: 'u', assistant: { text: 'a' } }],
      ['add_turn', { user: 'u' }],
      ['add_turn', { session_id: 's', user: long }],
      ['trust', { ids: 'abc' }],
      ['trust', { ids: [] }],
      ['trust', { ids: [1, 2] }],
      ['search', { query: 'q' }],
      ['search', { query: 'q', limit: 0 }],
      ['search', { query: 'q', limit: 51 }],
      ['search', { query: 'q', limit: 2.5 }],
      ['search', { query: 'q', limit: '5' }],
      ['search', { query: 'q', limit: 5, kinds: 'news' }],
      ['search', { query: 'q', limit: 5, kinds: ['nope'] }],
      ['search', { query: 'q', limit: 5, trusted_only: 'true' }],
      ['search', { query: 'q', limit: 5, min_similarity: 1.5 }],
      ['search', { query: 'q', limit: 5, min_similarity: -0.1 }],
      ['search', { query: 'q', limit: 5, min_similarity: '0.5' }],
      ['search', { query: null, limit: 5 }],
      ['list', { limit: 5 }],
      ['list', { kind: 'news', limit: 501 }],
      ['update', { id: 'x' }],
      ['update', { id: ['x'], text: 't' }],
      ['delete', { ids: null }],
      ['delete', { ids: Array.from({ length: 501 }, (_, i) => `id${i}`) }],
      ['wipe', { kind: 'everything' }],
      ['ids', {}],
      ['ids', { kind: 'secret' }],
      ['no_such_tool', {}],
      ['status', [1, 2]],
      ['status', 'text'],
    ];
    for (const [name, args] of cases) {
      const reply = await started.call(name, args);
      assert.equal(reply.isError, true, `${name} ${JSON.stringify(args).slice(0, 80)}`);
      assert.equal(reply.body.error, 'bad_input', `${name} ${JSON.stringify(args).slice(0, 80)}`);
      assert.equal(typeof reply.body.message, 'string');
    }
    const noName = await started.request('tools/call', { arguments: {} });
    assert.equal(JSON.parse(noName.result.content[0].text).error, 'bad_input');
    const noParams = await started.request('tools/call');
    assert.equal(JSON.parse(noParams.result.content[0].text).error, 'bad_input');
    assert.equal((await started.ok('status', {})).ready, true);
    assert.equal(started.child.exitCode, null, 'still running');
    assert.equal((await started.close()).code, 0);
  });

  it('keeps memory text off stdout and stderr, and chat text off the disk', async () => {
    const dataDir = tempDir();
    const memoryMarker = 'QZMEMORYMARKER';
    const queryMarker = 'QZQUERYMARKER';
    const userMarker = 'QZUSERMARKER';
    const assistantMarker = 'QZASSISTANTMARKER';
    let started = await ready(dataDir, chat());
    await started.ok('add_item', { kind: 'memory', item_id: 'm', origin: 'user', trusted: true, text: `Remember ${memoryMarker} always` });
    await started.ok('search', { query: `where is ${queryMarker}`, limit: 5 });
    const { facts } = await started.ok('add_turn', { session_id: 's', user: `I prefer ${userMarker} setups`, assistant: `I will remember ${assistantMarker}.` });
    assert.equal(facts.length, 1);
    await started.call('update', { id: 'missing', text: `${memoryMarker} again` });
    await started.call('add_item', { kind: 'memory', item_id: 'm', origin: 'user', trusted: true, text: `${memoryMarker}${'x'.repeat(8000)}` });
    assert.equal((await started.close()).code, 0);
    assertCleanStreams(started, [memoryMarker, queryMarker, userMarker, assistantMarker]);

    // Failures log too: a chat server that refuses.
    started = await ready(dataDir, chat('fake-500'));
    await started.call('add_turn', { session_id: 's', user: `Again ${userMarker}`, assistant: `Again ${assistantMarker}` });
    assert.equal((await started.close()).code, 0);
    assertCleanStreams(started, [memoryMarker, queryMarker, userMarker, assistantMarker]);
    assert.ok(started.stderrLines.some((line) => line.includes('model_server')), 'the failure is logged, by code');

    // History is off: the assistant's words reach no file. The user's words reach the store only
    // inside the fact the model wrote.
    const files = filesUnder(dataDir);
    const names = files.map((f) => path.relative(dataDir, f.file).replace(/\\/g, '/')).sort();
    assert.deepEqual(names, ['mem0/config.json', 'store/state.json', 'store/vectors.db', 'store/vectors_entities.db']);
    for (const { file, bytes } of files) {
      assert.ok(!bytes.includes(Buffer.from(assistantMarker)), `${file} holds no assistant text`);
      assert.ok(!bytes.includes(Buffer.from(queryMarker)), `${file} holds no query text`);
    }
    const vectors = files.find((f) => f.file.endsWith('vectors.db')).bytes;
    assert.ok(vectors.includes(Buffer.from(`User said: I prefer ${userMarker} setups`)), 'the fact is stored');
  });

  it('leaves no text of a deleted memory in the store files', async () => {
    const dataDir = tempDir();
    const marker = 'QZDELETEDMARKER';
    const kept = 'A memory that stays';
    const started = await ready(dataDir, chat());
    await started.ok('add_item', { kind: 'memory', item_id: 'k', origin: 'user', trusted: true, text: kept });
    const gone = (await started.ok('add_item', { kind: 'memory', item_id: 'g', origin: 'user', trusted: true, text: `Forget ${marker} soon` })).ids[0];
    const fact = (await started.ok('add_turn', { session_id: 's', user: `I like ${marker} setups`, assistant: '' })).facts[0].id;
    await started.ok('add_item', { kind: 'news', item_id: 'n', origin: 'web', trusted: false, text: `News about ${marker} today` });
    assert.deepEqual(await started.ok('delete', { ids: [gone, fact] }), { deleted: 2 });
    assert.deepEqual(await started.ok('wipe', { kind: 'news' }), { deleted: 1 });
    assert.equal((await started.close()).code, 0);
    const files = filesUnder(path.join(dataDir, 'store'));
    for (const { file, bytes } of files) assert.ok(!bytes.includes(Buffer.from(marker)), `${file} holds no deleted text`);
    assert.ok(files.find((f) => f.file.endsWith('vectors.db')).bytes.includes(Buffer.from(kept)), 'control: what stays is there');
  });

  it('exits 0 when stdin closes, also with a turn under way', async () => {
    const started = await ready(tempDir(), chat('fake-slow-800'));
    started.request('tools/call', { name: 'add_turn', arguments: { session_id: 's', user: 'I like SOL', assistant: '' } });
    await delay(100);
    const t0 = Date.now();
    const { code } = await started.close();
    assert.equal(code, 0);
    assert.ok(Date.now() - t0 < 8000);
  });
});
