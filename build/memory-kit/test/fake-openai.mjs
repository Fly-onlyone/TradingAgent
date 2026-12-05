// A stand-in for a local OpenAI-compatible server (llama.cpp, Ollama, LM Studio) on 127.0.0.1.
//
//   POST /v1/embeddings        a deterministic vector per text: hashed words (weight 1) and
//                              character trigrams (weight 0.5) folded into DIM buckets, normalised.
//                              Equal texts give equal vectors; texts sharing words are near.
//                              DIM is the number at the end of the model name ("fake-embed-64").
//   POST /v1/chat/completions  a canned reply chosen by the model name, "fake-<mode>[-<ms>]":
//                                ok       one fact per "user:" line of the new messages
//                                both     like ok, plus one fact per "assistant:" line, word for
//                                         word: what a model that misattributes would extract
//                                same     always the same single fact
//                                garbage  text that is not JSON
//                                500      HTTP 500
//                                slow     like ok, after <ms> milliseconds (default 5000)
//                              <ms> after ok or same delays the answer too.
//   GET  /v1/models            a model list.
import http from 'node:http';
import crypto from 'node:crypto';

export const SAME_FACT = 'User trades BTC on weekends';

function bucket(feature, dim) {
  const hash = crypto.createHash('md5').update(feature).digest();
  return { index: hash.readUInt32LE(0) % dim, sign: hash[4] & 1 ? 1 : -1 };
}

export function embed(text, dim) {
  const vector = new Float64Array(dim);
  const lower = String(text).toLowerCase();
  for (const word of lower.split(/[^a-z0-9]+/).filter(Boolean)) {
    const b = bucket(`w:${word}`, dim);
    vector[b.index] += b.sign;
  }
  for (let i = 0; i + 3 <= lower.length; i++) {
    const b = bucket(`t:${lower.slice(i, i + 3)}`, dim);
    vector[b.index] += 0.5 * b.sign;
  }
  let norm = 0;
  for (const x of vector) norm += x * x;
  norm = Math.sqrt(norm) || 1;
  return Array.from(vector, (x) => x / norm);
}

function extract(userPrompt, withAssistant = false) {
  const section = /## New Messages\n([\s\S]*?)\n\n## /.exec(userPrompt || '');
  const lines = section ? section[1].split('\n') : [];
  const facts = [];
  for (const line of lines) {
    if (line.startsWith('user: ')) facts.push({ text: `User said: ${line.slice(6)}`, attributed_to: 'user' });
    else if (withAssistant && line.startsWith('assistant: ')) facts.push({ text: line.slice(11), attributed_to: 'assistant' });
  }
  return facts.map((fact, i) => ({ id: String(i), ...fact }));
}

function completion(model, content) {
  return {
    id: 'chatcmpl-fake',
    object: 'chat.completion',
    created: Math.floor(Date.now() / 1000),
    model,
    choices: [{ index: 0, finish_reason: 'stop', message: { role: 'assistant', content } }],
    usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
  };
}

/**
 * Starts the server. `port` 0 (the default) picks a free one.
 * `stats` counts requests, records chat request bodies, and the most chat requests at once.
 */
export function startFakeOpenAI({ port = 0 } = {}) {
  const stats = { embed: 0, embedTexts: [], chat: 0, chatBodies: [], chatActive: 0, chatMaxActive: 0 };
  const sockets = new Set();
  const server = http.createServer((req, res) => {
    let raw = '';
    req.setEncoding('utf8');
    req.on('data', (chunk) => { raw += chunk; });
    req.on('end', () => {
      let body = {};
      try {
        body = raw ? JSON.parse(raw) : {};
      } catch {
        // keep {}
      }
      const reply = (status, object) => {
        const text = JSON.stringify(object);
        res.writeHead(status, { 'content-type': 'application/json', 'content-length': Buffer.byteLength(text) });
        res.end(text);
      };
      if (req.method === 'GET' && req.url === '/v1/models') {
        return reply(200, { object: 'list', data: [{ id: 'fake-ok', object: 'model' }, { id: 'fake-embed-64', object: 'model' }] });
      }
      if (req.method === 'POST' && req.url === '/v1/embeddings') {
        const inputs = Array.isArray(body.input) ? body.input : [body.input];
        const match = /(\d+)$/.exec(body.model || '');
        const dim = match ? Number(match[1]) : 64;
        stats.embed += 1;
        stats.embedTexts.push(...inputs.map(String));
        return reply(200, {
          object: 'list',
          model: body.model,
          data: inputs.map((text, index) => ({ object: 'embedding', index, embedding: embed(text, dim) })),
          usage: { prompt_tokens: 1, total_tokens: 1 },
        });
      }
      if (req.method === 'POST' && req.url === '/v1/chat/completions') {
        stats.chat += 1;
        stats.chatBodies.push(body);
        stats.chatActive += 1;
        stats.chatMaxActive = Math.max(stats.chatMaxActive, stats.chatActive);
        const [, mode = 'ok', ms] = /^fake-([a-z0-9]+?)(?:-(\d+))?$/.exec(body.model || '') || [];
        const user = (body.messages || []).find((m) => m.role === 'user');
        const finish = (status, object) => {
          stats.chatActive -= 1;
          reply(status, object);
        };
        const later = (fn, delay) => (delay > 0 ? setTimeout(fn, delay) : fn());
        if (mode === '500') return finish(500, { error: { message: 'fake failure' } });
        if (mode === 'garbage') return finish(200, completion(body.model, 'Sorry, I cannot help with that.'));
        if (mode === 'same') {
          return later(() => finish(200, completion(body.model, JSON.stringify({ memory: [{ id: '0', text: SAME_FACT, attributed_to: 'user' }] }))), Number(ms || 0));
        }
        const content = JSON.stringify({ memory: extract(user && user.content, mode === 'both') });
        const delay = mode === 'slow' ? Number(ms || 5000) : Number(ms || 0);
        return later(() => {
          if (!res.destroyed) finish(200, completion(body.model, content));
          else stats.chatActive -= 1;
        }, delay);
      }
      return reply(404, { error: { message: 'not found' } });
    });
  });
  server.on('connection', (socket) => {
    sockets.add(socket);
    socket.on('close', () => sockets.delete(socket));
  });
  return new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(port, '127.0.0.1', () => {
      const actual = server.address().port;
      resolve({
        port: actual,
        url: `http://127.0.0.1:${actual}/v1`,
        stats,
        close: () => new Promise((done) => {
          for (const socket of sockets) socket.destroy();
          server.close(() => done());
        }),
      });
    });
  });
}
