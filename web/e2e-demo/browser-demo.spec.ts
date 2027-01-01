import { expect, test } from '@playwright/test';

test('the Browser demo runs with no outside network: banner, Ask notice, tile-less map, an early Critical Alert, Acknowledge, and no sideways scroll at 375 px', async ({ page, baseURL }) => {
  // Everything must come from the page's own origin (ADR 0008): any other host is refused and recorded.
  const outside: string[] = [];
  await page.route('**/*', (route) => {
    const url = route.request().url();
    if (new URL(url).origin === new URL(baseURL!).origin) {
      return route.continue();
    }

    outside.push(url);
    return route.abort();
  });

  await page.goto('/');

  // No sign-in page: the demo starts as the Demo Operator.
  const banner = page.locator('.demo-banner');
  await expect(banner).toContainText('Browser demo: simulated data running in your browser.');
  await expect(banner.getByRole('link', { name: 'results' })).toHaveAttribute(
    'href',
    'https://github.com/Danie1Le/FieldTrack/blob/main/docs/RESULTS.md',
  );
  await expect(banner.getByRole('link', { name: 'source' })).toHaveAttribute('href', 'https://github.com/Danie1Le/FieldTrack');
  // There is no session to leave.
  await expect(page.getByRole('button', { name: 'Ask', exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Sign out' })).toHaveCount(0);

  await expect(page.locator('.site-outline')).toBeVisible();
  await expect(page.locator('.leaflet-container')).toContainText('Map tiles are off in the Browser demo');
  await expect(page.locator('.leaflet-tile')).toHaveCount(0);

  await page.getByRole('button', { name: 'Ask', exact: true }).click();
  await expect(page.getByRole('region', { name: 'Ask FieldTrack' })).toContainText("Ask needs a language model, which the Browser demo doesn't run.");
  await page.getByRole('region', { name: 'Ask FieldTrack' }).getByRole('button', { name: 'Close' }).click();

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

test('the line on what to try hides by mouse and by keyboard, stays away on every page until a reload, and leaves a hot truck to Resolve', async ({ page }) => {
  await page.clock.install();
  await page.setViewportSize({ width: 375, height: 667 });
  await page.goto('/');
  const line = page.getByText('The first 30 seconds bring three simulated Alerts');
  const hide = page.getByRole('button', { name: 'Hide tip' });
  await expect(line).toBeVisible();
  // Two lines of text, three in a wider font.
  expect((await line.boundingBox())!.height).toBeLessThanOrEqual(60);
  const button = (await hide.boundingBox())!;
  await hide.click();
  await expect(line).toHaveCount(0);
  // The page moves up under the pointer: the second click of a double click must not land on another control.
  const under = ([x, y]: number[]) => document.elementFromPoint(x, y)!.closest('a, button')?.textContent ?? null;
  expect(await page.evaluate(under, [button.x + button.width / 2, button.y + button.height / 2])).toBeNull();

  await page.getByRole('navigation', { name: 'Control room view' }).getByRole('button', { name: 'Assets' }).click();
  await page.getByRole('link', { name: 'Haul truck 1' }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Haul truck 1');
  await expect(line).toHaveCount(0);

  await page.reload();
  await expect(line).toBeVisible();
  await page.locator('.demo-banner').getByRole('link', { name: 'source' }).focus();
  await page.keyboard.press('Tab');
  await expect(hide).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(line).toHaveCount(0);
  await expect(page.locator('.demo-banner')).toBeFocused();
  await page.getByRole('link', { name: '← Control room' }).click();
  await expect(page.getByRole('navigation', { name: 'Control room view' })).toBeVisible();
  await expect(line).toHaveCount(0);

  // Someone who read the line first still finds the Overheat Alert.
  await page.clock.fastForward(40_000);
  await page.getByRole('navigation', { name: 'Control room view' }).getByRole('button', { name: 'Alerts' }).click();
  const overheat = page.locator('li.alert').filter({ hasText: 'Haul truck 1' }).filter({ hasText: 'Critical' });
  await overheat.getByRole('button', { name: 'Acknowledge' }).click();
  await expect(overheat).toContainText('Acknowledged by Demo Operator');
  await overheat.getByRole('button', { name: 'Resolve' }).click();
  await overheat.getByRole('button', { name: 'Confirm' }).click();
  await expect(overheat).toHaveCount(0);
});

test('an Alert row opens its Asset by keyboard, and History says who Acknowledged it and when, at 375 px', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 812 });
  await page.goto('/');
  const alerts = page.getByRole('navigation', { name: 'Control room view' }).getByRole('button', { name: 'Alerts' });
  const overheat = page.locator('li.alert').filter({ hasText: 'Haul truck 1' }).filter({ hasText: 'Critical' });
  await alerts.click();
  await expect(overheat).toBeVisible({ timeout: 10_000 });

  await overheat.getByRole('link', { name: 'Haul truck 1' }).press('Enter');
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Haul truck 1');

  await page.getByRole('link', { name: '← Control room' }).click();
  await alerts.click();
  await overheat.getByRole('button', { name: 'Acknowledge' }).click();
  await overheat.getByRole('button', { name: 'Resolve' }).click();
  await overheat.getByRole('button', { name: 'Confirm' }).click();
  await page.getByRole('button', { name: 'History' }).click();

  const time = String.raw`\d{1,2} \w{3} \d\d:\d\d:\d\d`;
  await expect(overheat).toContainText(new RegExp(`raised ${time}.*acknowledged ${time} by Demo Operator.*resolved ${time}`));
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(375);
});

test('an Asset page shows its replay controls, charts and Alerts inside their cards at 375 px', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 812 });
  await page.goto('/');
  await page.getByRole('navigation', { name: 'Control room view' }).getByRole('button', { name: 'Assets' }).click();
  await page.getByRole('link', { name: 'Haul truck 1' }).click();

  // Real clicks, which fail when the map or anything else covers the control.
  const last = page.getByRole('group', { name: 'Last' });
  await expect(last.getByRole('button', { name: '1 h', exact: true })).toHaveAttribute('aria-pressed', 'true');
  for (const range of ['15 min', '24 h', '1 h']) {
    await last.getByRole('button', { name: range, exact: true }).click();
    await expect(last.locator('[aria-pressed=true]')).toHaveText(range);
  }

  const replay = page.getByRole('region', { name: 'Route replay' });
  await replay.getByRole('button', { name: 'Play' }).click();
  await replay.getByRole('button', { name: 'Pause' }).click();
  const position = replay.getByRole('slider', { name: 'Replay position' });
  const played = await position.inputValue();
  await position.click();
  await expect(position).not.toHaveValue(played);
  const speed = replay.getByRole('combobox', { name: 'Replay speed' });
  await speed.click({ trial: true });
  await speed.selectOption('3600×');

  const side = page.getByRole('region', { name: 'Sensors and Alerts' });
  await expect(side.locator('canvas').first()).toBeVisible();
  await expect(side.getByRole('listitem').first()).toBeVisible();
  for (const card of [replay, side]) {
    expect(await card.evaluate((el) => el.scrollHeight - el.clientHeight), 'content below the card').toBeLessThanOrEqual(0);
  }

  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(375);
});

