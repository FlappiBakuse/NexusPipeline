import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { runDesktopFixture } from '../../tooling/browser_desktop.mjs';

const [runtime, pluginWork, bundles, output] = process.argv.slice(2);
if (![runtime, pluginWork, bundles, output].every(value => value && path.isAbsolute(value)))
  throw Error('Pass absolute runtime, plugin work, plugin bundles and output paths');
const root = fileURLToPath(new URL('../..', import.meta.url));
const assets = path.join(output, 'assets');
const fixture = path.join(output, 'electron');
fs.mkdirSync(assets, { recursive: true });
fs.mkdirSync(fixture);
const esbuild = await import(pathToFileURL(path.join(pluginWork, 'node_modules/esbuild/lib/main.js')).href);
await esbuild.build({ entryPoints: [fileURLToPath(new URL('./plugin-tray-electron.ts', import.meta.url))],
  outfile: path.join(assets, 'tray.js'), bundle: true, format: 'esm', target: 'es2022',
  alias: { '@nexuspipeline/extension-sdk': path.join(root, 'sdk/frontend/src/index.ts') } });
fs.copyFileSync(path.join(bundles, 'game-checkin/main.js'), path.join(assets, 'checkin.js'));
process.env.NEXUS_PLUGIN_TRAY_FIXTURE = assets;
delete process.env.ELECTRON_RUN_AS_NODE;
const manifest = JSON.parse(fs.readFileSync(path.join(runtime, 'desktop-bundle.json')));
const result = runDesktopFixture({ root, runtime, output: fixture, manifest, scenario: 'desktop-native' });
if (!result.cases.includes('checkin-frontend-reopens-a-clean-editor-after-tray-reclaim'))
  throw Error('Check-in tray case did not run');
console.log(JSON.stringify({ status: result.status, cases: result.cases, output: fixture }));
