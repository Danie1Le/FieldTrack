import { expect, test } from '@playwright/test';

// `./` and not `/`, so these also hold when the demo is served under a path, as on GitHub Pages.
test('the sign-in page and every demo Asset answer 200 with the link preview tags, and the picture is on the same site', async ({ page, request, baseURL }) => {
  await page.goto('./');
  const links = page.locator('td a[href*="/assets/"]');
  await expect(links).toHaveCount(5);
  const assets = await links.evaluateAll((all) => all.map((a) => (a as HTMLAnchorElement).href));

  for (const address of [baseURL!, new URL('sign-in', baseURL).href, ...assets]) {
    const response = await request.get(address, { maxRedirects: 0 });
    expect(response.status(), address).toBe(200);
    const html = await response.text();
    const content = (name: string) => html.match(new RegExp(`<meta (?:name|property)="${name}" content="([^"]+)">`))?.[1];
    expect(content('og:title')).toContain('FieldTrack');
    expect(content('og:description')).toContain('simulated data');
    expect(content('description')).toBe(content('og:description'));
    expect(content('og:url')).toBe(address);
    expect(content('og:image:alt')).toBeTruthy();
    expect(content('twitter:card')).toBe('summary_large_image');

    const picture = content('og:image')!;
    expect(picture.startsWith(baseURL!), picture).toBe(true);
    const image = await request.get(picture, { maxRedirects: 0 });
    expect(image.status(), picture).toBe(200);
    expect(image.headers()['content-type']).toBe('image/png');
  }
});

test('a shared Asset address opens that Asset, and an unknown address still loads the app', async ({ page }) => {
  await page.goto('assets/trk-001');
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Haul truck 1');

  const unknown = await page.goto('no/such/page');
  expect(unknown!.status()).toBe(404);
  await expect(page.getByRole('region', { name: 'Assets' })).toBeVisible();
});
