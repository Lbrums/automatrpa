// Scans of the interface source with the TypeScript parser, independent of the lint rules:
// - CA-016.1: every call to the core goes through the generated client (or the two SSE routes), with a literal
//   path and a method that the public specification docs/api/openapi.yaml declares;
// - CA-016.3 / RNF-017: no JSX text and no literal in an attribute that is shown or announced, and every
//   message id the code uses exists in every catalog.
import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import { describe, expect, it } from 'vitest';
import { catalogs } from '../src/i18n/messages';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const src = path.join(root, 'src');
const openapi = path.resolve(root, '../docs/api/openapi.yaml');

const HTTP_METHODS = new Set(['GET', 'POST', 'PUT', 'PATCH', 'DELETE']);
const STREAM_ROUTES = new Set(['/events', '/attempts/{attemptId}/logs/stream']);
const VISIBLE_ATTRIBUTES = new Set([
  'aria-label',
  'aria-description',
  'aria-placeholder',
  'aria-roledescription',
  'aria-valuetext',
  'alt',
  'label',
  'placeholder',
  'title',
  'textValue',
]);
const HAS_TEXT = /[\p{L}\p{N}]/u;

function sourceFiles(dir: string, extension: RegExp): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return sourceFiles(full, extension);
    return extension.test(name) && !/\.test\.tsx?$/.test(name) && !name.endsWith('.gen.ts') ? [full] : [];
  });
}

function parse(file: string): ts.SourceFile {
  const kind = file.endsWith('.tsx') ? ts.ScriptKind.TSX : ts.ScriptKind.TS;
  return ts.createSourceFile(file, readFileSync(file, 'utf8'), ts.ScriptTarget.Latest, true, kind);
}

function walk(node: ts.Node, visit: (node: ts.Node) => void): void {
  visit(node);
  node.forEachChild((child) => walk(child, visit));
}

function where(sf: ts.SourceFile, node: ts.Node): string {
  const { line } = sf.getLineAndCharacterOfPosition(node.getStart(sf));
  return `${path.relative(root, sf.fileName)}:${line + 1}`;
}

/** The operations of the public specification, as `METHOD path`, read from the paths section of the YAML. */
function specifiedOperations(): Set<string> {
  const operations = new Set<string>();
  let current: string | undefined;
  for (const line of readFileSync(openapi, 'utf8').split('\n')) {
    if (/^\S/.test(line)) current = undefined;
    const p = /^ {2}(\/\S*):\s*$/.exec(line);
    if (p?.[1]) {
      current = p[1];
      continue;
    }
    const m = /^ {4}(get|post|put|patch|delete):\s*$/.exec(line);
    if (current && m?.[1]) operations.add(`${m[1].toUpperCase()} ${current}`);
  }
  return operations;
}

