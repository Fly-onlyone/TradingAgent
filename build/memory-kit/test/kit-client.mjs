// Starts server.mjs as a child process and speaks its protocol, as the app's McpClient does: one
// JSON-RPC message per line on stdin (CRLF line ends, as .NET writes them), one per line on stdout.
// MEMORY_KIT_SERVER points the tests at another copy of server.mjs (a bundle).
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const SERVER = process.env.MEMORY_KIT_SERVER
  ? path.resolve(process.env.MEMORY_KIT_SERVER)
  : path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'server.mjs');

export function tempDir(prefix = 'memory-kit-test-') {
  return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

/** The variables a child needs on Windows, and nothing of the caller's keys. */
function baseEnv() {
  const env = {};
  for (const name of ['SystemRoot', 'SYSTEMROOT', 'windir', 'PATH', 'Path', 'TEMP', 'TMP', 'COMSPEC', 'PATHEXT']) {
    if (process.env[name]) env[name] = process.env[name];
  }
  return env;
}

export function startKit({ env = {}, nodeArgs = [], server = SERVER, node = process.execPath } = {}) {
  const child = spawn(node, [...nodeArgs, server], { env: { ...baseEnv(), ...env }, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
  const stdoutLines = [];
  const stderrLines = [];
  const pending = new Map();
  let nextId = 0;
  let outBuffer = '';
  let errBuffer = '';
  child.stdout.setEncoding('utf8');
  child.stderr.setEncoding('utf8');
  child.stdout.on('data', (chunk) => {
    outBuffer += chunk;
    let newline;
    while ((newline = outBuffer.indexOf('\n')) >= 0) {
      const line = outBuffer.slice(0, newline);
      outBuffer = outBuffer.slice(newline + 1);
      stdoutLines.push(line);
      let message;
      try {
        message = JSON.parse(line);
      } catch {
        continue;
      }
      const waiter = pending.get(message.id);
      if (waiter) {
        pending.delete(message.id);
        waiter(message);
      } else if (message.id === null) {
        const nullWaiter = pending.get(null);
        if (nullWaiter) {
          pending.delete(null);
          nullWaiter(message);
        }
      }
    }
  });
  child.stderr.on('data', (chunk) => {
    errBuffer += chunk;
    let newline;
    while ((newline = errBuffer.indexOf('\n')) >= 0) {
      stderrLines.push(errBuffer.slice(0, newline).replace(/\r$/, ''));
      errBuffer = errBuffer.slice(newline + 1);
    }
  });
  child.stdin.on('error', () => {});
  const exited = new Promise((resolve) => {
    child.on('exit', (code, signal) => {
      if (errBuffer) stderrLines.push(errBuffer);
      for (const waiter of pending.values()) waiter({ error: { code: 'exited' } });
      pending.clear();
      resolve({ code, signal });
    });
  });

  const kit = {
    child,
    stdoutLines,
    stderrLines,
    exited,
    writeLine(line) {
      child.stdin.write(`${line}\r\n`);
    },
    /** Sends a raw line and waits for the reply with id null (a parse error). */
    rawExpectingNullId(line) {
      const reply = new Promise((resolve) => pending.set(null, resolve));
      kit.writeLine(line);
      return reply;
    },
    request(method, params) {
      const id = ++nextId;
      const reply = new Promise((resolve) => pending.set(id, resolve));
      kit.writeLine(JSON.stringify({ jsonrpc: '2.0', id, method, params }));
      return reply;
    },
    notify(method, params) {
      kit.writeLine(JSON.stringify({ jsonrpc: '2.0', method, ...(params ? { params } : {}) }));
    },
    async handshake() {
      const reply = await kit.request('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'test', version: '1' } });
      kit.notify('notifications/initialized');
      return reply;
    },
    /** Calls a tool; returns { isError, body } with the JSON of the text block parsed. */
    async call(name, args) {
      const reply = await kit.request('tools/call', args === undefined ? { name } : { name, arguments: args });
      if (!reply.result) throw new Error(`No result for ${name}: ${JSON.stringify(reply.error)}`);
      return { isError: reply.result.isError === true, body: JSON.parse(reply.result.content[0].text) };
    },
    /** Calls a tool that must succeed and returns its result object. */
    async ok(name, args) {
      const { isError, body } = await kit.call(name, args);
      if (isError) throw new Error(`${name} failed: ${JSON.stringify(body)}`);
      return body;
    },
    /** Closes stdin and waits for the exit. */
    async close() {
      child.stdin.end();
      return exited;
    },
    kill() {
      if (child.exitCode === null) child.kill();
    },
  };
  return kit;
}

export function kitEnv(dataDir, fake, extra = {}) {
  return {
    MEMORY_KIT_DATA_DIR: dataDir,
    MEMORY_KIT_EMBED_URL: fake.url,
    MEMORY_KIT_EMBED_MODEL: 'fake-embed-64',
    ...extra,
  };
}

/** Every file under a folder, with its bytes. */
export function filesUnder(dir) {
  const out = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...filesUnder(full));
    else out.push({ file: full, bytes: fs.readFileSync(full) });
  }
  return out;
}
