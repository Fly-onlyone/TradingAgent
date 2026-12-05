// The memory kit: a sidecar that keeps the app's long-term memory with Mem0 open source
// (mem0ai, pinned in package.json). The app starts it as a child process and speaks JSON-RPC 2.0 to
// it over stdin and stdout, one JSON object per line, with the same client it uses for the OKX trade
// kit (methods initialize, tools/list, tools/call). The contract between the two (environment, tools,
// error codes) is written in the vault note on the memory kit; this file implements it.
//
// What this file guarantees, and why it is written the way it is:
// - Nothing leaves the computer. Both model servers must be on a loopback address or the kit exits
//   with code 2, and every socket, TLS and DNS call that is not loopback throws, whatever asked for
//   it. Mem0 is imported only after that guard is in place, after its telemetry is switched off and
//   after every API key is removed from the environment (its defaults would send an OpenAI key to
//   whatever server is configured).
// - stdout carries protocol lines only; console output of the libraries is dropped. stderr carries
//   lines that start with "memory-kit:" and hold fixed sentences, never the text of a memory, a query,
//   a chat turn or a model reply. Error messages sent back to the app are fixed sentences too.
// - Every file is written under MEMORY_KIT_DATA_DIR. Mem0's history store is off, because it keeps
//   the raw text of every chat turn.
// - Facts from chat turns and mirrored items (memories, strategies, lessons, patterns, news) are in
//   two Mem0 scopes, so the chat model that extracts facts is shown stored facts only, never news or
//   imported text. search, list, delete, wipe and status cover both.
// - add_turn calls run one at a time: Mem0 compares new facts with stored ones before it adds, and
//   two extractions at once add the same fact twice. At most MAX_WAITING_TURNS wait; one more answers
//   busy. Other calls run alongside. A full wipe and a rebuild wait for every call under way and hold
//   the others back while they replace the store.
// - add_item replaces every copy stored before under the same kind and item id, so a retried or
//   orphaned copy cannot pile up beside the new one.
// - Neither model may be an Ollama cloud model: it is served on localhost, but sends the text on.
// - A bad argument answers bad_input; an exception inside a call answers an error code and the
//   process lives on. The process ends with code 0 when stdin closes.
import fs from 'node:fs';
import path from 'node:path';
import net from 'node:net';
import tls from 'node:tls';
import dns from 'node:dns';
import { fileURLToPath } from 'node:url';

// --- Logging and the two output streams -------------------------------------------------------

const rawStdoutWrite = process.stdout.write.bind(process.stdout);

/** One line to stderr. `message` must be a fixed sentence, optionally with a class name or a count. */
function log(level, message) {
  try {
    fs.writeSync(2, `memory-kit: ${level} ${message}\n`);
  } catch {
    // stderr is gone; nothing else can be done.
  }
}

function className(error) {
  const name = error?.constructor?.name ?? error?.name;
  return typeof name === 'string' && /^[A-Za-z0-9_$]{1,60}$/.test(name) ? name : 'Error';
}

// Libraries must not write to either stream: stdout is the protocol channel and stderr is a log
// that must never hold memory text. Their console output is dropped.
for (const method of ['log', 'info', 'warn', 'debug', 'error', 'trace', 'dir', 'dirxml', 'table', 'group', 'groupCollapsed', 'assert', 'count', 'timeLog']) {
  console[method] = () => {};
}
function swallowWrite(chunk, encoding, callback) {
  const done = typeof encoding === 'function' ? encoding : callback;
  if (typeof done === 'function') queueMicrotask(() => done());
  return true;
}
process.stdout.write = swallowWrite;
process.stderr.write = swallowWrite;
process.stdout.on('error', () => {
  // The app went away; stdin closes too and the kit stops then.
});
// Node's own warnings go to stderr in a free format. Deprecations (Mem0's dependencies use punycode)
// are dropped; any other warning is logged by its type only.
process.noDeprecation = true;
process.emitWarning = (warning, options) => {
  const type = typeof options === 'string' ? options : options?.type ?? className(warning);
  if (type !== 'DeprecationWarning') log('warn', `Node reported a warning (${/^[A-Za-z]{1,40}$/.test(type) ? type : 'Warning'}).`);
};

function send(message) {
  // JSON.stringify escapes line breaks inside strings, so a message is always one line.
  rawStdoutWrite(`${JSON.stringify(message)}\n`);
}

// --- The environment: keys out, Mem0's telemetry off ------------------------------------------

for (const name of Object.keys(process.env)) {
  const upper = name.toUpperCase();
  if (upper.endsWith('_API_KEY') || upper.startsWith('OPENAI_') || upper.startsWith('ANTHROPIC_')
    || upper.endsWith('_AUTH_TOKEN') || upper.endsWith('_PROXY')) {
    delete process.env[name];
  }
}
process.env.MEM0_TELEMETRY = 'false';

// --- Loopback guard -----------------------------------------------------------------------------

const NOT_LOOPBACK = 'ERR_MEMORY_KIT_NOT_LOOPBACK';

function isLoopback(host) {
  let value = String(host).trim().toLowerCase();
  if (value.startsWith('[') && value.endsWith(']')) value = value.slice(1, -1);
  if (value === 'localhost' || value === '::1' || value === '0:0:0:0:0:0:0:1') return true;
  if (value.startsWith('::ffff:')) value = value.slice(7);
  return net.isIPv4(value) && value.startsWith('127.');
}

function refusedConnection() {
  log('warn', 'A connection that would leave this computer was refused.');
  const error = new Error('Connections that leave this computer are refused.');
  error.code = NOT_LOOPBACK;
  return error;
}