describe('contract scan', () => {
  it('CA_016_1_every_api_call_uses_the_generated_client_with_an_operation_of_the_openapi_document', () => {
    const operations = specifiedOperations();
    expect(operations.size).toBeGreaterThan(50);
    const calls: string[] = [];
    const outside: string[] = [];
    for (const file of sourceFiles(src, /\.(ts|tsx)$/)) {
      const sf = parse(file);
      walk(sf, (node) => {
        if (!ts.isCallExpression(node)) return;
        const callee = node.expression;
        const first = node.arguments[0];
        if (ts.isPropertyAccessExpression(callee) && HTTP_METHODS.has(callee.name.text)) {
          // A call of the generated client: client.GET('/runs', ...). The path must be a literal.
          if (!first || !ts.isStringLiteralLike(first)) {
            outside.push(`${where(sf, node)} ${callee.name.text} without a literal path`);
            return;
          }
          const operation = `${callee.name.text} ${first.text}`;
          calls.push(operation);
          if (!operations.has(operation)) outside.push(`${where(sf, node)} ${operation}`);
        }
        if (ts.isIdentifier(callee) && callee.text === 'streamUrl') {
          if (!first || !ts.isStringLiteralLike(first) || !STREAM_ROUTES.has(first.text)) {
            outside.push(`${where(sf, node)} streamUrl outside the SSE routes`);
            return;
          }
          if (!operations.has(`GET ${first.text}`)) outside.push(`${where(sf, node)} GET ${first.text}`);
        }
        if (ts.isIdentifier(callee) && callee.text === 'contentUrl') {
          // The bytes of an artifact, read by an <img> or a download link (CA-013.3).
          if (!first || !ts.isStringLiteralLike(first) || !operations.has(`GET ${first.text}`)) {
            outside.push(`${where(sf, node)} contentUrl outside a declared GET route`);
            return;
          }
          calls.push(`GET ${first.text}`);
        }
      });
    }
    expect(outside).toEqual([]);
    // The scan sees the screens of M5 as well as those of M3.
    for (const expected of [
      'GET /runs',
      'GET /schedules',
      'POST /schedules/preview',
      'PUT /schedules/{scheduleId}',
      'POST /calendars/{calendarId}/holidays/import',
      'GET /health',
      'GET /metrics',
      'PUT /flows/{flowId}/notifications',
      'GET /runs/{runId}/artifacts',
      'GET /artifacts/{artifactId}/content',
    ]) {
      expect(calls).toContain(expected);
    }
  });

  it('CA_016_3_no_jsx_text_or_visible_attribute_literal_in_the_screens', () => {
    const findings: string[] = [];
    const files = sourceFiles(src, /\.tsx$/);
    expect(files.length).toBeGreaterThan(10);
    const literalText = (e: ts.Expression): boolean => {
      if (ts.isParenthesizedExpression(e)) return literalText(e.expression);
      if (ts.isStringLiteralLike(e)) return HAS_TEXT.test(e.text);
      if (ts.isTemplateExpression(e))
        return HAS_TEXT.test(e.head.text) || e.templateSpans.some((s) => HAS_TEXT.test(s.literal.text));
      if (ts.isConditionalExpression(e)) return literalText(e.whenTrue) || literalText(e.whenFalse);
      if (ts.isBinaryExpression(e)) {
        const op = e.operatorToken.kind;
        if (op === ts.SyntaxKind.AmpersandAmpersandToken) return literalText(e.right);
        if (op === ts.SyntaxKind.BarBarToken || op === ts.SyntaxKind.QuestionQuestionToken)
          return literalText(e.left) || literalText(e.right);
      }
      return false;
    };
    for (const file of files) {
      const sf = parse(file);
      walk(sf, (node) => {
        if (ts.isJsxText(node) && HAS_TEXT.test(node.text)) findings.push(`${where(sf, node)} text`);
        if (ts.isJsxExpression(node) && node.expression && ts.isJsxElement(node.parent)) {
          if (literalText(node.expression)) findings.push(`${where(sf, node)} literal child`);
        }
        if (ts.isJsxAttribute(node) && VISIBLE_ATTRIBUTES.has(node.name.getText(sf)) && node.initializer) {
          const init = node.initializer;
          const literal = ts.isStringLiteral(init)
            ? HAS_TEXT.test(init.text)
            : ts.isJsxExpression(init) && init.expression !== undefined && literalText(init.expression);
          if (literal) findings.push(`${where(sf, node)} ${node.name.getText(sf)}`);
        }
      });
    }
    expect(findings).toEqual([]);
  });

  it('CA_016_3_every_message_id_used_exists_in_every_catalog', () => {
    const locales = Object.entries(catalogs);
    expect(locales.length).toBeGreaterThan(0);
    // Every catalog has the same ids: a locale added later cannot leave a screen without its text.
    const reference = Object.keys(locales[0]?.[1] ?? {}).sort();
    for (const [locale, catalog] of locales) expect(Object.keys(catalog).sort(), locale).toEqual(reference);

    const missing: string[] = [];
    let used = 0;
    for (const file of sourceFiles(src, /\.(ts|tsx)$/)) {
      const sf = parse(file);
      walk(sf, (node) => {
        if (!ts.isCallExpression(node) || !ts.isIdentifier(node.expression) || node.expression.text !== 't')
          return;
        const id = node.arguments[0];
        if (!id) return;
        if (ts.isStringLiteralLike(id)) {
          used++;
          for (const [locale, catalog] of locales)
            if (!Object.prototype.hasOwnProperty.call(catalog, id.text))
              missing.push(`${where(sf, node)} ${id.text} (${locale})`);
        } else if (ts.isTemplateExpression(id)) {
          // A family of ids, as `runState.${state}`: the type of t() checks each member; here the family must
          // exist in every catalog.
          used++;
          const prefix = id.head.text;
          for (const [locale, catalog] of locales)
            if (!Object.keys(catalog).some((k) => k.startsWith(prefix)))
              missing.push(`${where(sf, node)} ${prefix}* (${locale})`);
        }
      });
    }
    expect(used).toBeGreaterThan(300);
    expect(missing).toEqual([]);
  });
});
