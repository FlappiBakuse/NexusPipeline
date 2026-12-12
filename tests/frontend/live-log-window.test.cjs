'use strict';
const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');

test('live search follows partial lines, duplicate lines, query changes and both tail limits', () => {
  const ts = require(process.env.NEXUS_FRONTEND_TYPESCRIPT);
  const filename = path.join(process.env.NEXUS_FRONTEND_SOURCE, 'live-log-tail.ts');
  const compiled = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 }
  }).outputText;
  const api = {};
  new Function('exports', compiled)(api);
  const tail = new api.LiveLogTail();
  const search = new api.LiveLogSearch();
  for (const chunk of ['hit\nH', 'IT\nHIT\nmiss', '\nother'.repeat(499), '\nhit', '中'.repeat(262144), '\nhIt']) {
    tail.append(chunk);
    assert.equal(search.filter(tail.text, ' Hit '), tail.text.split('\n').filter(line => /hit/i.test(line)).join('\n'));
  }
  assert.ok(tail.omitted);
  assert.equal(search.filter(tail.text, 'miss'), '');
  assert.equal(search.filter(tail.text, ''), tail.text);
});