// A pipe of this computer: \\.\pipe\name or \\?\pipe\name (either slash). Any other path that starts
// with two slashes is a UNC path, which names a pipe or a share of another computer. Elsewhere than
// Windows a socket path is a file on this computer. A ".." segment is refused everywhere: Windows
// resolves \\.\pipe\..\UNC\host\share to a share of another computer.
function isLocalPipe(pipePath) {
  const value = String(pipePath);
  if (value.replace(/\//g, '\\').split('\\').includes('..')) return false;
  if (process.platform === 'win32') return /^[\\/]{2}[.?][\\/]pipe[\\/]/i.test(value);
  return !/^[\\/]{2}/.test(value);
}

// Every TCP connection of Node, including http agents and the global fetch, goes through
// net.Socket.prototype.connect. Only a local pipe may go without a host.
// This guard is a net against a dependency that calls home (telemetry, a default address); it is not
// a wall against hostile code inside this process, which could put the original functions back.
const originalConnect = net.Socket.prototype.connect;
net.Socket.prototype.connect = function connect(...args) {
  let options = args[0];
  if (Array.isArray(options)) options = options[0];
  let host;
  let pipe;
  if (options !== null && typeof options === 'object') {
    host = options.host;
    pipe = options.path;
  } else if (typeof options === 'string' && !/^\d+$/.test(options)) {
    pipe = options;
  } else {
    host = typeof args[1] === 'string' ? args[1] : undefined;
  }
  if (pipe != null ? !isLocalPipe(pipe) : !isLoopback(host ?? 'localhost')) throw refusedConnection();
  return originalConnect.apply(this, args);
};

const originalTlsConnect = tls.connect;
tls.connect = function connect(...args) {
  const options = args[0] !== null && typeof args[0] === 'object' ? args[0] : { host: typeof args[1] === 'string' ? args[1] : undefined };
  // A socket given in is one that passed the guard above when it connected.
  if (options.socket == null && (options.path != null ? !isLocalPipe(options.path) : !isLoopback(options.host ?? 'localhost'))) {
    throw refusedConnection();
  }
  return originalTlsConnect.apply(this, args);
};

// A name is looked up only when it is a loopback name, and what it resolves to must be loopback
// too: a lookup of any other name would itself send a query off the computer.
const originalLookup = dns.lookup;
dns.lookup = function lookup(hostname, options, callback) {
  if (typeof options === 'function') {
    callback = options;
    options = {};
  }
  if (!isLoopback(hostname)) throw refusedConnection();
  return originalLookup.call(this, hostname, options, (error, address, family) => {
    if (error) return callback(error);
    const addresses = Array.isArray(address) ? address.map((entry) => entry.address) : [address];
    if (addresses.some((entry) => !isLoopback(entry))) return callback(refusedConnection());
    return callback(null, address, family);
  });
};
if (dns.promises?.lookup) {
  const originalPromiseLookup = dns.promises.lookup;
  dns.promises.lookup = async function lookup(hostname, options) {
    if (!isLoopback(hostname)) throw refusedConnection();
    const result = await originalPromiseLookup.call(this, hostname, options);
    const addresses = Array.isArray(result) ? result.map((entry) => entry.address) : [result.address];
    if (addresses.some((entry) => !isLoopback(entry))) throw refusedConnection();
    return result;
  };
}

// --- Configuration ------------------------------------------------------------------------------

/** Writes one line and ends the process with code 2: the app gave a configuration the kit refuses. */
function refuse(message) {
  log('error', message);
  process.exit(2);
}

function loopbackUrl(name) {
  const value = process.env[name];
  let url;
  try {
    url = new URL(value);
  } catch {
    return refuse(`${name} is not an address.`);
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') refuse(`${name} must be an http or https address.`);
  if (url.username || url.password) refuse(`${name} must not hold a user name or password.`);
  if (!isLoopback(url.hostname)) refuse(`${name} must be an address on this computer (127.0.0.0/8, ::1 or localhost).`);
  return value.replace(/\/+$/, '');
}

/**
 * True for an Ollama cloud model ("gpt-oss:120b-cloud", "glm-4.6-cloud"): Ollama serves it on
 * localhost, but runs it at another company, so the text would leave the computer after all.
 */
function isCloudModel(name) {
  const value = String(name).trim().toLowerCase();
  const colon = value.lastIndexOf(':');
  return value.endsWith('-cloud') || (colon >= 0 && value.slice(colon + 1).includes('cloud'));
}

function readConfig() {
  const env = process.env;
  const dataDir = env.MEMORY_KIT_DATA_DIR;
  if (!dataDir || !path.isAbsolute(dataDir)) refuse('MEMORY_KIT_DATA_DIR must be an absolute folder.');
  if (!env.MEMORY_KIT_EMBED_URL) refuse('MEMORY_KIT_EMBED_URL is missing.');
  const embedUrl = loopbackUrl('MEMORY_KIT_EMBED_URL');
  const embedModel = env.MEMORY_KIT_EMBED_MODEL ?? '';
  if (embedModel.trim() === '' || embedModel.length > 300) refuse('MEMORY_KIT_EMBED_MODEL is missing or too long.');
  let embedDimension = null;
  if (env.MEMORY_KIT_EMBED_DIMENSION) {
    if (!/^\d{1,5}$/.test(env.MEMORY_KIT_EMBED_DIMENSION) || Number(env.MEMORY_KIT_EMBED_DIMENSION) < 1) {
      refuse('MEMORY_KIT_EMBED_DIMENSION must be a whole number from 1 to 99999.');
    }
    embedDimension = Number(env.MEMORY_KIT_EMBED_DIMENSION);
  }
  const hasChatUrl = Boolean(env.MEMORY_KIT_CHAT_URL);
  const hasChatModel = Boolean(env.MEMORY_KIT_CHAT_MODEL);
  if (hasChatUrl !== hasChatModel) refuse('MEMORY_KIT_CHAT_URL and MEMORY_KIT_CHAT_MODEL must be set both or neither.');
  const chatUrl = hasChatUrl ? loopbackUrl('MEMORY_KIT_CHAT_URL') : null;
  const chatModel = hasChatModel ? env.MEMORY_KIT_CHAT_MODEL : null;
  if (chatModel !== null && (chatModel.trim() === '' || chatModel.length > 300)) refuse('MEMORY_KIT_CHAT_MODEL is too long.');
  if (isCloudModel(embedModel)) refuse('MEMORY_KIT_EMBED_MODEL names a cloud model, which sends the text off this computer.');
  if (chatModel !== null && isCloudModel(chatModel)) refuse('MEMORY_KIT_CHAT_MODEL names a cloud model, which sends the text off this computer.');
  let chatTimeoutMs = 120000;
  if (env.MEMORY_KIT_CHAT_TIMEOUT_MS) {
    if (!/^\d{1,8}$/.test(env.MEMORY_KIT_CHAT_TIMEOUT_MS) || Number(env.MEMORY_KIT_CHAT_TIMEOUT_MS) < 1000) {
      refuse('MEMORY_KIT_CHAT_TIMEOUT_MS must be a whole number of at least 1000.');
    }
    chatTimeoutMs = Number(env.MEMORY_KIT_CHAT_TIMEOUT_MS);
  }
  return { dataDir: path.resolve(dataDir), embedUrl, embedModel, embedDimension, chatUrl, chatModel, chatTimeoutMs };
}

const config = readConfig();
const storeDir = path.join(config.dataDir, 'store');
const vectorsPath = path.join(storeDir, 'vectors.db'); // must end in .db: Mem0 derives the entity store's file from it
const entitiesPath = path.join(storeDir, 'vectors_entities.db');
const statePath = path.join(storeDir, 'state.json');
/** Where rebuild makes the new store before it takes the place of the old one. */
const rebuildDir = path.join(config.dataDir, 'store.rebuild');
/** Where the old store waits while a rebuilt one takes its place. */
const oldStoreDir = path.join(config.dataDir, 'store.old');
/** Written into the rebuilt store last, so it comes into place with it; it says the new store stands. */
const swapMarker = path.join(storeDir, 'rebuilt');
const homeDir = path.join(config.dataDir, 'home');

// A rebuild swaps whole folders: store -> store.old, then store.rebuild -> store (the marker inside it
// comes along in the same rename), then store.old and the marker are removed. A kit ended in between
// leaves the folders in one of these states, settled here before the store is opened, always the same
// way:
// - store.old and the marker: the new store was in place. The old one is removed.
// - store.old without the marker: the new store never got in place. Whatever is at store (nothing, or
//   an empty folder) goes, and the old store comes back. No fact is lost; the app rebuilds again.
// - the marker alone: the old store is gone already. The marker goes.
// store.rebuild is always a store half made or never placed, and is removed.
try {
  if (fs.existsSync(oldStoreDir)) {
    if (fs.existsSync(swapMarker)) {
      fs.rmSync(oldStoreDir, { recursive: true, force: true });
    } else {
      fs.rmSync(storeDir, { recursive: true, force: true });
      fs.renameSync(oldStoreDir, storeDir);
    }
  }
  fs.rmSync(swapMarker, { force: true });
  fs.rmSync(rebuildDir, { recursive: true, force: true });
} catch (error) {
  // Opening now would make an empty store beside the facts; the next start tries again.
  log('error', `A rebuild left the store half replaced, and it could not be put right (${className(error)}).`);
  process.exit(1);
}

try {
  fs.mkdirSync(storeDir, { recursive: true });
  fs.mkdirSync(path.join(config.dataDir, 'mem0'), { recursive: true });
  fs.mkdirSync(homeDir, { recursive: true });
} catch (error) {
  refuse(`MEMORY_KIT_DATA_DIR cannot be created (${className(error)}).`);
}
// Mem0 writes $MEM0_DIR/config.json even with telemetry off, and falls back to the home folder.
// The app sets the same values; they are set here too so that no start can miss them. A relative
// path of any library lands in the data folder.
process.env.MEM0_DIR = path.join(config.dataDir, 'mem0');
process.env.HOME = homeDir;
process.env.USERPROFILE = homeDir;
process.chdir(config.dataDir);

/** Longest wait for one embedding request, and how often it is tried again after a failure. */
const EMBED_TIMEOUT_MS = 60000;
const EMBED_RETRIES = 1;
const MAX_TEXT = 8000;
/** Mem0's own bar for the likeness of a search result, used when the caller names none. */
const DEFAULT_MIN_SIMILARITY = 0.1;
/**
 * The most add_turn calls that wait behind the one that runs. Each may hold a slow local chat model
 * for minutes; beyond this the app has long stopped waiting for them, so a new one answers busy.
 */
const MAX_WAITING_TURNS = 20;
// Two Mem0 scopes. Facts from add_turn live under "owner"; mirrored items (add_item) under "library".
// While Mem0 extracts facts from a turn it shows the chat model the stored memories closest to the
// turn, from the turn's scope only. News and imported strategies are other people's text, and a
// prompt whose output becomes a memory must not carry them, so they are kept out of that scope.
const FACTS = 'owner';
const LIBRARY = 'library';
const scopeOf = (kindName) => (kindName === 'fact' ? FACTS : LIBRARY);
const STORED_KINDS = ['memory', 'strategy', 'lesson', 'pattern', 'news'];
const ALL_KINDS = [...STORED_KINDS, 'fact'];
const PROTOCOL_VERSIONS = ['2025-06-18', '2025-03-26', '2024-11-05'];

function readJson(file) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    return null;
  }
}
const kitVersion = readJson(new URL('./package.json', import.meta.url))?.version ?? '0.0.0';

// --- Errors -------------------------------------------------------------------------------------

class KitError extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

function isApiError(error) {
  for (let proto = error; proto; proto = Object.getPrototypeOf(proto)) {
    const name = proto.constructor?.name;
    if (name === 'APIError' || name === 'OpenAIError' || name === 'FetchError') return true;
  }
  return false;
}

/** Turns any exception into a code and a fixed sentence. Mem0's own messages may quote memory text. */
function classify(error) {
  if (error instanceof KitError) return error;
  const name = className(error);
  if (name === 'LLMError') return new KitError('model_server', `The chat model server did not answer or refused (${name}).`);
  if (error?.code === NOT_LOOPBACK || error?.cause?.code === NOT_LOOPBACK) {
    return new KitError('model_server', 'A connection that leaves this computer was refused.');
  }
  if (isApiError(error)) return new KitError('model_server', `The embedding server did not answer or refused (${name}).`);
  if (name === 'SqliteError' || /^SQLITE_/.test(String(error?.code ?? ''))) return new KitError('store', `The database failed (${name}).`);
  if (/dimension mismatch/i.test(String(error?.message ?? ''))) {
    return new KitError('model_server', 'The embedding server returned vectors of another dimension than the store holds.');
  }
  return new KitError('internal', `The call failed inside the kit (${name}).`);
}

// --- Store state ----------------------------------------------------------------------------------

let mem0 = null;
let memory = null;
let dimension = null;
/** What the files on disk were built with: { model, dimension }, or null for an empty new store. */
let store = null;
let matches = true;
let ready = false;
let initPromise = null;
/**
 * Why the last start of the store failed, as an error code: model_server while the embedding server
 * does not answer, store or internal when the database or the native module failed (a Node of another
 * major version, for one). Status shows it, so that the app need not take every failure for a server
 * that is down.
 */
let notReadyCode = null;

function readState() {
  const state = readJson(statePath);
  return state && typeof state.model === 'string' && Number.isInteger(state.dimension) ? { model: state.model, dimension: state.dimension } : null;
}

function writeState(state, file = statePath) {
  const temporary = `${file}.tmp`;
  fs.writeFileSync(temporary, JSON.stringify({ ...state, written_at: new Date().toISOString() }));
  fs.renameSync(temporary, file);
}

/**
 * Removes the old store a swap put aside once the new one stands, then the marker. Throws a store
 * error when the old store cannot be removed; the marker stays then, so the next start finishes it.
 */
function finishSwap() {
  if (!fs.existsSync(swapMarker)) return;
  try {
    fs.rmSync(oldStoreDir, { recursive: true, force: true });
    fs.rmSync(swapMarker, { force: true });
  } catch (error) {
    throw new KitError('store', `The store a rebuild replaced could not be removed (${className(error)}).`);
  }
}

/**
 * Puts the store built in rebuildDir, complete with its state and the marker, in the place of the old
 * one, in two renames of whole folders. The store must be closed. When the second rename fails, the
 * old store is renamed back and a store error is thrown: the store is as it was. When even that fails,
 * the kit ends, so that it never opens an empty store; the next start puts the old one back.
 */
function swapIn() {
  try {
    fs.renameSync(storeDir, oldStoreDir);
  } catch (error) {
    throw new KitError('store', `The old store could not be put aside (${className(error)}).`);
  }
  try {
    fs.renameSync(rebuildDir, storeDir);
  } catch (error) {
    try {
      fs.renameSync(oldStoreDir, storeDir);
    } catch (back) {
      log('error', `The old store could not be put back after a failed rebuild; the kit stops (${className(back)}).`);
      process.exit(1);
    }
    throw new KitError('store', `The rebuilt store could not take the place of the old one (${className(error)}).`);
  }
  try {
    finishSwap();
  } catch {
    // The new store stands. The old one is removed at the next start, or before the next rebuild.
    log('warn', 'The store a rebuild replaced is removed at the next start.');
  }
}

function removeFile(file) {
  try {
    fs.rmSync(file, { force: true });
  } catch (error) {
    throw new KitError('store', `A store file could not be removed (${className(error)}).`);
  }
}

/** The OpenAI client defaults are ten minutes and two retries; a local server gets less. */
function tune(client, timeoutMs, retries) {
  if (client && typeof client === 'object') {
    client.timeout = timeoutMs;
    client.maxRetries = retries;
  }
}

async function probeDimension() {
  const embedder = new mem0.OpenAIEmbedder({ baseURL: config.embedUrl, apiKey: 'local', model: config.embedModel });
  tune(embedder.openai, EMBED_TIMEOUT_MS, EMBED_RETRIES);
  const vector = await embedder.embed('dimension probe');
  if (!Array.isArray(vector) || vector.length < 1 || vector.length > 99999) {
    throw new KitError('model_server', 'The embedding server returned no usable vector.');
  }
  return vector.length;
}

function createMemory(dim, dbPath = vectorsPath) {
  const created = new mem0.Memory({
    version: 'v1.1',
    // Only the openai driver, with the configured address and a dummy key: the default address is
    // api.openai.com and the default key is the user's OPENAI_API_KEY.
    embedder: { provider: 'openai', config: { baseURL: config.embedUrl, apiKey: 'local', model: config.embedModel } },
    vectorStore: { provider: 'memory', config: { collectionName: 'memories', dimension: dim, dbPath } },
    // Without a chat model add_turn is refused before Mem0 is asked; the address stays loopback.
    llm: {
      provider: 'openai',
      config: { baseURL: config.chatUrl ?? config.embedUrl, apiKey: 'local', model: config.chatModel ?? 'no-chat-model', timeout: config.chatTimeoutMs },
    },
    // The history store keeps the raw text of every chat turn.
    disableHistory: true,
  });
  tune(created.embedder?.openai, EMBED_TIMEOUT_MS, EMBED_RETRIES);
  // One try: Mem0 retries nothing itself, and three tries of a slow local model would hold the
  // add_turn queue for three times the timeout.
  tune(created.llm?.openai, config.chatTimeoutMs, 0);
  return created;
}

/** Closes the database handles of one Mem0 instance. Mem0 has no close(); Windows keeps open files. */
function closeHandles(target) {
  if (!target) return;
  for (const handle of [target.vectorStore?.db, target._entityStore?.db]) {
    try {
      if (handle?.open) handle.close();
    } catch {
      // Already closed.
    }
  }
  try {
    target.db?.close?.();
  } catch {
    // The history store is a dummy; nothing to close.
  }
}

function closeMemory() {
  if (!memory) return;
  closeHandles(memory);
  memory = null;
}

function removeFolderQuietly(folder) {
  try {
    fs.rmSync(folder, { recursive: true, force: true });
  } catch {
    // A leftover is removed before the next rebuild.
  }
}

function rowCount() {
  return memory.vectorStore.db.prepare('SELECT count(*) AS n FROM vectors').get().n;
}

async function initialize() {
  await mem0Loaded;
  const state = readState();
  let dim = config.embedDimension ?? (state && state.model === config.embedModel ? state.dimension : null);
  if (dim === null) {
    try {
      dim = await probeDimension();
    } catch (error) {
      const failure = classify(error);
      log('warn', `The embedding server did not give a dimension; the kit tries again at the next call (${className(error)}).`);
      throw failure;
    }
  }
  const created = createMemory(dim);
  await created._ensureInitialized();
  memory = created;
  dimension = dim;
  const count = rowCount();
  if (count === 0) {
    if (state && state.model === config.embedModel && state.dimension === dim) {
      store = state;
    } else {
      store = null;
      removeFile(statePath);
      // The entity store opens on first use; an old one may hold vectors of another dimension.
      if (!memory._entityStore) {
        removeFile(entitiesPath);
        removeFile(`${entitiesPath}-journal`);
      }
    }
    matches = true;
  } else {
    if (state) {
      store = state;
    } else {
      const row = memory.vectorStore.db.prepare('SELECT length(vector) AS bytes FROM vectors LIMIT 1').get();
      store = { model: null, dimension: Math.floor(row.bytes / 4) };
    }
    matches = store.model === config.embedModel && store.dimension === dim;
  }
  ready = true;
  log('info', `Ready with ${count} memories; the store ${matches ? 'matches' : 'does not match'} the embedding model.`);
}

async function ensureReady() {
  if (ready) return;
  if (!initPromise) {
    initPromise = initialize()
      .then(
        () => {
          notReadyCode = null;
        },
        (error) => {
          const failure = classify(error);
          // The probe's failure is logged where it happens; any other is logged here, once per code.
          if (failure.code !== 'model_server' && failure.code !== notReadyCode) log('error', `The store could not be opened (${className(error)}).`);
          notReadyCode = failure.code;
          throw failure;
        },
      )
      .finally(() => {
        initPromise = null;
      });
  }
  await initPromise;
}

function ensureMatches() {
  if (!matches) throw new KitError('not_ready', 'The store was built with another embedding model; rebuild or wipe it before anything else.');
}

/** Called before anything is added: an empty store takes the configured model as its own. */
function claimStore() {
  if (store === null) {
    store = { model: config.embedModel, dimension };
    writeState(store);
  }
}

// --- Concurrency --------------------------------------------------------------------------------

/** Shared calls run together; an exclusive call waits for them and runs alone. First come, first served. */
class Gate {
  constructor() {
    this.shared = 0;
    this.exclusive = false;
    this.waiting = [];
  }

  async run(exclusive, work) {
    await new Promise((resolve) => {
      this.waiting.push({ exclusive, resolve });
      this.pump();
    });
    try {
      return await work();
    } finally {
      if (exclusive) this.exclusive = false;
      else this.shared -= 1;
      this.pump();
    }
  }

  pump() {
    while (this.waiting.length > 0 && !this.exclusive) {
      const next = this.waiting[0];
      if (next.exclusive && this.shared > 0) return;
      this.waiting.shift();
      if (next.exclusive) this.exclusive = true;
      else this.shared += 1;
      next.resolve();
    }
  }
}

const gate = new Gate();
let turnQueue = Promise.resolve();
/** add_turn calls queued behind the one that runs, not yet started. */
let turnsWaiting = 0;

// --- Argument checks ----------------------------------------------------------------------------

function badInput(message) {
  return new KitError('bad_input', message);
}

function text(args, name, { max = MAX_TEXT, optional = false, allowBlank = false } = {}) {
  const value = args[name];
  if (value === undefined || value === null) {
    if (optional) return null;
    throw badInput(`The argument '${name}' is missing.`);
  }
  if (typeof value !== 'string') throw badInput(`The argument '${name}' must be a string.`);
  if (value.length > max) throw badInput(`The argument '${name}' is longer than ${max} characters.`);
  if (!allowBlank && value.trim() === '') throw badInput(`The argument '${name}' is empty.`);
  return value;
}

function integer(args, name, min, max) {
  const value = args[name];
  if (value === undefined || value === null) throw badInput(`The argument '${name}' is missing.`);
  if (!Number.isInteger(value) || value < min || value > max) throw badInput(`The argument '${name}' must be a whole number from ${min} to ${max}.`);
  return value;
}

function fraction(args, name) {
  const value = args[name];
  if (value === undefined || value === null) return null;
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 0 || value > 1) throw badInput(`The argument '${name}' must be a number from 0 to 1.`);
  return value;
}

