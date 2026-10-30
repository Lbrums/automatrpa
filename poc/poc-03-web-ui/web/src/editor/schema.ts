import type { Level, PathPart } from './context';

// Minimal JSON Schema walker for completion: properties, items, $ref, oneOf/anyOf/allOf, additionalProperties.
// It never reports errors; the core validator does (ADR-005).
export type JsonSchema = {
  $ref?: string;
  $defs?: Record<string, JsonSchema>;
  type?: string | string[];
  properties?: Record<string, JsonSchema>;
  additionalProperties?: boolean | JsonSchema;
  items?: JsonSchema;
  oneOf?: JsonSchema[];
  anyOf?: JsonSchema[];
  allOf?: JsonSchema[];
  enum?: unknown[];
  const?: unknown;
  description?: string;
  required?: string[];
};

export class SchemaWalker {
  constructor(private readonly root: JsonSchema) {}

  private deref(s: JsonSchema): JsonSchema {
    let cur = s;
    for (let guard = 0; cur.$ref && guard < 32; guard++) {
      const name = cur.$ref.replace('#/$defs/', '');
      cur = this.root.$defs?.[name] ?? {};
    }
    return cur;
  }

  /** All concrete alternatives of a schema node (oneOf/anyOf expanded, $ref resolved). */
  alternatives(s: JsonSchema): JsonSchema[] {
    const d = this.deref(s);
    const branches = d.oneOf ?? d.anyOf;
    if (branches) return branches.flatMap((b) => this.alternatives(b));
    if (d.allOf) return [d.allOf.reduce<JsonSchema>((acc, b) => ({ ...acc, ...this.deref(b), properties: { ...acc.properties, ...this.deref(b).properties } }), d)];
    return [d];
  }

  /** Schema nodes reached by a path; several when the path crosses a oneOf. */
  resolve(path: PathPart[], levels: Level[]): JsonSchema[] {
    let nodes = [this.root];
    // levels[0] is the root mapping; each key (plus a following '[]') opens the next mapping level.
    let level = 0;
    path.forEach((part, i) => {
      const next: JsonSchema[] = [];
      for (const n of nodes) {
        for (const alt of this.alternatives(n)) {
          if (part === '[]') {
            if (alt.items) next.push(alt.items);
          } else if (alt.properties?.[part]) {
            next.push(alt.properties[part]);
          } else if (typeof alt.additionalProperties === 'object') {
            next.push(alt.additionalProperties);
          }
        }
      }
      // Narrow a oneOf by the keys already written at that level (e.g. a node with "uses" is a step).
      const endsSegment = part === '[]' || path[i + 1] !== '[]';
      if (endsSegment) level++;
      const written = endsSegment ? levels[level] : undefined;
      nodes = written ? this.narrow(next, written) : next;
    });
    return nodes;
  }

  private narrow(nodes: JsonSchema[], level: Level): JsonSchema[] {
    const keys = Object.keys(level.siblings);
    const alts = nodes.flatMap((n) => this.alternatives(n));
    const matching = alts.filter((a) => keys.every((k) => a.properties?.[k] !== undefined));
    return matching.length > 0 ? matching : nodes;
  }

  /** Property names offered at a mapping level, minus those already present. */
  keys(nodes: JsonSchema[], present: string[]): { name: string; required: boolean; description?: string }[] {
    const seen = new Map<string, { name: string; required: boolean; description?: string }>();
    for (const n of nodes) {
      for (const alt of this.alternatives(n)) {
        for (const [name, prop] of Object.entries(alt.properties ?? {})) {
          if (present.includes(name) || seen.has(name)) continue;
          const description = this.deref(prop).description;
          seen.set(name, { name, required: alt.required?.includes(name) ?? false, ...(description ? { description } : {}) });
        }
      }
    }
    return [...seen.values()];
  }

  /** Enumerated values for a scalar position. */
  values(nodes: JsonSchema[]): string[] {
    const out = new Set<string>();
    for (const n of nodes)
      for (const alt of this.alternatives(n)) {
        alt.enum?.forEach((v) => out.add(String(v)));
        if (alt.const !== undefined) out.add(String(alt.const));
      }
    return [...out];
  }
}
