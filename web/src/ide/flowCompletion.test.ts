// Completion of flow files (ADR-008): schema keys, catalog step types, manifest inputs and params names.
import { CompletionContext } from '@codemirror/autocomplete';
import { EditorState } from '@codemirror/state';
import { describe, expect, it } from 'vitest';
import { flowCompletion, type FlowCatalog } from './flowCompletion';

const catalog: FlowCatalog = {
  stepTypes: () =>
    Promise.resolve([
      { uses: 'std.http.get_json@1.0.0', description: 'Lê JSON' },
      { uses: 'custom.greet@2.1.0' },
    ]),
  inputs: (uses) =>
    Promise.resolve(
      uses === 'custom.greet@2.1.0'
        ? [
            { name: 'name', type: 'string', required: true },
            { name: 'polite', type: 'bool', required: false },
          ]
        : [],
    ),
};

async function complete(text: string, explicit = false) {
  const pos = text.indexOf('|');
  const doc = text.replace('|', '');
  const state = EditorState.create({ doc });
  const result = await flowCompletion(catalog)(new CompletionContext(state, pos, explicit));
  return result
    ? { from: result.from, labels: result.options.map((o) => o.label), options: result.options }
    : null;
}

describe('flow completion', () => {
  it('offers the top-level keys of the schema at the start of a line', async () => {
    const result = await complete('schema: automatrpa/flow/v1\npa|');
    expect(result?.labels).toEqual([
      'description',
      'finally',
      'id',
      'outputs',
      'params',
      'run',
      'schema',
      'state',
      'steps',
    ]);
    expect(result?.from).toBe(27);
  });

  it('offers the nested keys of the schema inside a step', async () => {
    const result = await complete('steps:\n  - id: a\n    ret|');
    expect(result?.labels).toContain('retry');
    expect(result?.labels).toContain('uses');
    expect(result?.labels).not.toContain('schema');
  });

  it('offers the step types of the catalog after uses', async () => {
    const result = await complete('steps:\n  - id: a\n    uses: cu|');
    expect(result?.labels).toEqual(['std.http.get_json@1.0.0', 'custom.greet@2.1.0']);
    expect(result?.from).toBe('steps:\n  - id: a\n    uses: '.length);
    expect(result?.options[0]?.info).toBe('Lê JSON');
  });

  it('offers the inputs of the manifest under with, found above or below it', async () => {
    const above = await complete('steps:\n  - id: a\n    uses: custom.greet@2.1.0\n    with:\n      |', true);
    expect(above?.labels).toEqual(['name', 'polite']);
    expect(above?.options[0]?.detail).toBe('string *');
    const below = await complete('steps:\n  - id: a\n    with:\n      n|\n    uses: custom.greet@2.1.0\n');
    expect(below?.labels).toEqual(['name', 'polite']);
    const unknown = await complete(
      'steps:\n  - id: a\n    uses: std.http.get_json@1.0.0\n    with:\n      u|',
    );
    expect(unknown).toBeNull();
  });

  it('offers the declared params inside an expression', async () => {
    const doc =
      'params:\n  amount:\n    type: decimal\n  due:\n    type: date\nsteps:\n  - id: a\n    with:\n      x: ${{ params.a|';
    const result = await complete(doc);
    expect(result?.labels).toEqual(['amount', 'due']);
  });

  it('stays quiet on an empty line unless asked', async () => {
    expect(await complete('steps:\n  |')).toBeNull();
    expect((await complete('steps:\n  |', true))?.labels).toContain('uses');
    expect(await complete('id: a # coment|')).toBeNull();
  });
});