function bool(args, name, { optional = false } = {}) {
  const value = args[name];
  if (value === undefined || value === null) {
    if (optional) return null;
    throw badInput(`The argument '${name}' is missing.`);
  }
  if (typeof value !== 'boolean') throw badInput(`The argument '${name}' must be true or false.`);
  return value;
}

function kind(args, name, allowed, { optional = false } = {}) {
  const value = args[name];
  if ((value === undefined || value === null) && optional) return null;
  if (typeof value !== 'string' || !allowed.includes(value)) throw badInput(`The argument '${name}' must be one of: ${allowed.join(', ')}.`);
  return value;
}

function ids(args, name) {
  const value = args[name];
  if (!Array.isArray(value)) throw badInput(`The argument '${name}' must be a list of ids.`);
  if (value.length < 1 || value.length > 500) throw badInput(`The argument '${name}' must hold 1 to 500 ids.`);
  for (const id of value) {
    if (typeof id !== 'string' || id.length < 1 || id.length > 128) throw badInput(`Every id in '${name}' must be a string of 1 to 128 characters.`);
  }
  return [...new Set(value)];
}

function kinds(args, name) {
  const value = args[name];
  if (value === undefined || value === null) return null;
  if (!Array.isArray(value) || value.length < 1 || value.length > ALL_KINDS.length) {
    throw badInput(`The argument '${name}' must be a list of 1 to ${ALL_KINDS.length} kinds.`);
  }
  for (const entry of value) {
    if (typeof entry !== 'string' || !ALL_KINDS.includes(entry)) throw badInput(`Every kind in '${name}' must be one of: ${ALL_KINDS.join(', ')}.`);
  }
  return [...new Set(value)];
}

