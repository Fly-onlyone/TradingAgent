// Runs the fake OpenAI-compatible server (fake-openai.mjs) as a program, for tests written in another
// language: the app's live tests start it as a child process. It listens on a free port of 127.0.0.1,
// writes one line {"url":"http://127.0.0.1:<port>/v1","port":<port>} to stdout, and stops when stdin
// closes.
import { startFakeOpenAI } from './fake-openai.mjs';

const fake = await startFakeOpenAI();
process.stdout.write(`${JSON.stringify({ url: fake.url, port: fake.port })}\n`);

let stopping = false;
function stop() {
  if (stopping) return;
  stopping = true;
  fake.close().then(() => process.exit(0));
  setTimeout(() => process.exit(0), 2000).unref();
}

process.stdin.on('end', stop);
process.stdin.on('error', stop);
process.stdin.resume();
