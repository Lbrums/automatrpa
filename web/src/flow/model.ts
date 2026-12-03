// Reads the text of a flow file to draw it (steps, parameters, outputs). It is display only: it never says a
// flow is right or wrong, which is the answer of the core's single validator (ADR-008, CA-025.2). What it cannot
// read is left out of the drawing; the text itself stays on screen.
import { parser } from '@lezer/yaml';

export type Value = string | Value[] | { [key: string]: Value };

type Node = ReturnType<typeof parser.parse>['topNode'];

function children(node: Node): Node[] {
  const out: Node[] = [];
  for (let c = node.firstChild; c; c = c.nextSibling) if (c.name !== 'Comment') out.push(c);
  return out;
}

const VALUES = new Set([
  'BlockMapping',
  'FlowMapping',
  'BlockSequence',
  'FlowSequence',
  'Literal',
  'QuotedLiteral',
  'BlockLiteral',
]);

/** Depth limit: a hostile file does not exhaust the stack (T-09). */
const MAX_DEPTH = 40;

function value(node: Node, text: string, depth: number): Value {
  const source = () => text.slice(node.from, node.to);
  if (depth > MAX_DEPTH) return '';
  switch (node.name) {
    case 'BlockMapping':
    case 'FlowMapping': {
      const map = Object.create(null) as { [key: string]: Value };
      for (const pair of children(node)) {
        if (pair.name !== 'Pair') continue;
        const parts = children(pair);
        const key = parts.find((p) => p.name === 'Key');
        const name = key?.firstChild;
        if (!name) continue;
        const found = parts.find((p) => VALUES.has(p.name));
        map[String(value(name, text, depth + 1))] = found ? value(found, text, depth + 1) : '';
      }
      return map;
    }
    case 'BlockSequence':
    case 'FlowSequence': {
      const items: Value[] = [];
      for (const child of children(node)) {
        const inner = child.name === 'Item' ? children(child).find((c) => VALUES.has(c.name)) : child;
        if (inner && VALUES.has(inner.name)) items.push(value(inner, text, depth + 1));
        else if (child.name === 'Pair') {
          const key = child.firstChild?.firstChild;
          if (key) items.push(String(value(key, text, depth + 1)));
        }
      }
      return items;
    }
    case 'QuotedLiteral': {
      const raw = source();
      return raw.slice(1, -1);
    }
    case 'BlockLiteral':
      return source()
        .split('\n')
        .slice(1)
        .map((l) => l.trim())
        .join('\n');
    default:
      return source().trim();
  }
}

export function readYaml(text: string): Value {
  const stream = parser.parse(text).topNode;
  const document = children(stream).find((c) => c.name === 'Document');
  const root = document ? children(document).find((c) => VALUES.has(c.name)) : undefined;
  return root ? value(root, text, 0) : '';
}

export function asMap(v: Value | undefined): { [key: string]: Value } {
  return v !== undefined && typeof v === 'object' && !Array.isArray(v) ? v : {};
}
export function asList(v: Value | undefined): Value[] {
  return Array.isArray(v) ? v : [];
}
export function asText(v: Value | undefined): string {
  return typeof v === 'string' ? v : '';
}

/** A value on one line, to show it. */
export function show(v: Value): string {
  if (typeof v === 'string') return v;
  if (Array.isArray(v)) return `[${v.map(show).join(', ')}]`;
  return `{ ${Object.entries(v)
    .map(([k, x]) => `${k}: ${show(x)}`)
    .join(', ')} }`;
}

export type StepKind = 'step' | 'choose' | 'parallel' | 'foreach' | 'try' | 'stop' | 'flow';

export interface Branch {
  /** What leads into the branch: a condition of `choose`, or the part of a `try`. */
  label: { kind: 'when' | 'otherwise' | 'branch' | 'items' | 'try' | 'catch'; text: string };
  steps: FlowStep[];
}

export interface FlowStep {
  id: string;
  kind: StepKind;
  /** The step type or the subflow it calls. */
  uses: string;
  properties: [string, string][];
  credentials: [string, string][];
  branches: Branch[];
}

