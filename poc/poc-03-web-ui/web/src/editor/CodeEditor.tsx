import { useEffect, useRef } from 'react';
import { basicSetup } from 'codemirror';
import { EditorView, keymap } from '@codemirror/view';
import { EditorState, type Extension } from '@codemirror/state';
import { indentWithTab } from '@codemirror/commands';
import { MergeView } from '@codemirror/merge';

/** The style nonce, when the host runs with one (CSP style-src 'nonce-…'); null when no nonce is needed. */
export function cspNonce(): Extension {
  const n = document.querySelector<HTMLMetaElement>('meta[name="csp-nonce"]')?.content;
  return n ? EditorView.cspNonce.of(n) : [];
}

export function editorBase(label: string): Extension {
  return [
    basicSetup,
    keymap.of([indentWithTab]),
    // The editing surface needs an accessible name; Esc then Tab leaves the editor (WCAG 2.1.2, no keyboard trap).
    // An explicit tabindex also makes the scrollable editor recognizably focusable (axe scrollable-region-focusable).
    EditorView.contentAttributes.of({ 'aria-label': label, tabindex: '0' }),
    cspNonce(),
  ];
}

export function CodeEditor(props: { value: string; extensions: Extension; label: string; onView?: (v: EditorView) => void; testId?: string }) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const { onView } = props;

  useEffect(() => {
    const v = new EditorView({ parent: host.current!, state: EditorState.create({ doc: props.value, extensions: [editorBase(props.label), props.extensions] }) });
    view.current = v;
    onView?.(v);
    return () => v.destroy();
    // The editor is created once per mount; content changes go through setDoc below.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    const v = view.current;
    if (v && v.state.doc.toString() !== props.value) v.dispatch({ changes: { from: 0, to: v.state.doc.length, insert: props.value } });
  }, [props.value]);

  return <div ref={host} className="editor" data-testid={props.testId} data-content="user" />;
}

export function DiffView(props: { a: string; b: string; labelA: string; labelB: string; language: Extension }) {
  const host = useRef<HTMLDivElement>(null);
  useEffect(() => {
    // Read-only but still focusable, so keyboard users can scroll, select and copy (WCAG 2.1.1).
    const ro = [EditorState.readOnly.of(true)];
    const mv = new MergeView({
      parent: host.current!,
      a: { doc: props.a, extensions: [editorBase(props.labelA), ro, props.language] },
      b: { doc: props.b, extensions: [editorBase(props.labelB), ro, props.language] },
    });
    return () => mv.destroy();
  }, [props.a, props.b, props.labelA, props.labelB, props.language]);
  return <div ref={host} className="diff" data-content="user" />;
}
