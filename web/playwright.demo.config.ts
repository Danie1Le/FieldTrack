import { defineConfig, devices } from '@playwright/test';

const site = 'http://127.0.0.1:4211/';

/**
 * The Browser demo's smoke test (ADR 0008) against the built demo, served as static files the way GitHub Pages does. First
 * `ng build --configuration production,demo` and `node publish-demo.mjs http://127.0.0.1:4211/`, then
 * `npx playwright test -c playwright.demo.config.ts`.
 */
export default defineConfig({
  testDir: 'e2e-demo',
  forbidOnly: !!process.env['CI'],
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: site,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  webServer: {
    command: `node e2e-demo/pages-server.mjs ${site}`,
    url: site,
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
});
