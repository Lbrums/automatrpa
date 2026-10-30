import type { Completion, CompletionContext, CompletionResult } from '@codemirror/autocomplete';
import { contextAt, documentSymbols, type Level } from './context';
import { SchemaWalker, type JsonSchema } from './schema';

export interface StepTypeInfo {
  name: string;
  version: string;
  inputs: Record<string, { type: string; required?: boolean }>;
  outputs: Record<string, string>;
  credentials?: Record<string, { required?: boolean }>;
}

const typeNames = ['string', 'int', 'decimal', 'bool', 'datetime', 'object', 'table', 'artifact', 'list<string>', 'list<int>', 'list<decimal>', 'list<object>'];
const runFields = ['id', 'flow_id', 'flow_version', 'environment', 'trigger', 'started_at'];
const roots = ['params', 'steps', 'config', 'state', 'run', 'iteration', 'error'];
const functions = [
  'decimal(',
  'string(',
  'int(',
  'size(',
  'has(',
  'calendar.is_business_day(',
  'calendar.next_business_day(',
  'calendar.previous_business_day(',
];

/** Completion from the published JSON Schema, the step-type catalog and the document itself. */
export function flowCompletion(schema: JsonSchema, stepTypes: StepTypeInfo[]) {
  const walker = new SchemaWalker(schema);
  return (cx: CompletionContext): CompletionResult | null => {
    const text = cx.state.doc.toString();
    const at = contextAt(text, cx.pos);
    switch (at.kind) {
      case 'expression':
        return expression(text, at.prefix, at.from, stepTypes, cx.explicit);
      case 'key': {
        if (at.prefix === '' && !cx.explicit) return null;
        const present = Object.keys(at.levels[at.levels.length - 1]?.siblings ?? {});
        const options: Completion[] = isStepWith(at.path, at.levels)
          ? stepInputs(at.levels, stepTypes, present)
          : walker.keys(walker.resolve(at.path, at.levels), present).map((k) => ({
              label: k.name,
              type: 'property',
              apply: `${k.name}: `,
              boost: k.required ? 1 : 0,
              ...(k.description ? { info: k.description } : {}),
            }));
        return options.length ? { from: at.from, options, validFor: /^\w*$/ } : null;
      }
      case 'value': {
        let values: Completion[];
        if (at.key === 'uses') values = stepTypes.map((t) => ({ label: `${t.name}@${t.version}`, type: 'class' }));
        else if (at.key === 'schema') values = [{ label: 'automatrpa/flow/v1', type: 'constant' }];
        else if (at.key === 'type') values = typeNames.map((t) => ({ label: t, type: 'type' }));
        else values = walker.values(walker.resolve(at.path, at.levels)).map((v) => ({ label: v, type: 'enum' }));
        return values.length ? { from: at.from, options: values, validFor: /^[\w.@/-]*$/ } : null;
      }
      default:
        return null;
    }
  };
}

function isStepWith(path: (string | '[]')[], levels: Level[]): boolean {
  return path[path.length - 1] === 'with' && levels.length >= 2 && 'uses' in (levels[levels.length - 2]?.siblings ?? {});
}

function stepInputs(levels: Level[], stepTypes: StepTypeInfo[], present: string[]): Completion[] {
  const uses = levels[levels.length - 2]?.siblings['uses'] ?? '';
  const t = stepTypes.find((s) => `${s.name}@${s.version}` === uses);
  if (!t) return [];
  return Object.entries(t.inputs)
    .filter(([name]) => !present.includes(name))
    .map(([name, spec]) => ({ label: name, type: 'property', detail: spec.type, apply: `${name}: `, boost: spec.required ? 1 : 0 }));
}

function expression(text: string, prefix: string, from: number, stepTypes: StepTypeInfo[], explicit: boolean): CompletionResult | null {
  const dot = prefix.lastIndexOf('.');
  const symbols = documentSymbols(text);
  if (dot < 0) {
    if (prefix === '' && !explicit) return null;
    return {
      from,
      options: [
        ...roots.map((r) => ({ label: r, type: 'variable' })),
        ...functions.map((f) => ({ label: f.replace('(', ''), apply: f, type: 'function' })),
      ],
      validFor: /^\w*$/,
    };
  }
  const head = prefix.slice(0, dot);
  const start = from + dot + 1;
  let options: Completion[] = [];
  if (head === 'params') options = symbols.params.map((p) => ({ label: p, type: 'variable' }));
  else if (head === 'steps') options = symbols.steps.map((s) => ({ label: s, type: 'variable' }));
  else if (/^steps\.\w+$/.test(head)) options = ['outputs', 'status'].map((p) => ({ label: p, type: 'property' }));
  else if (/^steps\.\w+\.outputs$/.test(head)) options = outputsOf(text, head.split('.')[1]!, stepTypes);
  else if (head === 'run') options = runFields.map((f) => ({ label: f, type: 'property' }));
  else if (head === 'iteration') options = [{ label: 'index', type: 'property' }];
  else if (head === 'calendar') options = ['is_business_day(', 'next_business_day(', 'previous_business_day('].map((f) => ({ label: f.replace('(', ''), apply: f, type: 'function' }));
  return options.length ? { from: start, options, validFor: /^\w*$/ } : null;
}

/** Outputs of the step with this id, from its step type manifest. */
function outputsOf(text: string, id: string, stepTypes: StepTypeInfo[]): Completion[] {
  const m = new RegExp(`id:\\s*${id}\\s*\\n\\s*uses:\\s*([\\w.@]+)`).exec(text);
  const t = m ? stepTypes.find((s) => `${s.name}@${s.version}` === m[1]) : undefined;
  return t ? Object.entries(t.outputs).map(([name, type]) => ({ label: name, type: 'property', detail: type })) : [];
}
