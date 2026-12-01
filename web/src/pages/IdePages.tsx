// The web IDE (RF-025, ADR-008): write a flow or a step type in the browser, see the diagnostics of the core's
// single validator as you type (CA-025.2), save versions, run the whole flow or one step alone in the development
// environment (CA-025.3, CA-025.4) and see the run's files, its screenshots among them (CA-025.5). Nothing here
// validates on its own: every error shown is the API's.
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { lazy, Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { Button, Form, Link, Radio, RadioGroup, Label } from 'react-aria-components';
import { unwrap, type Schemas } from '../api/client';
import { flowQuery, foldersQuery, queryKeys, runQuery } from '../api/queries';
import { useServices } from '../app/context';
import { navigate, paths } from '../app/router';
import { ErrorView, FormError, Loading, StateBadge } from '../components/common';
import { SelectField, TextAreaInput, TextInput } from '../components/forms';
import { PageBar } from '../components/PageBar';
import type { EditorDiagnostic, FlowCatalog } from '../ide/CodeEditor';
import { zip } from '../ide/zip';
import { useT } from '../i18n/I18n';
import { ArtifactsSection, useRunArtifacts } from './RunDetailPage';

const CodeEditor = lazy(() => import('../ide/CodeEditor'));
// The diagram reads the file in the browser to draw it; its diagnostics are still only the core's (ADR-008).
const FlowStudio = lazy(() => import('../flow/EditorStudio'));

/** The IDE works in the development environment only (DEC-25, CA-025.3). */
const ENVIRONMENT = 'development' as const;
const VALIDATE_DELAY_MS = 400;
const FINAL_RUN_STATES = new Set<Schemas['RunState']>(['succeeded', 'failed', 'cancelled', 'expired']);

export const NEW_FLOW_TEMPLATE = `schema: automatrpa/flow/v1
id: new_flow
steps:
  - id: first
    uses: std.http.get_json@1.0.0
    with:
      url: https://example.test/data
`;

export const NEW_MANIFEST_TEMPLATE = `{
  "manifest_version": 1,
  "name": "custom.new_step",
  "version": "1.0.0",
  "contract_version": 1,
  "runtime": { "language": "python", "version": "3.12" },
  "entry_point": { "path": "main.py" },
  "inputs": { "name": { "type": "string", "required": true } },
  "outputs": { "greeting": { "type": "string" } }
}
`;

export const NEW_STEP_TEMPLATE = `from automatrpa.step import main


def handle(ctx):
    return {"greeting": "Olá, " + ctx.inputs["name"]}


main(handle)
`;

/** The core's diagnostics of the text, asked again a moment after each change; stale answers are dropped. */
function useFlowDiagnostics(content: string, fileName: string) {
  const { client } = useServices();
  const [result, setResult] = useState<Schemas['ValidationResult'] | undefined>(undefined);
  const [error, setError] = useState<unknown>(null);
  const sequence = useRef(0);
  useEffect(() => {
    const mine = ++sequence.current;
    const timer = window.setTimeout(() => {
      void (async () => {
        try {
          const answer = unwrap(
            await client.POST('/flows/validate', {
              body: { environment: ENVIRONMENT, fileName, content },
            }),
          );
          if (mine === sequence.current) {
            setResult(answer);
            setError(null);
          }
        } catch (caught) {
          if (mine === sequence.current) setError(caught);
        }
      })();
    }, VALIDATE_DELAY_MS);
    return () => window.clearTimeout(timer);
  }, [client, content, fileName]);
  return { result, error, current: result !== undefined };
}

/** The catalog of the development environment, read through the API when completion first needs it. */
function useFlowCatalog(): FlowCatalog {
  const { client } = useServices();
  const queryClient = useQueryClient();
  return useMemo<FlowCatalog>(() => {
    const list = () =>
      queryClient.fetchQuery({
        queryKey: ['ideStepTypes'],
        queryFn: async () =>
          unwrap(await client.GET('/step-types', { params: { query: { environment: ENVIRONMENT } } })),
        staleTime: 60_000,
      });
    return {
      stepTypes: async () =>
        (await list()).items.flatMap((t) =>
          t.versions.map((v) => ({ uses: `${t.name}@${v.version}`, description: t.description })),
        ),
      inputs: async (uses) => {
        const at = uses.lastIndexOf('@');
        const type = (await list()).items.find((t) => t.name === uses.slice(0, at));
        const version = type?.versions.find((v) => v.version === uses.slice(at + 1));
        if (!version) return [];
        const published = await queryClient.fetchQuery({
          queryKey: ['ideStepTypeVersion', version.id],
          queryFn: async () =>
            unwrap(
              await client.GET('/step-type-versions/{versionId}', {
                params: { path: { versionId: version.id } },
              }),
            ),
          staleTime: Infinity,
        });
        const declared = (
          published.manifest as { inputs?: Record<string, { type?: unknown; required?: unknown }> }
        ).inputs;
        return Object.entries(declared ?? {}).map(([name, input]) => ({
          name,
          type: typeof input.type === 'string' ? input.type : '',
          required: input.required === true,
        }));
      },
    };
  }, [client, queryClient]);
}

function toEditor(diagnostics: readonly Schemas['Diagnostic'][]): EditorDiagnostic[] {
  return diagnostics.map((d) => ({ code: d.code, message: d.message, line: d.line, column: d.column }));
}

/** The diagnostics as a list of text the screen reader can reach, under the editor. */
function DiagnosticsList({
  result,
  error,
}: {
  result: Schemas['ValidationResult'] | undefined;
  error: unknown;
}) {
  const t = useT();
  return (
    <section aria-labelledby="ide-diagnostics" className="ide-diagnostics">
      <h2 id="ide-diagnostics">{t('ide.diagnostics')}</h2>
      <FormError error={error} />
      {result === undefined ? (
        <p className="muted" role="status">
          {t('ide.validating')}
        </p>
      ) : result.valid ? (
        <p role="status">{t('ide.valid')}</p>
      ) : (
        <ul aria-label={t('ide.diagnostics')}>
          {result.diagnostics.map((d, i) => (
            <li key={`${d.code}-${d.line ?? 0}-${d.column ?? 0}-${i}`}>
              {d.line !== undefined ? (
                <span className="muted">{t('ide.position', { line: d.line, column: d.column ?? 1 })} </span>
              ) : null}
              {d.message} <span className="muted">({d.code})</span>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

/** The run started from the IDE, followed until it ends, with its files (CA-025.5). */
function LastRun({ runId }: { runId: string }) {
  const t = useT();
  const { client } = useServices();
  const run = useQuery({
    ...runQuery(client, runId),
    refetchInterval: (query) =>
      query.state.data && FINAL_RUN_STATES.has(query.state.data.state) ? false : 2000,
  });
  const artifacts = useRunArtifacts(runId);
  const ended = run.data !== undefined && FINAL_RUN_STATES.has(run.data.state);
  const { refetch } = artifacts;
  useEffect(() => {
    if (ended) void refetch();
  }, [ended, refetch]);
  return (
    <section aria-labelledby="ide-last-run">
      <h2 id="ide-last-run">{t('ide.lastRun')}</h2>
      {run.data ? (
        <p>
          <Link href={paths.run(runId)}>{t('ide.openRun')}</Link>{' '}
          <StateBadge kind="run" state={run.data.state} />
          {run.data.isolatedStep ? (
            <span className="muted"> {t('ide.isolatedStep', { step: run.data.isolatedStep })}</span>
          ) : null}
        </p>
      ) : (
        <Loading />
      )}
      <ArtifactsSection runId={runId} query={artifacts} />
    </section>
  );
}

function parseObject(text: string): Record<string, unknown> | undefined {
  try {
    const value: unknown = JSON.parse(text);
    return value !== null && typeof value === 'object' && !Array.isArray(value)
      ? (value as Record<string, unknown>)
      : undefined;
  } catch {
    return undefined;
  }
}

interface StepRequest {
  step: string;
  inputs?: Record<string, unknown>;
  fromStepRun?: string;
}

/** Runs the saved version: the whole flow, or one step alone with inputs given or captured. */
function RunPanel({
  flow,
  version,
  onStarted,
}: {
  flow: Schemas['Flow'];
  version: number;
  onStarted: (runId: string) => void;
}) {
  const t = useT();
  const { client } = useServices();
  const [parameters, setParameters] = useState('{}');
  const [step, setStep] = useState('');
  const [source, setSource] = useState<'inputs' | 'captured'>('inputs');
  const [inputs, setInputs] = useState('{}');
  const [fromStepRun, setFromStepRun] = useState('');
  const [notObject, setNotObject] = useState(false);

  const runFlow = useMutation({
    mutationFn: async (given: Record<string, unknown>) =>
      unwrap(
        await client.POST('/runs', {
          body: { flow: { id: flow.id }, version, parameters: given },
          params: { header: {} },
        }),
      ),
    onSuccess: (run) => onStarted(run.id),
  });
  const runStep = useMutation({
    mutationFn: async (body: StepRequest) =>
      unwrap(await client.POST('/step-executions', { body: stepBody(body) })),
    onSuccess: (run) => onStarted(run.id),
  });

  function stepBody(b: StepRequest) {
    return {
      flow: { id: flow.id },
      version,
      step: b.step,
      ...(b.inputs ? { inputs: b.inputs } : {}),
      ...(b.fromStepRun ? { fromStepRun: b.fromStepRun } : {}),
    };
  }

  return (
    <section aria-labelledby="ide-run" className="ide-run">
      <h2 id="ide-run">{t('ide.run.heading', { number: version })}</h2>
      <Form
        className="form-grid"
        onSubmit={(e) => {
          e.preventDefault();
          const given = parseObject(parameters);
          setNotObject(given === undefined);
          if (given) runFlow.mutate(given);
        }}
      >
        <TextAreaInput label={t('ide.run.parameters')} value={parameters} onChange={setParameters} rows={3} />
        <Button type="submit" isDisabled={runFlow.isPending}>
          {t('ide.run.flow')}
        </Button>
        <FormError error={runFlow.error} />
      </Form>
      <Form
        className="form-grid"
        onSubmit={(e) => {
          e.preventDefault();
          if (source === 'captured') {
            runStep.mutate({ step, fromStepRun });
            return;
          }
          const given = parseObject(inputs);
          setNotObject(given === undefined);
          if (given) runStep.mutate({ step, inputs: given });
        }}
      >
        <TextInput label={t('ide.run.step')} value={step} onChange={setStep} isRequired maxLength={64} />
        <RadioGroup value={source} onChange={(v) => setSource(v === 'captured' ? 'captured' : 'inputs')}>
          <Label>{t('ide.run.source')}</Label>
          <Radio value="inputs">
            <span className="box" aria-hidden="true" />
            {t('ide.run.sourceInputs')}
          </Radio>
          <Radio value="captured">
            <span className="box" aria-hidden="true" />
            {t('ide.run.sourceCaptured')}
          </Radio>
        </RadioGroup>
        {source === 'inputs' ? (
          <TextAreaInput label={t('ide.run.inputs')} value={inputs} onChange={setInputs} rows={3} />
        ) : (
          <TextInput
            label={t('ide.run.fromStepRun')}
            value={fromStepRun}
            onChange={setFromStepRun}
            isRequired
            maxLength={36}
          />
        )}
        <Button type="submit" isDisabled={runStep.isPending}>
          {t('ide.run.stepAlone')}
        </Button>
        <FormError error={runStep.error} />
      </Form>
      {notObject ? (
        <p className="form-error" role="alert">
          {t('ide.run.notObject')}
        </p>
      ) : null}
    </section>
  );
}

/** GET /flows/{id} and its active version, edited and saved with POST /flows/{id}/versions (RF-025). */
export function FlowIdePage({ flowId }: { flowId: string }) {
  const t = useT();
  const { client } = useServices();
  const flow = useQuery(flowQuery(client, flowId));
  const active = flow.data?.activeVersion ?? undefined;
  // The source as stored (GET /flow-versions/{id}/content): the text the editor starts from.
  const content = useQuery({
    queryKey: queryKeys.flowContent(active?.id ?? ''),
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/flow-versions/{versionId}/content', {
          signal,
          params: { path: { versionId: active?.id ?? '' } },
          parseAs: 'text',
        }),
      ),
    enabled: active !== undefined,
    placeholderData: (previous) => previous,
  });
  // Loading shows only before the first answer: a save refreshes the flow without leaving the editor.
  if (flow.isPending || (active !== undefined && content.isPending && content.data === undefined))
    return <Loading />;
  if (flow.data === undefined) return <ErrorView error={flow.error} onRetry={() => void flow.refetch()} />;
  if (content.isError) return <ErrorView error={content.error} onRetry={() => void content.refetch()} />;
  if (flow.data.environment !== ENVIRONMENT)
    return (
      <p className="notice" role="note">
        {t('ide.developmentOnly')}
      </p>
    );
  return <FlowWorkbench flow={flow.data} initial={content.data ?? ''} savedNumber={active?.number} />;
}

function FlowWorkbench({
  flow,
  initial,
  savedNumber,
}: {
  flow: Schemas['Flow'];
  initial: string;
  savedNumber: number | undefined;
}) {
  const t = useT();
  const { client } = useServices();
  const queryClient = useQueryClient();
  const [content, setContent] = useState(initial);
  const [message, setMessage] = useState('');
  const [saved, setSaved] = useState<{ number: number; content: string } | undefined>(
    savedNumber !== undefined ? { number: savedNumber, content: initial } : undefined,
  );
  const [runId, setRunId] = useState<string | undefined>(undefined);
  const diagnostics = useFlowDiagnostics(content, `${flow.key}.flow.yaml`);
  const catalog = useFlowCatalog();
  const save = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/flows/{flowId}/versions', {
          params: { path: { flowId: flow.id }, header: {} },
          body: { content, ...(message ? { message } : {}) },
        }),
      ),
    onSuccess: (version) => {
      setSaved({ number: version.number, content });
      setMessage('');
      void queryClient.invalidateQueries({ queryKey: queryKeys.flow(flow.id) });
    },
  });
  const unsaved = saved?.content !== content;
  const problems = diagnostics.result?.valid === false ? diagnostics.result.diagnostics.length : 0;
  return (
    <>
      <PageBar
        current={t('flow.edit')}
        parent={{ href: paths.flow(flow.id), label: flow.key, name: t('ide.backToFlow', { key: flow.key }) }}
      />
      <Form
        className="editor-head"
        onSubmit={(e) => {
          e.preventDefault();
          save.mutate();
        }}
      >
        <div className="head">
          <h1>{t('ide.flow.heading', { key: flow.key })}</h1>
          <p role="status" className="tag">
            {saved === undefined
              ? t('ide.flow.neverSaved')
              : unsaved
                ? t('ide.flow.unsaved', { number: saved.number })
                : t('ide.flow.saved', { number: saved.number })}
          </p>
        </div>
        <div className="editor-save">
          <TextInput label={t('ide.flow.message')} value={message} onChange={setMessage} maxLength={500} />
          <Button type="submit" className="primary" isDisabled={save.isPending || !unsaved}>
            {t('ide.flow.save')}
          </Button>
        </div>
        <FormError error={save.error} />
      </Form>
      <Suspense fallback={<Loading />}>
        <FlowStudio
          content={content}
          bar={
            problems > 0 ? (
              <span className="problem-count">{t('ide.problems', { count: problems })}</span>
            ) : null
          }
          code={
            <Suspense fallback={<Loading />}>
              <CodeEditor
                value={initial}
                onChange={setContent}
                language="yaml"
                catalog={catalog}
                label={t('ide.flow.editor', { key: flow.key })}
                diagnostics={diagnostics.result ? toEditor(diagnostics.result.diagnostics) : undefined}
              />
            </Suspense>
          }
        />
      </Suspense>
      <div className="pair ide-below">
        <div className="panel">
          <DiagnosticsList result={diagnostics.result} error={diagnostics.error} />
        </div>
        {saved !== undefined ? (
          <div className="panel">
            <RunPanel flow={flow} version={saved.number} onStarted={setRunId} />
          </div>
        ) : null}
      </div>
      {runId !== undefined ? <LastRun key={runId} runId={runId} /> : null}
    </>
  );
}

