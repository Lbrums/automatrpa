// The code editor of the IDE (ADR-008, RF-025): CodeMirror 6 with YAML (and the CEL of ${{ }} marked), JSON and
// Python highlighting only. It never shows an error of its own: the diagnostics come from the core's single
// validator (CA-025.2) and are drawn here as they arrive. Styles CodeMirror injects carry the per-response CSP
// nonce (src/csp.ts).
import { autocompletion, completionKeymap } from '@codemirror/autocomplete';
import { defaultKeymap, history, historyKeymap } from '@codemirror/commands';
import { json } from '@codemirror/lang-json';
import { python } from '@codemirror/lang-python';
import { yaml } from '@codemirror/lang-yaml';
import { defaultHighlightStyle, syntaxHighlighting } from '@codemirror/language';
import { lintGutter, setDiagnostics, type Diagnostic } from '@codemirror/lint';
import { EditorState, type Extension } from '@codemirror/state';
import {
  Decoration,
  EditorView,
  MatchDecorator,
  ViewPlugin,
  keymap,
  lineNumbers,
  type DecorationSet,
  type ViewUpdate,
} from '@codemirror/view';
import { useEffect, useRef } from 'react';
import { getCspNonce } from '../csp';
import { flowCompletion, type FlowCatalog } from './flowCompletion';

export type { FlowCatalog } from './flowCompletion';

export type EditorLanguage = 'yaml' | 'json' | 'python';

/** A diagnostic of the core, placed by its line and column (1-based) when it has them. */
export interface EditorDiagnostic {
  code: string;
  message: string;
  line?: number | undefined;
  column?: number | undefined;
}

const expressionMark = Decoration.mark({ class: 'cm-expression' });
const expressions = new MatchDecorator({ regexp: /\$\{\{[^}]*\}\}/g, decoration: () => expressionMark });

/** Marks every ${{ }} of a flow as a CEL expression (ADR-005), so it reads apart from the YAML around it. */
const celExpressions = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet;
    constructor(view: EditorView) {
      this.decorations = expressions.createDeco(view);
    }
    update(update: ViewUpdate) {
      this.decorations = expressions.updateDeco(update, this.decorations);
    }
  },
  { decorations: (plugin) => plugin.decorations },
);

// @codemirror/lint draws its gutter markers and underlines with data: SVG images, which the img-src of the
// reference CSP refuses (ADR-008, CA-016.4). These rules win over its base theme and use plain CSS instead.
const lintWithoutImages = EditorView.theme({
  '.cm-lint-marker': { content: 'normal', borderRadius: '50%', boxSizing: 'border-box' },
  '.cm-lint-marker-error': { content: 'normal', backgroundColor: '#dc2626', border: '2px solid #991b1b' },
  '.cm-lint-marker-warning': { content: 'normal', backgroundColor: '#f59e0b', border: '2px solid #b45309' },
  '.cm-lint-marker-info': { content: 'normal', backgroundColor: '#93c5fd', border: '2px solid #1d4ed8' },
  '.cm-lintRange-error': { backgroundImage: 'none', textDecoration: 'underline wavy #dc2626' },
  '.cm-lintRange-warning': { backgroundImage: 'none', textDecoration: 'underline wavy #b45309' },
  '.cm-lintRange-info': { backgroundImage: 'none', textDecoration: 'underline wavy #1d4ed8' },
  '.cm-lintRange-hint': { backgroundImage: 'none', textDecoration: 'underline dotted #4338ca' },
});

function language(kind: EditorLanguage, catalog: FlowCatalog | undefined): Extension {
  if (kind === 'json') return json();
  if (kind === 'python') return python();
  return [
    yaml(),
    celExpressions,
    ...(catalog ? [autocompletion({ override: [flowCompletion(catalog)], icons: false })] : []),
  ];
}

/** Places the core's diagnostics in the document: a line that is not in it goes to the last line. */
export function placeDiagnostics(state: EditorState, diagnostics: readonly EditorDiagnostic[]): Diagnostic[] {
  return diagnostics.map((d) => {
    const lineNumber = Math.min(Math.max(d.line ?? 1, 1), state.doc.lines);
    const line = state.doc.line(lineNumber);
    const from = Math.min(line.from + Math.max((d.column ?? 1) - 1, 0), line.to);
    return { from, to: line.to, severity: 'error', message: `${d.message} (${d.code})`, source: d.code };
  });
}

export default function CodeEditor({
  value,
  onChange,
  label,
  language: kind,
  diagnostics,
  catalog,
}: {
  value: string;
  onChange: (value: string) => void;
  /** The accessible name of the editing area. */
  label: string;
  language: EditorLanguage;
  diagnostics?: readonly EditorDiagnostic[] | undefined;
  /** For a flow: where completion finds step types and their inputs (ADR-008). */
  catalog?: FlowCatalog | undefined;
}) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const changed = useRef(onChange);
  useEffect(() => {
    changed.current = onChange;
  }, [onChange]);

  useEffect(() => {
    if (!host.current) return undefined;
    const nonce = getCspNonce();
    const created = new EditorView({
      parent: host.current,
      state: EditorState.create({
        doc: value,
        extensions: [
          lineNumbers(),
          history(),
          // Tab is left to the browser, so the keyboard can leave the editor (RNF-013).
          keymap.of([...completionKeymap, ...defaultKeymap, ...historyKeymap]),
          syntaxHighlighting(defaultHighlightStyle),
          language(kind, catalog),
          lintGutter(),
          lintWithoutImages,
          EditorView.contentAttributes.of({ 'aria-label': label, spellcheck: 'false' }),
          EditorView.updateListener.of((update) => {
            if (update.docChanged) changed.current(update.state.doc.toString());
          }),
          ...(nonce ? [EditorView.cspNonce.of(nonce)] : []),
        ],
      }),
    });
    view.current = created;
    return () => {
      created.destroy();
      view.current = null;
    };
    // The editor is created once; later values come from the person typing in it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    const current = view.current;
    if (!current) return;
    current.dispatch(setDiagnostics(current.state, placeDiagnostics(current.state, diagnostics ?? [])));
  }, [diagnostics]);

  return <div ref={host} className="code-editor" />;
}