// --- Tools --------------------------------------------------------------------------------------

function metadataOf(item) {
  const metadata = item.metadata ?? {};
  return {
    kind: typeof metadata.kind === 'string' ? metadata.kind : null,
    item_id: typeof metadata.item_id === 'string' ? metadata.item_id : null,
    origin: typeof metadata.origin === 'string' ? metadata.origin : null,
    trusted: metadata.trusted === true,
  };
}

async function allOfKind(kindName) {
  // getAll returns rows in insertion order, without paging: everything of the kind is read and
  // sorted here.
  const result = await memory.getAll({ filters: { user_id: scopeOf(kindName), kind: kindName }, topK: 1_000_000_000 });
  return result.results;
}

const tools = {
  async status() {
    try {
      await ensureReady();
    } catch {
      // Reported below as ready:false.
    }
    return {
      ready,
      version: kitVersion,
      mem0: mem0Version,
      embedder: { model: config.embedModel, dimension },
      chat: config.chatModel ? { model: config.chatModel } : null,
      store: store ? { model: store.model, dimension: store.dimension, matches } : null,
      count: ready ? rowCount() : null,
      // Only while not ready: the code of the failure that keeps the store from opening.
      ...(ready ? {} : { error: notReadyCode ?? 'internal' }),
    };
  },

  async add_item(args) {
    const kindName = kind(args, 'kind', STORED_KINDS);
    const itemId = text(args, 'item_id', { max: 200, optional: true });
    const origin = text(args, 'origin', { max: 100 });
    const trusted = bool(args, 'trusted');
    const body = text(args, 'text');
    await ensureReady();
    ensureMatches();
    claimStore();
    // Every copy stored before under this kind and item id goes first. The app removes the old copy by
    // the ids it noted, but a copy it never noted (stored while the app stopped before it wrote them
    // down, or by a call it gave up on) would otherwise stay beside the new one for good.
    let replaced = 0;
    if (itemId !== null) {
      const old = await memory.getAll({ filters: { user_id: LIBRARY, kind: kindName, item_id: itemId }, topK: 1_000_000 });
      for (const item of old.results) {
        await memory.delete(item.id);
        replaced += 1;
      }
    }
    const result = await memory.add(body, {
      userId: LIBRARY,
      metadata: { kind: kindName, item_id: itemId, origin, trusted },
      infer: false,
    });
    return { ids: result.results.map((entry) => entry.id), replaced };
  },

  add_turn(args) {
    const sessionId = text(args, 'session_id', { max: 200 });
    const user = text(args, 'user');
    const assistant = text(args, 'assistant', { optional: true, allowBlank: true }) ?? '';
    if (!config.chatModel) throw new KitError('no_chat_model', 'No chat model is configured, so facts cannot be extracted.');
    // A queue without end would hold turns the app stopped waiting for long ago; their facts would be
    // stored unchecked. So a turn beyond the limit is skipped, and the app knows it was.
    if (turnsWaiting >= MAX_WAITING_TURNS) throw new KitError('busy', 'Too many chat turns wait for extraction; this one was skipped.');
    turnsWaiting += 1;
    const messages = [{ role: 'user', content: user }];
    if (assistant.trim() !== '') messages.push({ role: 'assistant', content: assistant });
    // One at a time, in the order the calls came; a failed turn does not stop the ones after it.
    const run = () => {
      turnsWaiting -= 1;
      return runTurn();
    };
    const runTurn = () => gate.run(false, async () => {
      await ensureReady();
      ensureMatches();
      claimStore();
      const result = await memory.add(messages, {
        userId: FACTS,
        metadata: { kind: 'fact', origin: 'provider', session_id: sessionId, trusted: false },
        infer: true,
      });
      return { facts: result.results.map((entry) => ({ id: entry.id, text: entry.memory })) };
    });
    const queued = turnQueue.then(run, run);
    turnQueue = queued.catch(() => {});
    return queued;
  },

  async trust(args) {
    const list = ids(args, 'ids');
    await ensureReady();
    ensureMatches();
    let trusted = 0;
    for (const id of list) {
      const item = await memory.get(id);
      if (!item || item.metadata?.kind !== 'fact') continue;
      // A metadata update re-embeds the unchanged text: Mem0 has no update without a vector.
      if (item.metadata.trusted !== true) await memory.update(id, { metadata: { trusted: true } });
      trusted += 1;
    }
    return { trusted };
  },

  async search(args) {
    const query = text(args, 'query');
    const limit = integer(args, 'limit', 1, 50);
    const kindList = kinds(args, 'kinds');
    const trustedOnly = bool(args, 'trusted_only', { optional: true }) === true;
    // The lowest likeness in meaning (cosine) of a result, before keyword and entity boosts; Mem0's
    // default of 0.1 lets nearly anything through. The app asks for its own bar when it recalls for a
    // message, so that small talk recalls nothing.
    const minSimilarity = fraction(args, 'min_similarity') ?? DEFAULT_MIN_SIMILARITY;
    await ensureReady();
    ensureMatches();
    // One search per scope. The filters are applied by the vector store before ranking, so asking a
    // scope for `limit` returns `limit` results whenever that many match.
    const libraryKinds = kindList ? kindList.filter((entry) => entry !== 'fact') : null;
    const searches = [];
    if (!kindList || kindList.includes('fact')) searches.push({ user_id: FACTS });
    if (!libraryKinds || libraryKinds.length > 0) {
      const filters = { user_id: LIBRARY };
      if (libraryKinds) filters.kind = libraryKinds.length === 1 ? libraryKinds[0] : { in: libraryKinds };
      searches.push(filters);
    }
    const lists = [];
    for (const filters of searches) {
      if (trustedOnly) filters.trusted = true;
      lists.push((await memory.search(query, { topK: limit, filters, threshold: minSimilarity })).results);
    }
    // Scores of two searches are not comparable (Mem0 halves them when a keyword matches), so the
    // lists are merged by rank: first places first. Within one place the higher score goes first;
    // that order is the only use of a score across the scopes.
    const merged = [];
    for (let rank = 0; merged.length < limit; rank++) {
      const place = lists.map((list) => list[rank]).filter(Boolean).sort((a, b) => b.score - a.score);
      if (place.length === 0) break;
      merged.push(...place);
    }
    return {
      results: merged.slice(0, limit).map((item) => ({
        id: item.id,
        text: item.memory,
        score: item.score,
        ...metadataOf(item),
      })),
    };
  },

  async list(args) {
    const kindName = kind(args, 'kind', ALL_KINDS);
    const limit = integer(args, 'limit', 1, 500);
    await ensureReady();
    const items = (await allOfKind(kindName))
      .sort((a, b) => String(b.createdAt ?? '').localeCompare(String(a.createdAt ?? '')) || String(a.id).localeCompare(String(b.id)))
      .slice(0, limit);
    return {
      items: items.map((item) => ({
        id: item.id,
        text: item.memory,
        ...metadataOf(item),
        created_at: item.createdAt ?? null,
        updated_at: item.updatedAt ?? item.createdAt ?? null,
      })),
    };
  },

  async ids(args) {
    const kindName = kind(args, 'kind', ALL_KINDS);
    await ensureReady();
    // Every item of the kind, without text: the app compares the ids with what it noted, and sweeps
    // the facts its check never trusted. Reads the rows only, no embedding, so it works on a store
    // that does not match the model too.
    const items = await allOfKind(kindName);
    return {
      items: items.map((item) => {
        const metadata = metadataOf(item);
        return { id: item.id, item_id: metadata.item_id, trusted: metadata.trusted, created_at: item.createdAt ?? null };
      }),
    };
  },

  async update(args) {
    const id = text(args, 'id', { max: 128 });
    const body = text(args, 'text');
    await ensureReady();
    ensureMatches();
    if (!(await memory.get(id))) return { updated: false };
    await memory.update(id, body);
    return { updated: true };
  },

  async delete(args) {
    const list = ids(args, 'ids');
    await ensureReady();
    let deleted = 0;
    for (const id of list) {
      if (!(await memory.get(id))) continue;
      await memory.delete(id);
      deleted += 1;
    }
    return { deleted };
  },

  async wipe(args) {
    const kindName = kind(args, 'kind', ALL_KINDS, { optional: true });
    await ensureReady();
    if (kindName) {
      let deleted = 0;
      for (const item of await allOfKind(kindName)) {
        await memory.delete(item.id);
        deleted += 1;
      }
      return { deleted };
    }
    // Everything: the files are removed and the store is made new for the configured model.
    // Mem0 has no close(); its database handles are closed here so Windows lets the files go.
    const deleted = rowCount();
    // An old store a rebuild could not remove holds facts too.
    finishSwap();
    ready = false;
    closeMemory();
    for (const file of [vectorsPath, entitiesPath, statePath]) {
      removeFile(file);
      removeFile(`${file}-journal`);
    }
    // The dimension in use belongs to the configured model (from the environment, the state file of
    // that model, or a probe), so the new store is built with it without asking the server again.
    store = null;
    matches = true;
    writeState({ model: config.embedModel, dimension });
    await ensureReady();
    claimStore();
    return { deleted };
  },

  /**
   * Makes the store new for the configured embedding model and keeps the facts: they are read from the
   * store as it is on disk (no embedding), and added back word for word with their metadata. Mirrored
   * items are not carried over; the app copies them again. The new store is built beside the old one,
   * with its state and the marker, and takes its place only once it is complete (swapIn), so a failure
   * or a kit ended at any moment leaves either the old store or the new one, never an empty one.
   */
  async rebuild() {
    await ensureReady();
    // The old store of a rebuild before, which could not be removed then: it must go before
    // store.old is used again.
    finishSwap();
    let facts;
    try {
      facts = (await allOfKind('fact'))
        .filter((item) => typeof item.memory === 'string' && item.memory.trim() !== '')
        .sort((a, b) => String(a.createdAt ?? '').localeCompare(String(b.createdAt ?? '')));
    } catch (error) {
      throw new KitError('store', `The facts could not be read from the store (${className(error)}).`);
    }
    removeFolderQuietly(rebuildDir);
    let fresh = null;
    try {
      fs.mkdirSync(rebuildDir, { recursive: true });
      fresh = createMemory(dimension, path.join(rebuildDir, 'vectors.db'));
      await fresh._ensureInitialized();
      for (const fact of facts) {
        await fresh.add(fact.memory, { userId: FACTS, metadata: { ...fact.metadata, kind: 'fact' }, infer: false });
      }
      closeHandles(fresh);
      fresh = null;
      writeState({ model: config.embedModel, dimension }, path.join(rebuildDir, 'state.json'));
      // Last: a store with the marker is complete.
      fs.writeFileSync(path.join(rebuildDir, path.basename(swapMarker)), '');
    } catch (error) {
      closeHandles(fresh);
      removeFolderQuietly(rebuildDir);
      throw error;
    }
    ready = false;
    closeMemory();
    try {
      swapIn();
    } catch (error) {
      removeFolderQuietly(rebuildDir);
      // The old store, as it was, is opened again.
      await ensureReady().catch(() => {});
      throw error;
    }
    await ensureReady();
    claimStore();
    log('info', `The store was rebuilt for the embedding model with ${facts.length} facts.`);
    return { kept: facts.length };
  },
};

