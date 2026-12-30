/**
 * Prepares the built Browser demo (ADR 0008) for the address it is published at: `node publish-demo.mjs <address>`, once
 * after each `ng build --configuration production,demo`. It adds the tags that chat apps and social sites read for a link
 * preview, copies in the videos the demo links to, and writes a page for each shared address, because GitHub Pages answers
 * 404 for a path with no file.
 */
import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';

const site = new URL(process.argv[2]);
const dist = new URL('dist/fieldtrack-web/browser/', import.meta.url);
const index = readFileSync(new URL('index.html', dist), 'utf8');
if (!index.includes(`<base href="${site.pathname}">`) || !index.includes('</head>') || index.includes('og:title')) {
  throw new Error(`index.html is not a fresh demo build with --base-href ${site.pathname}`);
}

const title = 'FieldTrack: real-time monitoring of field equipment and vehicles';
const description =
  'Live demo: the real dashboard on simulated data running inside your browser, with no server behind it. Its numbers are not measurements.';
const picture = 'media/browser-demo-preview.png';
const pictureAlt = 'The FieldTrack control room: a list of Assets by status, a site map with their positions, and the Alert feed.';

/** The built page with the tags for one address. Every copy names the site itself as canonical, so search engines keep one. */
const pageAt = (path) =>
  index.replace(
    '</head>',
    `  <link rel="canonical" href="${site}">
  <meta name="description" content="${description}">
  <meta property="og:type" content="website">
  <meta property="og:url" content="${new URL(path, site)}">
  <meta property="og:title" content="${title}">
  <meta property="og:description" content="${description}">
  <meta property="og:image" content="${new URL(picture, site)}">
  <meta property="og:image:alt" content="${pictureAlt}">
  <meta name="twitter:card" content="summary_large_image">
</head>`,
  );

mkdirSync(new URL('assets/', dist), { recursive: true });
mkdirSync(new URL('media/', dist), { recursive: true });
for (const file of [picture, 'media/fieldtrack-film.mp4', 'media/ask-fieldtrack.mp4']) {
  copyFileSync(new URL(`../docs/${file}`, import.meta.url), new URL(file, dist));
}

// Pages answers /sign-in from sign-in.html with 200, but from sign-in/index.html with a redirect to /sign-in/.
// An Asset's id is its Device's serial in lower case (src/app/demo/fleet.ts); the smoke test follows the demo's own links.
const fleet = JSON.parse(readFileSync(new URL('../src/FieldTrack.Simulator/fleets/demo.json', import.meta.url), 'utf8'));
for (const path of ['sign-in', ...fleet.devices.map((d) => `assets/${d.serial.toLowerCase()}`)]) {
  writeFileSync(new URL(`${path}.html`, dist), pageAt(path));
}

writeFileSync(new URL('index.html', dist), pageAt(''));
// Pages answers unknown paths with 404.html, so any other address still loads the app.
writeFileSync(new URL('404.html', dist), pageAt(''));
