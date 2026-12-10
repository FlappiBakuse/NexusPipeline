import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const modules = process.env.NEXUS_FRONTEND_MODULES;
assert(modules && path.isAbsolute(modules), 'Pass the absolute locked Web node_modules path');
const { build } = await import(pathToFileURL(path.join(modules, 'vite/dist/node/index.js')));
const root = fileURLToPath(new URL('../', import.meta.url));
const result = await build({
  root,
  configFile: false,
  resolve: { alias: { vue: path.join(modules, 'vue/dist/vue.runtime.esm-bundler.js') } },
  build: { ssr: path.join(root, 'tests/plugin-operation-contract.ts'), write: false },
  ssr: { noExternal: ['vue', '@vue/reactivity', '@vue/shared'] }
});
assert.equal(result.output.length, 1);
await import('data:text/javascript;base64,' + Buffer.from(result.output[0].code).toString('base64'));