const toolList = [
  {
    name: 'status',
    description: 'Whether the kit is ready, its versions, the embedding and chat models, what the store was built with, and how many memories it holds.',
    inputSchema: { type: 'object', properties: {}, additionalProperties: false },
    annotations: { readOnlyHint: true },
  },
  {
    name: 'add_item',
    description: 'Stores one text word for word, with its kind, item id, origin and trust.',
    inputSchema: {
      type: 'object',
      properties: {
        kind: { type: 'string', enum: STORED_KINDS },
        item_id: { type: ['string', 'null'], maxLength: 200 },
        origin: { type: 'string', maxLength: 100 },
        trusted: { type: 'boolean' },
        text: { type: 'string', maxLength: MAX_TEXT },
      },
      required: ['kind', 'origin', 'trusted', 'text'],
    },
    annotations: { readOnlyHint: false },
  },
  {
    name: 'add_turn',
    description: 'Extracts facts from one chat turn with the chat model and stores them as untrusted facts. Runs one at a time.',
    inputSchema: {
      type: 'object',
      properties: {
        session_id: { type: 'string', maxLength: 200 },
        user: { type: 'string', maxLength: MAX_TEXT },
        assistant: { type: 'string', maxLength: MAX_TEXT },
      },
      required: ['session_id', 'user'],
    },
    annotations: { readOnlyHint: false },
  },
  {
    name: 'trust',
    description: 'Marks facts as trusted.',
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'string' }, minItems: 1, maxItems: 500 } }, required: ['ids'] },
    annotations: { readOnlyHint: false },
  },
  {
    name: 'search',
    description: 'The memories closest to a query, best first.',
    inputSchema: {
      type: 'object',
      properties: {
        query: { type: 'string', maxLength: MAX_TEXT },
        limit: { type: 'integer', minimum: 1, maximum: 50 },
        kinds: { type: 'array', items: { type: 'string', enum: ALL_KINDS } },
        trusted_only: { type: 'boolean' },
        min_similarity: { type: 'number', minimum: 0, maximum: 1 },
      },
      required: ['query', 'limit'],
    },
    annotations: { readOnlyHint: true },
  },
  {
    name: 'list',
    description: 'The memories of one kind, newest first.',
    inputSchema: {
      type: 'object',
      properties: { kind: { type: 'string', enum: ALL_KINDS }, limit: { type: 'integer', minimum: 1, maximum: 500 } },
      required: ['kind', 'limit'],
    },
    annotations: { readOnlyHint: true },
  },
  {
    name: 'ids',
    description: 'Every memory of one kind without its text: id, item id, trust and when it was stored.',
    inputSchema: { type: 'object', properties: { kind: { type: 'string', enum: ALL_KINDS } }, required: ['kind'] },
    annotations: { readOnlyHint: true },
  },
  {
    name: 'update',
    description: 'Replaces the text of one memory.',
    inputSchema: { type: 'object', properties: { id: { type: 'string' }, text: { type: 'string', maxLength: MAX_TEXT } }, required: ['id', 'text'] },
    annotations: { readOnlyHint: false },
  },
  {
    name: 'delete',
    description: 'Deletes memories by id.',
    inputSchema: { type: 'object', properties: { ids: { type: 'array', items: { type: 'string' }, minItems: 1, maxItems: 500 } }, required: ['ids'] },
    annotations: { readOnlyHint: false },
  },
  {
    name: 'wipe',
    description: 'Deletes every memory of a kind, or without a kind everything, and then makes the store new for the configured embedding model.',
    inputSchema: { type: 'object', properties: { kind: { type: 'string', enum: ALL_KINDS } } },
    annotations: { readOnlyHint: false },
  },
  {
    name: 'rebuild',
    description: 'Makes the store new for the configured embedding model and adds the facts back word for word; mirrored items are not kept.',
    inputSchema: { type: 'object', properties: {}, additionalProperties: false },
    annotations: { readOnlyHint: false },
  },
];

