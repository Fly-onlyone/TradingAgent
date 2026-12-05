// A live test against a real local embedding server: stores 20 trading sentences and prints where
// five paraphrased questions rank the sentence they ask about. It runs only when
// MEMORY_KIT_LIVE_EMBED_URL (a loopback address) and MEMORY_KIT_LIVE_EMBED_MODEL are set, and makes
// about 30 embedding calls. A rank is printed, not asserted: it measures the model, not the kit.
import { it } from 'node:test';
import assert from 'node:assert/strict';
import { startKit, tempDir } from './kit-client.mjs';

const url = process.env.MEMORY_KIT_LIVE_EMBED_URL;
const model = process.env.MEMORY_KIT_LIVE_EMBED_MODEL;

const sentences = [
  'I never use more than 3x leverage on BTC perpetuals',
  'I close all positions before major US CPI releases',
  'My stop loss is always placed below the last swing low',
  'I prefer trading ETH during the London session',
  'I avoid trading on weekends because liquidity is thin',
  'After three losing trades in a row I stop trading for the day',
  'I take partial profit at 1.5R and move the stop to break even',
  'I do not hold altcoins through token unlock events',
  'High funding rates usually precede a long squeeze',
  'I size positions so a stop out costs at most 1 percent of the account',
  'I like mean reversion setups on SOL in ranging markets',
  'I never add to a losing position',
  'Spot BTC is my long term holding; I do not trade it',
  'Breakouts on low volume tend to fail for me',
  'I use limit orders to enter and market orders only to exit in a hurry',
  'The FOMC meeting days make me reduce position size by half',
  'I keep 30 percent of the account in USDT as dry powder',
  'Chasing green candles after a 10 percent move lost money',
  'I check open interest before entering a breakout trade',
  'I prefer isolated margin over cross margin',
];

const questions = [
  ['how much leverage do I allow myself on bitcoin', 0],
  ['what do I do around inflation data announcements', 1],
  ['when should I stop for the day after losses', 5],
  ['do I trade on Saturday and Sunday', 4],
  ['should I average down', 11],
];

it('ranks paraphrased questions against a real embedding model', { skip: !(url && model) && 'MEMORY_KIT_LIVE_EMBED_URL and MEMORY_KIT_LIVE_EMBED_MODEL are not set', timeout: 600000 }, async (t) => {
  const kit = startKit({ env: { MEMORY_KIT_DATA_DIR: tempDir(), MEMORY_KIT_EMBED_URL: url, MEMORY_KIT_EMBED_MODEL: model } });
  try {
    await kit.handshake();
    let t0 = Date.now();
    const status = await kit.ok('status', {});
    t.diagnostic(`status: ready ${status.ready}, dimension ${status.embedder.dimension}, ${Date.now() - t0} ms (first call may wake the server)`);
    assert.equal(status.ready, true);
    t0 = Date.now();
    const ids = [];
    for (const [i, text] of sentences.entries()) {
      ids.push((await kit.ok('add_item', { kind: 'lesson', item_id: `s${i}`, origin: 'live-test', trusted: true, text })).ids[0]);
    }
    t.diagnostic(`20 add_item: ${Date.now() - t0} ms`);
    for (const [question, expected] of questions) {
      t0 = Date.now();
      const { results } = await kit.ok('search', { query: question, limit: 50 });
      const rank = results.findIndex((r) => r.id === ids[expected]) + 1;
      t.diagnostic(`rank ${rank || 'none'} of ${results.length} (${Date.now() - t0} ms): ${question}`);
    }
    assert.equal((await kit.close()).code, 0);
  } finally {
    kit.kill();
  }
});
