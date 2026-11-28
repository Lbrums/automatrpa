// Completion for flow files in the IDE editor (ADR-008): the keys of the published JSON Schema
// `automatrpa/flow/v1`, the step types of the catalog after `uses:`, the inputs of the step type's manifest
// under `with:`, and the names of `params` inside `${{ params.… }}`. The schema here only suggests: errors come
// from the core alone (CA-025.2).
import type { Completion, CompletionContext, CompletionResult } from '@codemirror/autocomplete';
import type { Text } from '@codemirror/state';
import flowSchema from '../../../schemas/flow/v1.schema.json';

/** What the editor asks the API for, through the IDE page: the catalog of the development environment. */
export interface FlowCatalog {
  /** Every published version, as `name@version`, with the description of its step type. */
  stepTypes(): Promise<readonly { uses: string; description?: string | null | undefined }[]>;
  /** The inputs of a step type version given as `name@version`; empty when it is not published. */
  inputs(uses: string): Promise<readonly { name: string; type: string; required: boolean }[]>;
}

type SchemaNode = { properties?: Record<string, SchemaNode> } & Record<string, unknown>;

function collectKeys(node: unknown, into: Set<string>): void {
  if (Array.isArray(node)) {
    for (const item of node) collectKeys(item, into);
    return;
  }
  if (node === null || typeof node !== 'object') return;
  const record = node as SchemaNode;
  if (record.properties && typeof record.properties === 'object')
    for (const key of Object.keys(record.properties)) into.add(key);
  for (const value of Object.values(record)) collectKeys(value, into);
}

const TOP_LEVEL_KEYS = Object.keys((flowSchema as SchemaNode).properties ?? {}).sort();
const NESTED_KEYS = (() => {
  const keys = new Set<string>();
  collectKeys((flowSchema as Record<string, unknown>).$defs, keys);
  return [...keys].sort();
})();

const indentOf = (line: string) => line.length - line.trimStart().length;

/** The key of the block a line belongs to: the nearest line above with less indentation, read as `key:`. */
function parentLine(
  doc: Text,
  lineNumber: number,
  indent: number,
): { number: number; text: string } | undefined {
  for (let n = lineNumber - 1; n >= 1; n--) {
    const text = doc.line(n).text;
    if (text.trim() === '' || text.trimStart().startsWith('#')) continue;
    if (indentOf(text) < indent) return { number: n, text };
  }
  return undefined;
}

/** The `uses:` of the step that owns the `with:` at `withLine`: a sibling key of `with`, above or below it. */
function usesOfStep(doc: Text, withLine: number): string | undefined {
  const withText = doc.line(withLine).text;
  const keyIndent = indentOf(withText.replace(/^(\s*)-\s+/, '$1  '));
  const sibling = (text: string) => {
    const normalized = text.replace(/^(\s*)-\s+/, '$1  ');
    if (indentOf(normalized) !== keyIndent) return undefined;
    return /^\s*uses:\s*(\S+)\s*$/.exec(normalized)?.[1];
  };
  for (let n = withLine - 1; n >= 1; n--) {
    const text = doc.line(n).text;
    const found = sibling(text);
    if (found) return found;
    if (/^\s*-\s/.test(text) && indentOf(text.replace(/^(\s*)-\s+/, '$1  ')) === keyIndent) break;
    if (text.trim() !== '' && indentOf(text) < keyIndent - 2) break;
  }
  for (let n = withLine + 1; n <= doc.lines; n++) {
    const text = doc.line(n).text;
    if (text.trim() === '') continue;
    const normalized = text.replace(/^(\s*)-\s+/, '$1  ');
    if (indentOf(normalized) < keyIndent || /^\s*-\s/.test(text)) break;
    const found = sibling(text);
    if (found) return found;
  }
  return undefined;
}

/** The names declared under the top-level `params:` of the document. */
function paramNames(doc: Text): string[] {
  const names: string[] = [];
  let inside = false;
  let childIndent: number | undefined;
  for (let n = 1; n <= doc.lines; n++) {
    const text = doc.line(n).text;
    if (text.trim() === '' || text.trimStart().startsWith('#')) continue;
    const indent = indentOf(text);
    if (indent === 0) {
      inside = /^params:\s*$/.test(text);
      childIndent = undefined;
      continue;
    }
    if (!inside) continue;
    childIndent ??= indent;
    const key = indent === childIndent ? /^\s*([A-Za-z_][A-Za-z0-9_]*):/.exec(text)?.[1] : undefined;
    if (key) names.push(key);
  }
  return names;
}

function keys(list: readonly string[], type: string): Completion[] {
  return list.map((label) => ({ label, type, apply: `${label}: ` }));
}

/** The completion source of a flow file. */
export function flowCompletion(catalog: FlowCatalog) {
  return async (context: CompletionContext): Promise<CompletionResult | null> => {
    const line = context.state.doc.lineAt(context.pos);
    const before = line.text.slice(0, context.pos - line.from);

    const expression = /\$\{\{[^}]*\bparams\.([A-Za-z0-9_]*)$/.exec(before);
    if (expression) {
      const typed = expression[1] ?? '';
      return {
        from: context.pos - typed.length,
        options: paramNames(context.state.doc).map((label) => ({ label, type: 'variable' })),
        validFor: /^[A-Za-z0-9_]*$/,
      };
    }

    const uses = /^\s*(?:-\s+)?uses:\s*([A-Za-z0-9_.@-]*)$/.exec(before);
    if (uses) {
      const typed = uses[1] ?? '';
      const types = await catalog.stepTypes();
      return {
        from: context.pos - typed.length,
        options: types.map((t) => ({
          label: t.uses,
          type: 'class',
          ...(t.description ? { info: t.description } : {}),
        })),
        validFor: /^[A-Za-z0-9_.@-]*$/,
      };
    }

    const key = /^(\s*)(?:-\s+)?([A-Za-z_]*)$/.exec(before);
    if (!key) return null;
    const typed = key[2] ?? '';
    if (typed === '' && !context.explicit) return null;
    const from = context.pos - typed.length;
    const indent = before.replace(/-\s+/, (dash) => ' '.repeat(dash.length)).length - typed.length;
    if (indent === 0) return { from, options: keys(TOP_LEVEL_KEYS, 'property'), validFor: /^[A-Za-z_]*$/ };

    const parent = parentLine(context.state.doc, line.number, indent);
    if (parent && /^\s*(?:-\s+)?with:\s*$/.test(parent.text)) {
      const owner = usesOfStep(context.state.doc, parent.number);
      const inputs = owner ? await catalog.inputs(owner) : [];
      if (inputs.length > 0)
        return {
          from,
          options: inputs.map((i) => ({
            label: i.name,
            type: 'property',
            detail: i.required ? `${i.type} *` : i.type,
            apply: `${i.name}: `,
          })),
          validFor: /^[A-Za-z_]*$/,
        };
      return null;
    }
    return { from, options: keys(NESTED_KEYS, 'property'), validFor: /^[A-Za-z_]*$/ };
  };
}
