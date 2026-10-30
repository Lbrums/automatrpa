import { useCallback, useMemo, useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { FormattedDate, FormattedMessage, useIntl } from 'react-intl';
import { Button, type Key, Label, ListBox, ListBoxItem, Popover, Radio, RadioGroup, Select, SelectValue, Tab, TabList, TabPanel, Tabs } from 'react-aria-components';
import { yaml } from '@codemirror/lang-yaml';
import { python } from '@codemirror/lang-python';
import { autocompletion } from '@codemirror/autocomplete';
import type { EditorView } from '@codemirror/view';
import { api, unwrap } from '../api/client';
import { CodeEditor, DiffView } from '../editor/CodeEditor';
import { celHighlight } from '../editor/cel';
import { flowCompletion, type StepTypeInfo } from '../editor/completion';
import { offsetOf, remoteDiagnostics, type ValidationState } from '../editor/diagnostics';
import type { JsonSchema } from '../editor/schema';
import { Loading, LoadError } from './common';

const pythonStep = `"""Example step (PoC): reads a CSV file and returns the row count."""
from automatrpa_sdk import step, Context


@step(name="files.count_rows", version="1.0.0")
def run(ctx: Context, path: str) -> dict:
    rows = ctx.files.read_csv(path)
    ctx.log.info("read %d rows", len(rows))
    return {"count": len(rows)}
`;

export default function IdePage() {
  const intl = useIntl();
  const setup = useQuery({
    queryKey: ['ide-setup'],
    queryFn: async () => {
      const [schema, stepTypes, samples] = await Promise.all([
        api.GET('/api/v0/schemas/flow/v1', { parseAs: 'text' }),
        api.GET('/api/v0/step-types', { parseAs: 'text' }),
        api.GET('/api/v0/samples'),
      ]);
      return {
        schema: JSON.parse(unwrap(schema) as string) as JsonSchema,
        stepTypes: JSON.parse(unwrap(stepTypes) as string) as StepTypeInfo[],
        samples: unwrap(samples),
      };
    },
    staleTime: Infinity,
  });
  if (setup.isPending) return <Loading />;
  if (setup.isError) return <LoadError error={setup.error} />;
  return (
    <section aria-labelledby="ide-title">
      <h1 id="ide-title">
        <FormattedMessage id="ide.title" />
      </h1>
      <p className="hint">
        <FormattedMessage id="ide.keyboard" />
      </p>
      <Tabs>
        <TabList aria-label={intl.formatMessage({ id: 'ide.title' })}>
          <Tab id="flow">
            <FormattedMessage id="ide.tab.editor" />
          </Tab>
          <Tab id="step">
            <FormattedMessage id="ide.tab.step" />
          </Tab>
          <Tab id="diff">
            <FormattedMessage id="ide.tab.diff" />
          </Tab>
        </TabList>
        <TabPanel id="flow">
          <FlowEditor schema={setup.data.schema} stepTypes={setup.data.stepTypes} samples={setup.data.samples} />
        </TabPanel>
        <TabPanel id="step">
          <CodeEditor value={pythonStep} label={intl.formatMessage({ id: 'ide.step.label' })} extensions={python()} />
        </TabPanel>
        <TabPanel id="diff">
          <Versions />
        </TabPanel>
      </Tabs>
    </section>
  );
}

function FlowEditor({ schema, stepTypes, samples }: { schema: JsonSchema; stepTypes: StepTypeInfo[]; samples: { group: string; file: string }[] }) {
  const intl = useIntl();
  // ?sample=group/file opens a given sample (used by the end-to-end tests).
  const initial = new URLSearchParams(location.search).get('sample') ?? 'valid/calendar_and_time.flow.yaml';
  const [selected, setSelected] = useState<Key>(initial);
  const [mode, setMode] = useState<'local' | 'publish'>('local');
  const [validation, setValidation] = useState<ValidationState>({ status: 'validating' });
  const view = useRef<EditorView | null>(null);
  const file = String(selected).split('/')[1] ?? '';

  const content = useQuery({
    queryKey: ['sample', selected],
    queryFn: async () => {
      const [group, name] = String(selected).split('/') as [string, string];
      const text = unwrap(await api.GET('/api/v0/samples/{group}/{file}', { params: { path: { group, file: name } }, parseAs: 'text' })) as string;
      // Samples declare how they are validated in a "# mode:" header (PoC-02 convention).
      setMode(/^# mode: publish/m.test(text) ? 'publish' : 'local');
      return text;
    },
  });

  const extensions = useMemo(
    () => [
      yaml(),
      celHighlight,
      autocompletion({ override: [flowCompletion(schema, stepTypes)], activateOnTyping: true }),
      remoteDiagnostics({ file: () => file, mode: () => mode, onState: setValidation }),
    ],
    // The editor is recreated when the file or the mode changes (its key), so these are fixed per editor.
    [schema, stepTypes, file, mode],
  );

  const goTo = useCallback((line: number, column: number) => {
    const v = view.current;
    if (!v) return;
    const pos = offsetOf(v.state.doc, line, column);
    v.dispatch({ selection: { anchor: pos }, scrollIntoView: true });
    v.focus();
  }, []);

  return (
    <div className="ide">
      <div className="toolbar">
        <Select selectedKey={selected} onSelectionChange={(k) => k !== null && setSelected(k)}>
          <Label>
            <FormattedMessage id="ide.sample" />
          </Label>
          <Button>
            <SelectValue />
          </Button>
          <Popover>
            <ListBox items={samples.map((s) => ({ id: `${s.group}/${s.file}`, ...s }))}>
              {(s) => (
                <ListBoxItem id={s.id} textValue={s.id}>
                  <span data-content="user">{s.id}</span>
                </ListBoxItem>
              )}
            </ListBox>
          </Popover>
        </Select>
        <RadioGroup value={mode} onChange={(v) => setMode(v as 'local' | 'publish')} orientation="horizontal">
          <Label>
            <FormattedMessage id="ide.mode" />
          </Label>
          <Radio value="local">
            <FormattedMessage id="ide.mode.local" />
          </Radio>
          <Radio value="publish">
            <FormattedMessage id="ide.mode.publish" />
          </Radio>
        </RadioGroup>
      </div>
      {content.isPending ? (
        <Loading />
      ) : content.isError ? (
        <LoadError error={content.error} />
      ) : (
        <CodeEditor
          key={`${String(selected)}:${mode}`}
          value={content.data}
          label={intl.formatMessage({ id: 'ide.editor.label' }, { file })}
          extensions={extensions}
          onView={(v) => (view.current = v)}
          testId="flow-editor"
        />
      )}
      <Problems state={validation} onGoTo={goTo} />
    </div>
  );
}

function Problems({ state, onGoTo }: { state: ValidationState; onGoTo: (line: number, column: number) => void }) {
  const intl = useIntl();
  return (
    <section aria-labelledby="problems-title" className="problems">
      <h2 id="problems-title">
        <FormattedMessage id="ide.problems" />
      </h2>
      {/* Summary announced politely to screen readers after each validation. */}
      <p role="status" data-testid="problems-status" data-state={state.status} data-elapsed={state.status === 'done' ? Math.round(state.elapsedMs) : undefined} data-seq={state.status === 'done' ? state.seq : undefined}>
        {state.status === 'validating' ? (
          <FormattedMessage id="ide.problems.validating" />
        ) : state.status === 'unavailable' ? (
          <FormattedMessage id="ide.problems.unavailable" />
        ) : state.diagnostics.length === 0 ? (
          <FormattedMessage id="ide.problems.none" />
        ) : (
          <FormattedMessage id="ide.problems.count" values={{ count: state.diagnostics.length }} />
        )}
      </p>
      {state.status === 'done' && state.diagnostics.length > 0 && (
        <table className="grid" data-testid="problems">
          <thead>
            <tr>
              <th scope="col">
                <FormattedMessage id="ide.problems.col.code" />
              </th>
              <th scope="col">
                <FormattedMessage id="ide.problems.col.location" />
              </th>
              <th scope="col">
                <FormattedMessage id="ide.problems.col.message" />
              </th>
            </tr>
          </thead>
          <tbody>
            {state.diagnostics.map((d, i) => (
              <tr key={i} data-code={d.code} data-line={d.line} data-column={d.column} data-path={d.path} data-file={d.file}>
                <td>
                  <span data-content="user">{d.code}</span>
                </td>
                <td>
                  <Button
                    className="link"
                    onPress={() => onGoTo(d.line, d.column)}
                    aria-label={intl.formatMessage({ id: 'ide.problems.goto' }, { line: d.line, column: d.column })}
                  >
                    <FormattedMessage id="ide.problems.location" values={{ line: d.line, column: d.column }} />
                  </Button>
                </td>
                <td>
                  {/* Validator messages are in English in the PoC; the product externalizes them too (RNF-017). */}
                  <span data-content="user">{d.message}</span>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}

function Versions() {
  const intl = useIntl();
  const versions = useQuery({
    queryKey: ['versions'],
    queryFn: async () => unwrap(await api.GET('/api/v0/flows/{id}/versions', { params: { path: { id: 'calendar_and_time' } } })),
  });
  const language = useMemo(() => [yaml(), celHighlight], []);
  if (versions.isPending) return <Loading />;
  if (versions.isError) return <LoadError error={versions.error} />;
  const [a, b] = versions.data as [(typeof versions.data)[0], (typeof versions.data)[0]];
  return (
    <>
      <div className="diff-head">
        <span>
          <FormattedMessage id="ide.diff.a" values={{ n: a.version, at: <FormattedDate value={a.saved_at} dateStyle="short" timeStyle="short" /> }} />
        </span>
        <span>
          <FormattedMessage id="ide.diff.a" values={{ n: b.version, at: <FormattedDate value={b.saved_at} dateStyle="short" timeStyle="short" /> }} />
        </span>
      </div>
      <DiffView
        a={a.content}
        b={b.content}
        language={language}
        labelA={intl.formatMessage({ id: 'ide.diff.a' }, { n: a.version, at: a.saved_at })}
        labelB={intl.formatMessage({ id: 'ide.diff.a' }, { n: b.version, at: b.saved_at })}
      />
    </>
  );
}
