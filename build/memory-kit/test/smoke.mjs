// The smoke test bundle.ps1 runs with the bundled Node against the bundled (pruned) kit:
//   node smoke.mjs <bundle folder, the one that holds server.mjs>
// 1. better-sqlite3 loads its native module and does a round trip in memory.
// 2. server.mjs answers initialize, tools/list and status, stores an item and finds it again, against
//    a fake embedding server on a loopback port and a throwaway data folder, and exits 0 when stdin
//    closes.
// Prints one line and exits 0 on success; exits 1 with the reason otherwise.
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { startFakeOpenAI } from './fake-openai.mjs';
import { startKit, tempDir } from './kit-client.mjs';

const appDir = path.resolve(process.argv[2] ?? '');
const check = (condition, message) => {
  if (!condition) throw new Error(message);
};

let fake;
let kit;
try {
  check(fs.existsSync(path.join(appDir, 'server.mjs')), `No server.mjs in ${appDir}`);
  const Database = createRequire(path.join(appDir, 'package.json'))('better-sqlite3');
  const db = new Database(':memory:');
  db.exec('CREATE TABLE t (v TEXT)');
  db.prepare('INSERT INTO t (v) VALUES (?)').run('round trip');
  check(db.prepare('SELECT v FROM t').get().v === 'round trip', 'better-sqlite3 did not return what it stored.');
  const sqliteVersion = db.prepare('SELECT sqlite_version() AS v').get().v;
  db.close();

  fake = await startFakeOpenAI();
  const dataDir = tempDir('memory-kit-smoke-');
  const t0 = Date.now();
  kit = startKit({
    server: path.join(appDir, 'server.mjs'),
    env: { MEMORY_KIT_DATA_DIR: dataDir, MEMORY_KIT_EMBED_URL: fake.url, MEMORY_KIT_EMBED_MODEL: 'fake-embed-64' },
  });
  const timer = setTimeout(() => {
    kit.kill();
    console.error('memory kit smoke test timed out');
    process.exit(1);
  }, 60000);
  const init = await kit.handshake();
  check(init.result?.serverInfo?.name === 'memory-kit', 'initialize was not answered by the memory kit.');
  const tools = (await kit.request('tools/list', {})).result?.tools ?? [];
  check(tools.length === 11, `tools/list returned ${tools.length} tools.`);
  const status = await kit.ok('status', {});
  check(status.ready === true && status.embedder.dimension === 64 && status.mem0 === '3.3.1', `status is wrong: ${JSON.stringify(status)}`);
  const startMs = Date.now() - t0;
  const { ids } = await kit.ok('add_item', { kind: 'lesson', item_id: 'smoke', origin: 'smoke', trusted: true, text: 'The bundle stores and finds a lesson' });
  const { results } = await kit.ok('search', { query: 'bundle finds lesson', limit: 1 });
  check(results[0]?.id === ids[0], 'search did not find the stored item.');
  const { code } = await kit.close();
  check(code === 0, `the kit exited with ${code} when stdin closed.`);
  check(kit.stdoutLines.every((line) => JSON.parse(line).jsonrpc === '2.0'), 'stdout held a line that is not a protocol message.');
  check(kit.stderrLines.every((line) => line.startsWith('memory-kit: ')), 'stderr held a line not written by the kit.');
  clearTimeout(timer);
  fs.rmSync(dataDir, { recursive: true, force: true });
  console.log(`memory kit smoke test passed: Node ${process.version}, SQLite ${sqliteVersion}, mem0 ${status.mem0}, ready in ${startMs} ms`);
  await fake.close();
} catch (error) {
  console.error(`memory kit smoke test failed: ${error.message}`);
  kit?.kill();
  await fake?.close();
  process.exit(1);
}
