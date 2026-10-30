import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { contextAt, documentSymbols } from '../../src/editor/context';
import { SchemaWalker, type JsonSchema } from '../../src/editor/schema';

const schema = JSON.parse(readFileSync(join(import.meta.dirname, '../../../../poc-02-flow-format/src/Poc.Flow/Schema/flow-v1.schema.json'), 'utf8')) as JsonSchema;
const walker = new SchemaWalker(schema);
const at = (text: string) => contextAt(text.replace('|', ''), text.indexOf('|'));
const keysAt = (text: string) => {
  const c = at(text);
  if (c.kind !== 'key') throw new Error(`expected key context, got ${c.kind}`);
  return walker.keys(walker.resolve(c.path, c.levels), Object.keys(c.levels[c.levels.length - 1]!.siblings)).map((k) => k.name);
};

describe('cursor context (RF-025 completion)', () => {
  it('root keys exclude those already written', () => {
    expect(keysAt('schema: automatrpa/flow/v1\nid: x\n|')).toEqual(expect.arrayContaining(['steps', 'params', 'run', 'finally']));
    expect(keysAt('schema: automatrpa/flow/v1\nid: x\n|')).not.toContain('id');
  });

  it('a step item with uses offers only step keys', () => {
    const k = keysAt('steps:\n  - id: a\n    uses: http.request@1.0.0\n    |');
    expect(k).toEqual(expect.arrayContaining(['with', 'credentials', 'timeout']));
    expect(k).not.toContain('choose');
    expect(k).not.toContain('uses');
  });

  it('nested blocks resolve through choose and steps', () => {
    const c = at('steps:\n  - id: d\n    choose:\n      - when: x\n        steps:\n          - id: b\n            |');
    expect(c).toMatchObject({ kind: 'key', path: ['steps', '[]', 'choose', '[]', 'steps', '[]'] });
  });

  it('a new item starts without the siblings of the previous one', () => {
    const c = at('steps:\n  - id: a\n    uses: x@1.0.0\n  - |');
    expect(c).toMatchObject({ kind: 'key', path: ['steps', '[]'] });
    expect(c.kind === 'key' && c.levels.at(-1)!.siblings).toEqual({});
  });

  it('value context after a key', () => {
    expect(at('steps:\n  - id: a\n    uses: http.re|')).toMatchObject({ kind: 'value', key: 'uses', prefix: 'http.re' });
  });

  it('enum values come from the schema', () => {
    const c = at('steps:\n  - id: p\n    parallel:\n      on_failure: |');
    expect(c.kind).toBe('value');
    if (c.kind === 'value') expect(walker.values(walker.resolve(c.path, c.levels))).toEqual(['cancel', 'wait']);
  });

  it('expression context inside ${{ but not after the $${{ escape', () => {
    expect(at('a: ${{ params.pr|')).toMatchObject({ kind: 'expression', prefix: 'params.pr' });
    expect(at('a: $${{ params.pr|').kind).not.toBe('expression');
    expect(at('a: ${{ x }} |').kind).not.toBe('expression');
  });

  it('document symbols: params and step ids, not the flow id', () => {
    expect(documentSymbols('id: flow\nparams:\n  price: { type: decimal }\n  qty: { type: int }\nsteps:\n  - id: a\n  - id: b\n')).toEqual({ params: ['price', 'qty'], steps: ['a', 'b'] });
  });
});
