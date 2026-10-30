import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

// CA-016.1: the built UI calls nothing outside the published API specification (AP-06).
const dist = join(import.meta.dirname, '../../dist/assets');
const spec = JSON.parse(readFileSync(join(import.meta.dirname, '../../openapi.v0.json'), 'utf8')) as { paths: Record<string, unknown> };
const templates = Object.keys(spec.paths).map((p) => new RegExp(`^${p.replace(/\{[^}]+\}/g, '[^/]+')}$`));

describe('CA_016_1_ui_uses_only_the_published_api', () => {
  it('every /api path in the bundle matches the OpenAPI document', () => {
    const js = readdirSync(dist).filter((f) => f.endsWith('.js')).map((f) => readFileSync(join(dist, f), 'utf8')).join('\n');
    const used = [...new Set([...js.matchAll(/["'`](\/api\/[^"'`]*)["'`]/g)].map((m) => m[1]!.replace(/\$\{[^}]+\}/g, 'x')))];
    expect(used.length).toBeGreaterThan(5);
    expect(used.filter((u) => !templates.some((t) => t.test(u.split('?')[0]!)))).toEqual([]);
  });

  it('the bundle loads nothing from another origin', () => {
    const files = readdirSync(dist).map((f) => readFileSync(join(dist, f), 'utf8'));
    const html = readFileSync(join(import.meta.dirname, '../../dist/index.html'), 'utf8');
    expect(html).not.toMatch(/(src|href)="https?:/);
    expect(files.join('\n')).not.toMatch(/(import|fetch)\(\s*["'`]https?:/);
  });
});
