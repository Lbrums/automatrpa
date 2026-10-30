import { execFileSync } from 'node:child_process';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import { diagnosticsShown, openIde } from './helpers';

// CA-025.2 / CA-001.3: the editor shows exactly what the CLI (and publication) reports. The expected
// diagnostics come from running the PoC-02 CLI (flowc validate --json) on each sample, in the mode its
// "# mode:" header declares (publish adds the environment: vault names, CA-001.3).
const poc2 = join(import.meta.dirname, '../../../../poc-02-flow-format');
const samples = join(poc2, 'samples');
const flowc = process.env.FLOWC ?? join(poc2, 'src/Poc.FlowCli/bin/Release/net10.0/flowc.dll');
const dotnet = process.env.DOTNET ?? 'dotnet';

function cli(files: string[], publish: boolean): Record<string, unknown[]> {
  if (files.length === 0) return {};
  const args = ['validate', ...files, '--catalog', join(poc2, 'catalog'), '--json'];
  if (publish) args.push('--environment', join(poc2, 'catalog/environment.json'));
  // flowc is either a framework-dependent dll (run by dotnet) or a self-contained executable (Windows VM).
  const [cmd, argv] = flowc.endsWith('.dll') ? [dotnet, [flowc, ...args]] : [flowc, args];
  let out: string;
  try {
    out = execFileSync(cmd, argv, { encoding: 'utf8' });
  } catch (e) {
    out = (e as { stdout: string }).stdout; // exit code 1 means "diagnostics found"
  }
  const byFile: Record<string, unknown[]> = Object.fromEntries(files.map((f) => [f.split(/[\\/]/).pop()!, []]));
  for (const d of JSON.parse(out) as { file: string }[]) byFile[d.file]!.push(d);
  return byFile;
}

const valid = readdirSync(join(samples, 'valid')).filter((f) => f.endsWith('.yaml')).sort();
const invalid = readdirSync(join(samples, 'invalid')).filter((f) => f.endsWith('.yaml')).sort();

const all = [...valid.map((f) => join(samples, 'valid', f)), ...invalid.map((f) => join(samples, 'invalid', f))];
const isPublish = (p: string) => /^# mode: publish/m.test(readFileSync(p, 'utf8'));
const expected = { ...cli(all.filter((p) => !isPublish(p)), false), ...cli(all.filter(isPublish), true) };

test('expected diagnostics come from the CLI for every sample', () => {
  expect(Object.keys(expected).length).toBe(valid.length + invalid.length);
});

test.describe('CA_025_2_editor_shows_the_same_errors_as_publication', () => {
  for (const f of valid) {
    test(`valid ${f}`, async ({ page }) => {
      await openIde(page, `valid/${f}`);
      expect(expected[f]).toEqual([]);
      await expect(page.getByTestId('problems-status')).toHaveText('Nenhum problema encontrado.');
    });
  }
  for (const f of invalid) {
    test(`invalid ${f}`, async ({ page }) => {
      await openIde(page, `invalid/${f}`);
      expect(expected[f]!.length).toBeGreaterThan(0);
      expect(await diagnosticsShown(page)).toEqual(expected[f]);
    });
  }
});
