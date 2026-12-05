// Preloaded into the kit by a test (node --import). Waits until server.mjs has put its loopback
// guard in place, then tries to reach addresses off this computer from inside the process, the way a
// library would, and writes what happened to GUARD_PROBE_OUT. Writes nothing to stdout or stderr.
import fs from 'node:fs';
import net from 'node:net';
import tls from 'node:tls';
import dns from 'node:dns';
import http from 'node:http';

const original = net.Socket.prototype.connect;
const out = process.env.GUARD_PROBE_OUT;
const loopbackPort = Number(process.env.GUARD_PROBE_LOOPBACK_PORT);

function codeOf(error) {
  return error?.code ?? error?.cause?.code ?? error?.name ?? 'unknown';
}

async function attempt(fn) {
  try {
    await fn();
    return 'allowed';
  } catch (error) {
    return codeOf(error);
  }
}

function connectOnce(options) {
  return new Promise((resolve, reject) => {
    const socket = net.connect(options);
    socket.once('connect', () => {
      socket.destroy();
      resolve();
    });
    socket.once('error', reject);
  });
}

async function probe() {
  const result = {
    netConnect: await attempt(() => connectOnce({ host: '192.0.2.1', port: 80 })),
    netConnectName: await attempt(() => connectOnce({ host: 'example.invalid', port: 80 })),
    fetch: await attempt(() => fetch('http://192.0.2.1/')),
    httpGet: await attempt(() => new Promise((resolve, reject) => {
      const request = http.get('http://example.invalid/', resolve);
      request.once('error', reject);
    })),
    dnsLookup: await attempt(() => new Promise((resolve, reject) => {
      dns.lookup('example.invalid', (error) => (error ? reject(error) : resolve()));
    })),
    dnsPromises: await attempt(() => dns.promises.lookup('example.invalid')),
    // A UNC path names a pipe of another computer.
    uncPipe: await attempt(() => connectOnce({ path: '\\\\example.invalid\\pipe\\probe' })),
    uncPipeSlashes: await attempt(() => connectOnce('//example.invalid/pipe/probe')),
    // A local pipe's prefix that climbs out of the pipe namespace into a share of another computer.
    pipeDotDot: await attempt(() => connectOnce({ path: '\\\\.\\pipe\\..\\UNC\\example.invalid\\share\\pipe\\probe' })),
    pipeDotDotSlashes: await attempt(() => connectOnce('//?/pipe/../UNC/example.invalid/share/pipe/probe')),
    tlsUncPipe: await attempt(() => new Promise((resolve, reject) => {
      const socket = tls.connect({ path: '\\\\example.invalid\\pipe\\probe' });
      socket.once('secureConnect', resolve);
      socket.once('error', reject);
    })),
    localPipe: await attempt(() => connectLocalPipe()),
    loopback: await attempt(() => connectOnce({ host: '127.0.0.1', port: loopbackPort })),
  };
  fs.writeFileSync(out, JSON.stringify(result));
}

/** A pipe of this computer, served here: the guard lets it through. */
async function connectLocalPipe() {
  const name = `\\\\.\\pipe\\memory-kit-probe-${process.pid}`;
  const server = net.createServer((socket) => socket.end());
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(name, resolve);
  });
  try {
    await connectOnce({ path: name });
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
}

const timer = setInterval(() => {
  if (net.Socket.prototype.connect !== original) {
    clearInterval(timer);
    probe().catch((error) => fs.writeFileSync(out, JSON.stringify({ failed: codeOf(error) })));
  }
}, 20);
