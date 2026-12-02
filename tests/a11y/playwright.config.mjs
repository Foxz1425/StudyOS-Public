// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

import { defineConfig } from '@playwright/test';

const port = Number(process.env.PORT ?? 5099);

export default defineConfig({
  testDir: '.',
  testMatch: '*.spec.mjs',
  // The WebAssembly runtime boots in every fresh page; allow it a generous start.
  timeout: 90_000,
  expect: { timeout: 30_000 },
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [['list'], ['github']] : 'list',
  use: {
    baseURL: `http://127.0.0.1:${port}`,
    // The system Chrome (preinstalled on GitHub's ubuntu runners and on developer machines): no browser
    // download, so CI needs no extra network access. Set A11Y_BROWSER_CHANNEL= (empty) to use
    // Playwright's own Chromium after `npx playwright install chromium`.
    channel: process.env.A11Y_BROWSER_CHANNEL ?? 'chrome',
    serviceWorkers: 'block',
  },
  webServer: {
    command: 'node serve.mjs',
    url: `http://127.0.0.1:${port}/login`,
    reuseExistingServer: !process.env.CI,
    env: { PORT: String(port), CLIENT_PUBLISH_DIR: process.env.CLIENT_PUBLISH_DIR ?? '../../publish-client' },
  },
});