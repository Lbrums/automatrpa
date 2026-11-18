// Scans of the interface source:
// - CA-016.3 / RNF-017: no visible text fixed in the code (the lint rule over every screen, run here as a test);
// - T-09: no HTML insertion anywhere in the source;
// - CA-016.1: the interface reaches the core only through the generated client and the two SSE routes of the
//   specification; no other network API is used.
import { ESLint } from 'eslint';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import ptBR from '../src/i18n/pt-BR.json';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const src = path.join(root, 'src');

function sourceFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return sourceFiles(full);
    return /\.(ts|tsx)$/.test(name) && !/\.test\.tsx?$/.test(name) && !name.endsWith('.gen.ts') ? [full] : [];
  });
}

describe('source scan', () => {
  it('CA_016_3_no_visible_text_is_fixed_in_the_code_of_the_screens', async () => {
    const eslint = new ESLint({ cwd: root });
    const results = await eslint.lintFiles(['src/**/*.tsx']);
    const findings = results.flatMap((r) =>
      r.messages
        .filter((m) => m.ruleId === 'automatrpa/no-literal-text')
        .map((m) => `${path.relative(root, r.filePath)}:${m.line}`),
    );
    expect(findings).toEqual([]);
    expect(results.length).toBeGreaterThan(5);
  }, 60_000);

  it('T_09_no_html_insertion_in_the_source', async () => {
    const eslint = new ESLint({ cwd: root });
    const results = await eslint.lintFiles(['src/**/*.{ts,tsx}']);
    const findings = results.flatMap((r) =>
      r.messages.filter((m) => m.ruleId === 'automatrpa/no-raw-html').map((m) => r.filePath + ':' + m.line),
    );
    expect(findings).toEqual([]);
    for (const file of sourceFiles(src)) {
      expect(readFileSync(file, 'utf8'), file).not.toMatch(/dangerouslySetInnerHTML|innerHTML\s*=/);
    }
  }, 60_000);

  it('CA_016_1_the_interface_reaches_the_core_only_through_the_public_api_specification', () => {
    const allowed: Record<string, RegExp[]> = {
      'src/api/client.ts': [/createClient</],
      'src/events/eventSource.ts': [/new EventSource\(/],
    };
    for (const file of sourceFiles(src)) {
      const rel = path.relative(root, file).split(path.sep).join('/');
      const text = readFileSync(file, 'utf8');
      const network = [
        /\bfetch\s*\(/,
        /new EventSource\(/,
        /XMLHttpRequest/,
        /new WebSocket\(/,
        /sendBeacon/,
      ];
      for (const pattern of network) {
        if ((allowed[rel] ?? []).some((a) => a.source === pattern.source)) continue;
        expect(text, `${rel} uses ${pattern}`).not.toMatch(pattern);
      }
      // No literal API path outside the client module: paths come from the generated `paths` type.
      if (rel !== 'src/api/client.ts') expect(text, rel).not.toMatch(/['"`]\/api\/v1/);
    }
  });

  it('every message of the catalog is a non-empty string', () => {
    for (const [id, text] of Object.entries(ptBR)) {
      expect(typeof text, id).toBe('string');
      expect(text.trim(), id).not.toBe('');
    }
  });
});
