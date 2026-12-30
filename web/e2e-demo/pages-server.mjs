/**
 * Serves the built Browser demo the way GitHub Pages does, at the address given: the file itself, else the file named
 * with `.html`, else 404.html with status 404.
 */
import { readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { extname } from 'node:path';

const site = new URL(process.argv[2]);
const dist = new URL('../dist/fieldtrack-web/browser/', import.meta.url);
const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.png': 'image/png', '.mp4': 'video/mp4', '.ico': 'image/x-icon' };
const read = (path) => readFile(new URL(`./${path}`, dist)).catch(() => null);

createServer(async (request, response) => {
  const { pathname } = new URL(request.url, site);
  const path = pathname.startsWith(site.pathname) ? pathname.slice(site.pathname.length) || 'index.html' : '404';
  const file = await read(path);
  const body = file ?? (await read(`${path}.html`));
  response.writeHead(body && path !== '404' ? 200 : 404, { 'Content-Type': types[file ? extname(path) : '.html'] ?? 'application/octet-stream' });
  response.end(body ?? (await read('404.html')));
}).listen(site.port, site.hostname);
