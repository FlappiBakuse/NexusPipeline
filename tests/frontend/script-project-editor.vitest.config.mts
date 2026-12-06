import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitest/config';
import { playwright } from '@vitest/browser-playwright';
import webConfig from '../../apps/web/vite.config.ts';

const browser = process.env.NEXUS_TEST_BROWSER_EXE;
if (!browser) throw new Error('Set NEXUS_TEST_BROWSER_EXE to the sandbox browser executable.');

export default defineConfig({
  ...webConfig,
  root: fileURLToPath(new URL('../..', import.meta.url)),
  resolve: { ...webConfig.resolve, dedupe: ['vue'] },
  test: {
    include: ['tests/frontend/script-project-editor.test.ts'],
    browser: {
      enabled: true,
      headless: true,
      provider: playwright({ launchOptions: { executablePath: browser } }),
      instances: [{ browser: 'chromium' }]
    }
  }
});
