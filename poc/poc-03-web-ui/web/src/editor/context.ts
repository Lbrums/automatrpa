// Where the cursor is in a flow file, computed from the text alone so it works on incomplete documents.
// The editor uses it for completion only; errors always come from the core validator (ADR-005, CA-025.2).

export type PathPart = string | '[]';

export interface Level {
  /** Keys already present at this mapping level, with their scalar values ('' when nested). */
  siblings: Record<string, string>;
}

export type CursorContext =
  | { kind: 'key'; path: PathPart[]; prefix: string; from: number; levels: Level[] }
  | { kind: 'value'; path: PathPart[]; key: string; prefix: string; from: number; levels: Level[] }
  | { kind: 'expression'; prefix: string; from: number }
  | { kind: 'none' };

interface LineInfo {
  keyCol: number; // column where the key (or item content) starts
  dashBeforeKey: boolean; // "- key:" starts a sequence item at keyCol - 2
  key: string | null;
  value: string;
  blank: boolean;
}

const lineRe = /^( *)((?:- +)*)([A-Za-z_][\w-]*)?(:)?(.*)$/;

function info(line: string): LineInfo {
  const trimmed = line.trimStart();
  if (trimmed === '' || trimmed.startsWith('#')) return { keyCol: 0, dashBeforeKey: false, key: null, value: '', blank: true };
  const m = lineRe.exec(line)!;
  const lead = m[1]!.length;
  const dashes = m[2]!;
  const keyCol = lead + dashes.length;
  const key = m[3] !== undefined && m[4] === ':' ? m[3] : null;
  return { keyCol, dashBeforeKey: dashes.length > 0, key, value: key ? m[5]!.trim() : '', blank: false };
}

/** Walks up from line `i` (exclusive) to find the siblings and the parent path of content at column `col`. */
function scopeOf(lines: LineInfo[], i: number, col: number, startsItem: boolean): { path: PathPart[]; levels: Level[] } {
  const siblings: Record<string, string> = {};
  let threshold = col;
  let inItem = startsItem;
  let j = i - 1;
  if (!startsItem) {
    for (; j >= 0; j--) {
      const l = lines[j]!;
      if (l.blank || l.keyCol > col) continue;
      if (l.keyCol < col) break;
      if (l.key) siblings[l.key] = l.value;
      if (l.dashBeforeKey) {
        inItem = true;
        j--;
        break;
      }
    }
  } else {
    // A new item: siblings above belong to the previous items.
    j = i - 1;
  }
  if (inItem) threshold = col - 2;
  for (; j >= 0; j--) {
    const l = lines[j]!;
    if (l.blank || l.keyCol >= threshold) continue;
    if (!l.key) break;
    const up = scopeOf(lines, j, l.keyCol, l.dashBeforeKey);
    return {
      path: [...up.path, l.key, ...(inItem ? (['[]'] as const) : [])],
      levels: [...up.levels, { siblings }],
    };
  }
  return { path: inItem ? ['[]'] : [], levels: [{ siblings }] };
}

export function contextAt(text: string, pos: number): CursorContext {
  const before = text.slice(0, pos);
  // Inside an unterminated ${{ (not the $${{ escape) on this value: expression completion.
  const open = before.lastIndexOf('${{');
  if (open >= 0 && before[open - 1] !== '$' && !before.slice(open).includes('}}')) {
    const m = /[\w.]*$/.exec(before)!;
    return { kind: 'expression', prefix: m[0], from: pos - m[0].length };
  }
  const allLines = before.split('\n');
  const current = allLines[allLines.length - 1]!;
  const lineStart = pos - current.length;
  const lines = allLines.map(info);
  const cur = lines[lines.length - 1]!;

  const keyOnly = /^( *)((?:- +)*)([A-Za-z_][\w-]*)?$/.exec(current);
  if (keyOnly) {
    const col = keyOnly[1]!.length + keyOnly[2]!.length;
    const prefix = keyOnly[3] ?? '';
    const { path, levels } = scopeOf(lines, lines.length - 1, col, keyOnly[2]!.length > 0);
    return { kind: 'key', path, prefix, from: lineStart + col, levels };
  }
  const keyValue = /^( *)((?:- +)*)([A-Za-z_][\w-]*): *([^\s#]*)$/.exec(current);
  if (keyValue && cur.key) {
    const prefix = keyValue[4]!;
    const { path, levels } = scopeOf(lines, lines.length - 1, cur.keyCol, cur.dashBeforeKey);
    return { kind: 'value', path: [...path, cur.key], key: cur.key, prefix, from: pos - prefix.length, levels };
  }
  return { kind: 'none' };
}

/** Top-level `params:` names and every step `id:` in the document, for expression completion. */
export function documentSymbols(text: string): { params: string[]; steps: string[] } {
  const lines = text.split('\n');
  const params: string[] = [];
  const steps: string[] = [];
  let inParams = false;
  for (const line of lines) {
    if (/^params:\s*$/.test(line)) {
      inParams = true;
      continue;
    }
    if (inParams) {
      const m = /^ {2}([a-z][a-z0-9_]*):/.exec(line);
      if (m) params.push(m[1]!);
      else if (/^\S/.test(line)) inParams = false;
    }
    const id = /^ +(?:- +)*id:\s*([a-z][a-z0-9_]*)\s*$/.exec(line);
    if (id) steps.push(id[1]!);
  }
  return { params, steps };
}