/** POST /flows: a new flow of the development environment, in a folder the person chooses. */
export function NewFlowIdePage() {
  const t = useT();
  const { client } = useServices();
  const folders = useQuery(foldersQuery(client, ENVIRONMENT));
  const [content, setContent] = useState(NEW_FLOW_TEMPLATE);
  const [folderId, setFolderId] = useState('');
  const diagnostics = useFlowDiagnostics(content, 'new.flow.yaml');
  const catalog = useFlowCatalog();
  const create = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/flows', {
          params: { header: {} },
          body: { environment: ENVIRONMENT, folderId, content },
        }),
      ),
    onSuccess: (flow) => navigate(paths.ideFlow(flow.id)),
  });
  const options = (folders.data?.items ?? []).map((f) => ({ id: f.id, label: f.name }));
  return (
    <>
      <PageBar
        current={t('ide.newFlow.heading')}
        parent={{ href: paths.flows(), label: t('flows.heading'), name: t('notifications.back') }}
      />
      <div className="head">
        <h1>{t('ide.newFlow.heading')}</h1>
        <Link className="button-link" href={paths.ideNewStepType()}>
          {t('ide.newFlow.stepType')}
        </Link>
      </div>
      <div className="ide">
        <Suspense fallback={<Loading />}>
          <CodeEditor
            value={NEW_FLOW_TEMPLATE}
            onChange={setContent}
            language="yaml"
            catalog={catalog}
            label={t('ide.newFlow.editor')}
            diagnostics={diagnostics.result ? toEditor(diagnostics.result.diagnostics) : undefined}
          />
        </Suspense>
        <DiagnosticsList result={diagnostics.result} error={diagnostics.error} />
      </div>
      <Form
        onSubmit={(e) => {
          e.preventDefault();
          create.mutate();
        }}
      >
        <SelectField
          label={t('ide.newFlow.folder')}
          options={options}
          value={folderId === '' ? undefined : folderId}
          onChange={setFolderId}
          isRequired
        />
        <Button type="submit" isDisabled={create.isPending || folderId === ''}>
          {t('ide.newFlow.create')}
        </Button>
        <FormError error={create.error} />
      </Form>
    </>
  );
}

