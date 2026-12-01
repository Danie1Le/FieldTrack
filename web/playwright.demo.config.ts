import { defineConfig, devices } from '@playwright/test';

const port = 4211;

/**
 * The Browser demo's smoke test (ADR 0008), against the built demo (`ng build --configuration demo` first), served as
 * GitHub Pages would serve it: static files, no server behind them. `npx playwright test -c playwright.demo.config.ts`.
 */
export default defineConfig({
  testDir: 'e2e-demo',
  timeout: 60_000,
  retries: 0,
  forbidOnly: !!process.env['CI'],
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: `http://127.0.0.1:${port}`,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  webServer: {
    command: `${process.platform === 'win32' ? 'python' : 'python3'} -m http.server ${port} --bind 127.0.0.1 --directory dist/fieldtrack-web/browser`,
    url: `http://127.0.0.1:${port}`,
    reuseExistingServer: false,
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
});