async function runTool(name, args) {
  switch (name) {
    case 'add_turn':
      return tools.add_turn(args); // queues itself
    case 'wipe':
      // Checked before the gate so that a bad argument does not wait for every call under way.
      kind(args, 'kind', ALL_KINDS, { optional: true });
      return gate.run(args.kind == null, () => tools.wipe(args));
    case 'rebuild':
      return gate.run(true, () => tools.rebuild(args));
    default:
      return gate.run(false, () => tools[name](args));
  }
}

// --- Protocol -----------------------------------------------------------------------------------

function toolResult(id, payload, isError) {
  send({ jsonrpc: '2.0', id, result: { content: [{ type: 'text', text: JSON.stringify(payload) }], isError } });
}

async function callTool(id, params) {
  try {
    if (params === null || typeof params !== 'object' || Array.isArray(params)) throw badInput('The call has no parameters.');
    const name = params.name;
    if (typeof name !== 'string' || !Object.hasOwn(tools, name)) throw badInput('There is no tool of that name.');
    const args = params.arguments ?? {};
    if (args === null || typeof args !== 'object' || Array.isArray(args)) throw badInput('The arguments must be an object.');
    if (stopping) throw new KitError('not_ready', 'The kit is stopping.');
    const result = await runTool(name, args);
    toolResult(id, result, false);
  } catch (error) {
    const failure = classify(error);
    if (failure.code !== 'bad_input') log('warn', `A call of '${typeof params?.name === 'string' && Object.hasOwn(tools, params.name) ? params.name : 'unknown'}' failed: ${failure.code} (${className(error)}).`);
    toolResult(id, { error: failure.code, message: failure.message }, true);
  }
}