/** A new step type: its manifest checked by POST /step-types/validate, its files sent as a ZIP to POST /step-types. */
export function NewStepTypeIdePage() {
  const t = useT();
  const { client } = useServices();
  const [manifest, setManifest] = useState(NEW_MANIFEST_TEMPLATE);
  const [code, setCode] = useState(NEW_STEP_TEMPLATE);
  const [published, setPublished] = useState<Schemas['StepTypeVersion'] | undefined>(undefined);
  const [notObject, setNotObject] = useState(false);
  const check = useMutation({
    mutationFn: async (parsed: Record<string, unknown>) =>
      unwrap(
        await client.POST('/step-types/validate', {
          params: { query: { environment: ENVIRONMENT }, header: {} },
          body: parsed,
        }),
      ),
  });
  const publish = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/step-types', {
          params: { query: { environment: ENVIRONMENT }, header: {} },
          body: '',
          headers: { 'Content-Type': 'application/zip' },
          bodySerializer: () =>
            new Blob(
              [
                zip([
                  { path: 'manifest.json', text: manifest },
                  { path: 'main.py', text: code },
                ]) as BlobPart,
              ],
              { type: 'application/zip' },
            ),
        }),
      ),
    onSuccess: setPublished,
  });
  const result = check.data;
  return (
    <>
      <PageBar
        current={t('ide.newStepType.heading')}
        parent={{ href: paths.flows(), label: t('flows.heading'), name: t('notifications.back') }}
      />
      <h1>{t('ide.newStepType.heading')}</h1>
      <div className="ide">
        <Suspense fallback={<Loading />}>
          <CodeEditor
            value={NEW_MANIFEST_TEMPLATE}
            onChange={setManifest}
            language="json"
            label={t('ide.newStepType.manifest')}
          />
          <CodeEditor
            value={NEW_STEP_TEMPLATE}
            onChange={setCode}
            language="python"
            label={t('ide.newStepType.code')}
          />
        </Suspense>
      </div>
      <Form
        onSubmit={(e) => {
          e.preventDefault();
          const parsed = parseObject(manifest);
          setNotObject(parsed === undefined);
          if (parsed) check.mutate(parsed);
        }}
      >
        <Button type="submit" isDisabled={check.isPending}>
          {t('ide.newStepType.validate')}
        </Button>
        <Button onPress={() => publish.mutate()} isDisabled={publish.isPending}>
          {t('ide.newStepType.publish')}
        </Button>
        {notObject ? (
          <p className="form-error" role="alert">
            {t('ide.newStepType.notObject')}
          </p>
        ) : null}
        <FormError error={check.error ?? publish.error} />
      </Form>
      {result ? (
        <section aria-labelledby="ide-step-check">
          <h2 id="ide-step-check">{t('ide.diagnostics')}</h2>
          {result.valid && result.missing.length === 0 ? (
            <p role="status">{t('ide.valid')}</p>
          ) : (
            <ul aria-label={t('ide.diagnostics')}>
              {result.errors.map((e, i) => (
                <li key={`${e.code}-${e.path}-${i}`}>
                  <code>{e.path}</code> {e.message} <span className="muted">({e.code})</span>
                </li>
              ))}
              {result.missing.map((m) => (
                <li key={m}>{t('ide.newStepType.missing', { dependency: m })}</li>
              ))}
            </ul>
          )}
        </section>
      ) : null}
      {published ? (
        <p role="status">
          {t('ide.newStepType.published', { name: published.name, version: published.version })}
        </p>
      ) : null}
    </>
  );
}
