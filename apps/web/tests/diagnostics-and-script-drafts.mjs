import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { build } from 'vite';

const [browserExecutable, browserModule, output] = process.argv.slice(2);
assert([browserExecutable, browserModule, output].every(value => value && path.isAbsolute(value)),
  'Pass absolute browser executable, playwright-core entry, and artifact directory paths');
const root = fileURLToPath(new URL('../', import.meta.url));
const result = await build({
  root,
  define: { 'process.env.NODE_ENV': JSON.stringify('production') },
  build: { write: false, lib: {
    entry: path.join(root, 'tests/diagnostics-and-script-drafts.ts'), name: 'nexusCases', formats: ['iife']
  }, rolldownOptions: { output: { codeSplitting: false } } }
});
const assets = result.flatMap(bundle => bundle.output);
const chunks = assets.filter(item => item.type === 'chunk');
assert.equal(chunks.length, 1);
const { chromium } = await import(pathToFileURL(browserModule).href);
const browser = await chromium.launch({ executablePath: browserExecutable, downloadsPath: output, chromiumSandbox: false });
let failed = false;
try {
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.route('http://localhost/', route => route.fulfill({ contentType: 'text/html', body: '<!doctype html>' }));
  await page.goto('http://localhost/');
  for (const asset of assets.filter(item => item.type === 'asset' && item.fileName.endsWith('.css')))
    await page.addStyleTag({ content: Buffer.from(asset.source).toString('utf8') });
  await page.addScriptTag({ content: chunks[0].code });
  for (const name of ['diagnostics', 'scriptDrafts', 'accountExecutionRevision', 'retryAttemptOrdinals', 'cardLayout']) {
    try {
      if (name === 'cardLayout') await page.setViewportSize({ width: 390, height: 820 });
      await page.evaluate(name => globalThis.nexusCases[name](), name);
      console.log('PASS', name);
    } catch (error) {
      failed = true;
      console.error('FAIL', name, error.message);
    }
  }
  assert.deepEqual(errors, []);
} finally {
  await browser.close();
}
if (failed) process.exitCode = 1;