test('an Asset page fits a 320 px screen and a turned phone, and its charts redraw as wide as their card', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 568 });
  await page.goto('/');
  await page.getByRole('navigation', { name: 'Control room view' }).getByRole('button', { name: 'Assets' }).click();
  await page.getByRole('link', { name: 'Haul truck 1' }).click();
  const side = page.getByRole('region', { name: 'Sensors and Alerts' });
  await expect(side.locator('canvas').first()).toBeVisible();

  // First as the page opens, then turned to landscape, back, and to landscape again.
  for (const [width, height] of [[320, 568], [667, 375], [375, 667], [667, 375], [320, 568]]) {
    await page.setViewportSize({ width, height });
    // Polled: the charts redraw a moment after the turn.
    await expect
      .poll(
        () =>
          side.evaluate((card) => {
            const box = card.getBoundingClientRect();
            return {
              sidewaysScroll: document.documentElement.scrollWidth - document.documentElement.clientWidth,
              badCharts: [...card.querySelectorAll('canvas')].filter((canvas) => {
                const chart = canvas.getBoundingClientRect();
                const centred = Math.abs(chart.left - box.left - (box.right - chart.right)) <= 1;
                return !centred || Math.abs(canvas.width - chart.width) > 1;
              }).length,
            };
          }),
        { message: `at ${width} px` },
      )
      .toEqual({ sidewaysScroll: 0, badCharts: 0 });
  }

  // Still at 320 px: an Alert Rule's name, here the longest allowed and without a space, wraps in the chart's caption.
  await side.locator('figcaption .muted').first().evaluate((rule) => (rule.textContent = 'N'.repeat(200)));
  expect(await side.evaluate((card) => card.scrollWidth - card.clientWidth), 'a long name past the card').toBeLessThanOrEqual(0);
});
