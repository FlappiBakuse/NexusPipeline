'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');

test('countdown wakes less often, accelerates near a deadline and cancels immediately when hidden', async () => {
  const ts = require(process.env.NEXUS_FRONTEND_TYPESCRIPT);
  const fs = require('node:fs');
  const path = require('node:path');
  const filename = path.resolve(__dirname, '../../apps/web/src/pages/account-summary.ts');
  const compiled = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 }
  }).outputText;
  const module = { exports: {} };
  new Function('require', 'module', 'exports', compiled)(() => ({}), module, module.exports);
  const { accountCountdown } = module.exports;
  let visible = true;
  let interval = 10_000;
  let queued, ticks = 0;
  const countdown = accountCountdown(() => visible, () => { ticks++; return interval; },
    (callback, delay) => { queued = { callback, delay }; return queued; }, () => { queued = undefined; });
  countdown.update();
  assert.equal(queued.delay, 10_000);
  interval = 1000;
  queued.callback();
  assert.equal(queued.delay, 1000);
  const late = queued.callback;
  visible = false;
  countdown.update();
  assert.equal(queued, undefined);
  late();
  assert.equal(ticks, 2);
  visible = true;
  countdown.update();
  assert.equal(ticks, 3);
  countdown.stop();
  assert.equal(queued, undefined);
});
