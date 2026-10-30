import { linter, type Diagnostic as CmDiagnostic } from '@codemirror/lint';
import type { Text } from '@codemirror/state';
import { api, type Diagnostic } from '../api/client';

export type ValidationState =
  | { status: 'validating' }
  | { status: 'done'; diagnostics: Diagnostic[]; elapsedMs: number; seq: number }
  | { status: 'unavailable' };

/** Converts a 1-based line and column from the validator into a document offset. */
export function offsetOf(doc: Text, line: number, column: number): number {
  const l = doc.line(Math.min(Math.max(line, 1), doc.lines));
  return Math.min(l.from + Math.max(column - 1, 0), l.to);
}

/**
 * Diagnostics always come from the core validator through the API (ADR-005 option I, ADR-008):
 * the editor shows exactly what publication would report (CA-025.2). Requests are debounced by the
 * linter and a newer edit aborts the older request.
 */
export function remoteDiagnostics(opts: { file: () => string; mode: () => 'local' | 'publish'; onState: (s: ValidationState) => void; delay?: number }) {
  let inflight: AbortController | null = null;
  let seq = 0;
  return linter(
    async (view) => {
      inflight?.abort();
      const ctl = new AbortController();
      inflight = ctl;
      opts.onState({ status: 'validating' });
      const started = performance.now();
      try {
        const r = await api.POST('/api/v0/flows/validate', {
          body: { content: view.state.doc.toString(), file: opts.file(), mode: opts.mode() },
          signal: ctl.signal,
        });
        if (!r.data) throw new Error(String(r.response.status));
        const elapsedMs = performance.now() - started;
        opts.onState({ status: 'done', diagnostics: r.data, elapsedMs, seq: ++seq });
        const doc = view.state.doc;
        return r.data.map<CmDiagnostic>((d) => {
          const from = offsetOf(doc, d.line, d.column);
          const lineEnd = doc.lineAt(from).to;
          return { from, to: Math.max(from, lineEnd), severity: 'error', source: d.code, message: `${d.code} ${d.message}` };
        });
      } catch {
        if (ctl.signal.aborted) return [];
        opts.onState({ status: 'unavailable' });
        return [];
      }
    },
    { delay: opts.delay ?? 300 },
  );
}