export interface FlowModel {
  description: string;
  params: { name: string; type: string; required: boolean; fallback: string; description: string }[];
  variables: { name: string; type: string; fallback: string }[];
  outputs: [string, string][];
  steps: FlowStep[];
  finallySteps: FlowStep[];
}

const KINDS = ['choose', 'parallel', 'foreach', 'try', 'stop', 'flow'] as const;

function flatten(map: { [key: string]: Value }, skip: readonly string[], prefix = ''): [string, string][] {
  return Object.entries(map)
    .filter(([k]) => !skip.includes(k))
    .map(([k, v]) => [`${prefix}${k}`, show(v)]);
}

/** A sequence of steps, or a body that holds one under `steps`. */
function sequence(v: Value | undefined, depth: number): FlowStep[] {
  const list = Array.isArray(v) ? v : asList(asMap(v).steps);
  if (depth > MAX_DEPTH) return [];
  return list.map((item) => step(asMap(item), depth + 1)).filter((s) => s.id !== '');
}

function step(map: { [key: string]: Value }, depth: number): FlowStep {
  const kind: StepKind = KINDS.find((k) => k in map) ?? 'step';
  const base: FlowStep = {
    id: asText(map.id),
    kind,
    uses: kind === 'flow' ? asText(map.flow) : asText(map.uses),
    properties: [],
    credentials: flatten(asMap(map.credentials), []),
    branches: [],
  };
  const body = asMap(map[kind]);
  switch (kind) {
    case 'choose':
      base.branches = asList(map.choose).map((item) => {
        const b = asMap(item);
        return 'otherwise' in b
          ? { label: { kind: 'otherwise', text: '' }, steps: sequence(b.otherwise, depth) }
          : { label: { kind: 'when', text: asText(b.when) }, steps: sequence(b.steps, depth) };
      });
      break;
    case 'parallel':
      base.properties = flatten(body, ['branches']);
      base.branches = asList(body.branches).map((b, i) => ({
        label: { kind: 'branch', text: String(i + 1) },
        steps: sequence(asMap(b).steps, depth),
      }));
      break;
    case 'foreach':
      base.properties = flatten(body, ['steps']);
      base.branches = [
        { label: { kind: 'items', text: asText(body.items) }, steps: sequence(body.steps, depth) },
      ];
      break;
    case 'try':
      base.properties = flatten(body, ['steps', 'catch']);
      base.branches = [
        { label: { kind: 'try', text: '' }, steps: sequence(body.steps, depth) },
        { label: { kind: 'catch', text: '' }, steps: sequence(body.catch, depth) },
      ];
      break;
    case 'stop':
      base.properties = flatten(body, []);
      break;
    default:
      base.properties = [
        ...flatten(asMap(map.with), [], 'with.'),
        ...flatten(map, ['id', 'uses', 'flow', 'with', 'credentials']),
      ];
  }
  return base;
}

export function readFlow(text: string): FlowModel {
  const root = asMap(readYaml(text));
  return {
    description: asText(root.description),
    params: Object.entries(asMap(root.params)).map(([name, v]) => {
      const p = asMap(v);
      return {
        name,
        type: asText(p.type),
        required: asText(p.required) === 'true',
        fallback: p.default === undefined ? '' : show(p.default),
        description: asText(p.description),
      };
    }),
    variables: Object.entries(asMap(asMap(root.state).variables)).map(([name, v]) => {
      const x = asMap(v);
      return { name, type: asText(x.type), fallback: x.default === undefined ? '' : show(x.default) };
    }),
    outputs: flatten(asMap(root.outputs), []),
    steps: sequence(root.steps, 0),
    finallySteps: sequence(root.finally, 0),
  };
}

/** Every step of a flow, outer before inner, with how deep it is. */
export function allSteps(steps: readonly FlowStep[], depth = 0): { step: FlowStep; depth: number }[] {
  return steps.flatMap((s) => [
    { step: s, depth },
    ...s.branches.flatMap((b) => allSteps(b.steps, depth + 1)),
  ]);
}