function handleMessage(line) {
  let message;
  try {
    message = JSON.parse(line);
  } catch {
    send({ jsonrpc: '2.0', id: null, error: { code: -32700, message: 'Parse error' } });
    return;
  }
  if (message === null || typeof message !== 'object' || Array.isArray(message)) {
    send({ jsonrpc: '2.0', id: null, error: { code: -32600, message: 'Invalid request' } });
    return;
  }
  const { id, method } = message;
  const hasId = typeof id === 'number' || typeof id === 'string';
  if (typeof method !== 'string') {
    // A reply to a request of the kit (it sends none), or garbage.
    if (hasId && !('result' in message) && !('error' in message)) send({ jsonrpc: '2.0', id, error: { code: -32600, message: 'Invalid request' } });
    return;
  }
  if (!hasId) return; // a notification: notifications/initialized, notifications/cancelled
  const params = message.params;
  switch (method) {
    case 'initialize': {
      const asked = params?.protocolVersion;
      send({
        jsonrpc: '2.0',
        id,
        result: {
          protocolVersion: PROTOCOL_VERSIONS.includes(asked) ? asked : PROTOCOL_VERSIONS[0],
          capabilities: { tools: { listChanged: false } },
          serverInfo: { name: 'memory-kit', version: kitVersion },
        },
      });
      return;
    }
    case 'ping':
      send({ jsonrpc: '2.0', id, result: {} });
      return;
    case 'tools/list':
      send({ jsonrpc: '2.0', id, result: { tools: toolList } });
      return;
    case 'tools/call': {
      const pending = callTool(id, params);
      inFlight.add(pending);
      pending.finally(() => inFlight.delete(pending));
      return;
    }
    default:
      send({ jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } });
  }
}

