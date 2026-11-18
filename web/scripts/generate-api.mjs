// Generates the typed API client from the public OpenAPI document (ADR-008, CA-016.1).
//
//   node scripts/generate-api.mjs           writes src/api/schema.gen.ts
//   node scripts/generate-api.mjs --check   fails (exit 1) when src/api/schema.gen.ts differs from what
//                                           docs/api/openapi.yaml generates, so the client never drifts
//
// The OpenAPI document is the single source of truth and is never edited from here.
import { readFile, writeFile } from 'node:fs/promises';
import { fileURLToPath, pathToFileURL } from 'node:url';
import path from 'node:path';
import openapiTS, { astToString } from 'openapi-typescript';

const here = path.dirname(fileURLToPath(import.meta.url));
const spec = path.resolve(here, '../../docs/api/openapi.yaml');
const target = path.resolve(here, '../src/api/schema.gen.ts');

const header = `/* eslint-disable */
// GENERATED FILE - DO NOT EDIT.
// Source: docs/api/openapi.yaml, by openapi-typescript (npm run generate:api).
// npm run check:api fails when this file is out of date.

`;

const ast = await openapiTS(pathToFileURL(spec), { alphabetize: true, silent: true });
const generated = header + astToString(ast).replace(/\r\n/g, '\n');

if (process.argv.includes('--check')) {
  let current = '';
  try {
    current = await readFile(target, 'utf8');
  } catch {
    // Missing file: reported below as out of date.
  }
  if (current !== generated) {
    console.error(
      'src/api/schema.gen.ts is out of date with docs/api/openapi.yaml: run npm run generate:api.',
    );
    process.exit(1);
  }
  console.log('src/api/schema.gen.ts is up to date with docs/api/openapi.yaml.');
} else {
  await writeFile(target, generated, 'utf8');
  console.log(`Wrote ${path.relative(process.cwd(), target)}.`);
}
