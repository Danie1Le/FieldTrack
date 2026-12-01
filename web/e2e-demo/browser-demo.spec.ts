import { expect, test } from '@playwright/test';

test('the Browser demo runs with no outside network: banner, an early Critical Alert, Acknowledge, and no sideways scroll at 375 px', async ({ page }) => {
  // Everything must come from the page's own origin (ADR 0008): any other host is refused and recorded.
  const outside: string[] = [];
  await page.route('**/*', (route) => {
    const url = new URL(route.request().url());
    if (url.origin === 'http://127.0.0.1:4211' || url.protocol === 'blob:' || url.protocol === 'data:') {
      return route.continue();
    }

    outside.push(url.href);
    return route.abort();
  });

  await page.goto('/');

  await expect(page.getByRole('note')).toContainText('Browser demo: simulated data running in your browser.');
  // No sign-in page: the demo starts as the Demo Operator.
  await expect(page.locator('.leaflet-container')).toBeVisible();

  const overheat = page.locator('li.alert').filter({ hasText: 'Haul truck 1' }).filter({ hasText: 'Critical' });
  await expect(overheat).toBeVisible({ timeout: 10_000 });
  await expect(overheat).toContainText('Open');

  await overheat.getByRole('button', { name: 'Acknowledge' }).click();
  await expect(overheat).toContainText('Acknowledged by Demo Operator');

  await page.setViewportSize({ width: 375, height: 812 });
  for (const tab of ['Map', 'Assets', 'Alerts']) {
    await page.getByRole('navigation', { name: 'Control room view' }).getByRole('button', { name: tab }).click();
    expect(await page.evaluate(() => document.documentElement.scrollWidth), `${tab} at 375 px`).toBeLessThanOrEqual(375);
  }

  expect(outside).toEqual([]);
});