// --- Start and stop -----------------------------------------------------------------------------

const inFlight = new Set();
let stopping = false;
let mem0Version = null;

async function stop() {
  if (stopping) return;
  stopping = true;
  // Calls under way get a few seconds; the app is gone, so their answers go nowhere anyway.
  await Promise.race([Promise.allSettled([...inFlight]), new Promise((resolve) => setTimeout(resolve, 5000))]);
  closeMemory();
  const exit = () => process.exit(0);
  setTimeout(exit, 1000);
  rawStdoutWrite('', exit);
}

process.on('uncaughtException', (error) => {
  log('error', `Unexpected failure; stopping (${className(error)}).`);
  closeMemory();
  process.exit(1);
});
process.on('unhandledRejection', (error) => {
  log('warn', `A background task failed (${className(error)}).`);
});

const MAX_LINE = 1024 * 1024;
let buffered = '';
let discarding = false;
process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  buffered += chunk;
  let newline;
  while ((newline = buffered.indexOf('\n')) >= 0) {
    let line = buffered.slice(0, newline);
    buffered = buffered.slice(newline + 1);
    if (discarding || line.length > MAX_LINE) {
      discarding = false;
      send({ jsonrpc: '2.0', id: null, error: { code: -32600, message: 'Message too long' } });
      continue;
    }
    if (line.endsWith('\r')) line = line.slice(0, -1);
    if (line.charCodeAt(0) === 0xfeff) line = line.slice(1);
    if (line.trim() === '') continue;
    handleMessage(line);
  }
  if (buffered.length > MAX_LINE) {
    buffered = '';
    discarding = true;
  }
});
process.stdin.on('end', stop);
process.stdin.on('error', stop);

// Mem0 is loaded while the handshake is already answered; tool calls wait for it.
const mem0Loaded = import('mem0ai/oss').then((module) => {
  // Mem0's SQLite store (MemoryVectorStore, for the vectors and for the entities) opens its database
  // in the constructor and then calls init(). secure_delete is turned on there, for every handle: the
  // pages of a deleted memory are overwritten with zeros, so its text does not stay in free pages of
  // the file and go into later backups. The pragma is read back; a store that would keep the text is
  // not opened.
  const storeClass = module.MemoryVectorStore;
  const init = storeClass?.prototype?.init;
  if (typeof init !== 'function') throw new Error('Mem0 has no MemoryVectorStore.init.');
  storeClass.prototype.init = function initWithSecureDelete(...args) {
    this.db.pragma('secure_delete = ON');
    if (this.db.pragma('secure_delete', { simple: true }) !== 1) {
      throw new KitError('store', 'The database cannot overwrite deleted memories.');
    }
    return init.apply(this, args);
  };
  mem0 = module;
  mem0Version = readJson(path.join(path.dirname(fileURLToPath(import.meta.url)), 'node_modules', 'mem0ai', 'package.json'))?.version ?? null;
});
mem0Loaded.then(
  () => ensureReady().catch(() => {}),
  (error) => {
    log('error', `Mem0 could not be loaded (${className(error)}).`);
    process.exit(1);
  },
);
