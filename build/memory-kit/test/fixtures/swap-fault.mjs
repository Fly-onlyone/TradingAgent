// Preloaded into the kit by a test (node --import). Breaks the swap of a rebuilt store at one moment,
// chosen by SWAP_FAULT, the way a full disk, a file another program holds, or a kit ended by force
// would. Writes nothing to stdout or stderr.
// - fail-place: the rename that puts the new store in place throws, once.
// - exit-before-place: the kit ends right before that rename (the old store is already aside).
// - exit-after-place: the kit ends right after the new store is in place, before the old one is removed.
import fs from 'node:fs';
import path from 'node:path';

const fault = process.env.SWAP_FAULT;
const originalRename = fs.renameSync;
const originalRm = fs.rmSync;
let failed = false;

fs.renameSync = function renameSync(from, to) {
  if (path.basename(String(from)) === 'store.rebuild') {
    if (fault === 'fail-place' && !failed) {
      failed = true;
      const error = new Error('Injected by the test.');
      error.code = 'EPERM';
      throw error;
    }
    if (fault === 'exit-before-place') process.exit(9);
  }
  return originalRename.call(this, from, to);
};

fs.rmSync = function rmSync(target, options) {
  if (fault === 'exit-after-place' && path.basename(String(target)) === 'store.old') process.exit(9);
  return originalRm.call(this, target, options);
};
