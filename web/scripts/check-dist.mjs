// Checks the static build against the reference CSP of ADR-008 (CA-016.4) after `vite build`:
// - index.html keeps the nonce placeholder the core replaces per response;
// - no inline script, no inline style element or attribute, no external resource in HTML or CSS;
// - every script and stylesheet comes from the same origin;
// - no data: URI in HTML or CSS (img-src and font-src do not allow it);
// - no eval or new Function in the shipped JavaScript (script-src without 'unsafe-eval');
// - the initial bundle (the files index.html loads) stays under 300 KB compressed, the editor being loaded only
//   by the IDE (ADR-008); each chunk loaded later stays under 200 KB compressed.
import { readdir, readFile } from 'node:fs/promises';
import path from 'node:path';
import { gzipSync } from 'node:zlib';
import { fileURLToPath } from 'node:url';

const dist = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../dist');
const problems = [];
const BUDGET_GZIP_BYTES = 300 * 1024;
const LAZY_BUDGET_GZIP_BYTES = 200 * 1024;
let gzipBytes = 0;
const lazy = [];

const html = await readFile(path.join(dist, 'index.html'), 'utf8');
if (!html.includes('<meta name="csp-nonce" content="__CSP_NONCE__"')) {
  problems.push('index.html: missing <meta name="csp-nonce" content="__CSP_NONCE__">');
}
for (const m of html.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)) {
  if (!/\bsrc=/.test(m[1] ?? '')) problems.push('index.html: inline <script>');
  if ((m[2] ?? '').trim() !== '') problems.push('index.html: <script> with content');
}
if (/<style\b/i.test(html)) problems.push('index.html: inline <style>');
if (/\sstyle=/i.test(html)) problems.push('index.html: style attribute');
if (/\son[a-z]+=/i.test(html)) problems.push('index.html: inline event handler');
for (const m of html.matchAll(/\b(?:src|href)="([^"]*)"/gi)) {
  const url = m[1] ?? '';
  if (!url.startsWith('/') || url.startsWith('//')) problems.push(`index.html: non-local reference ${url}`);
}

async function files(dir) {
  const out = [];
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...(await files(full)));
    else out.push(full);
  }
  return out;
}

for (const file of await files(dist)) {
  const rel = path.relative(dist, file);
  if (file.endsWith('.css')) {
    const css = await readFile(file, 'utf8');
    if (/url\(\s*['"]?(?:https?:|\/\/|data:)/i.test(css)) problems.push(`${rel}: external or data: url()`);
    if (/@import/i.test(css)) problems.push(`${rel}: @import`);
  }
  if (file.endsWith('.js')) {
    const js = await readFile(file, 'utf8');
    if (/\beval\s*\(/.test(js)) problems.push(`${rel}: eval(`);
    if (/\bnew\s+Function\s*\(/.test(js)) problems.push(`${rel}: new Function(`);
  }
  if (file.endsWith('.js') || file.endsWith('.css')) {
    const size = gzipSync(await readFile(file)).length;
    // A file index.html does not load is a chunk imported later (the IDE's editor).
    if (html.includes(`/${rel.split(path.sep).join('/')}"`)) gzipBytes += size;
    else {
      lazy.push(`${rel} ${Math.round(size / 1024)} KB`);
      if (size > LAZY_BUDGET_GZIP_BYTES)
        problems.push(`${rel} is ${size} bytes gzipped, over ${LAZY_BUDGET_GZIP_BYTES}`);
    }
  }
}

if (gzipBytes > BUDGET_GZIP_BYTES)
  problems.push(`initial bundle is ${gzipBytes} bytes gzipped, over ${BUDGET_GZIP_BYTES}`);

if (problems.length > 0) {
  for (const p of problems) console.error(`FAIL ${p}`);
  process.exit(1);
}
console.log(
  `dist/ passes the CSP checks (no inline script or style, no external or data: resource, no eval); ` +
    `initial JS and CSS ${Math.round(gzipBytes / 1024)} KB gzipped (budget ${BUDGET_GZIP_BYTES / 1024} KB); ` +
    `loaded later: ${lazy.join(', ') || 'none'} (budget ${LAZY_BUDGET_GZIP_BYTES / 1024} KB each).`,
);
