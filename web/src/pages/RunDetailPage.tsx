import { useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import { Link } from 'react-aria-components';
import { ApiError, contentUrl, type Schemas } from '../api/client';
import { queryKeys, runArtifactsQuery, runQuery, stepRunsQuery } from '../api/queries';
import { useServices } from '../app/context';
import { paths } from '../app/router';
import {
  DateTime,
  ErrorView,
  Field,
  LiveStatus,
  StaleNotice,
  Loading,
  StateBadge,
} from '../components/common';
import { Icon } from '../components/Icon';
import { PageBar } from '../components/PageBar';
import { TimeBar, type Segment } from '../components/TimeBar';
import { elapsed, useFormatDuration } from '../components/timing';
import { useLiveEvents } from '../events/useLiveEvents';
import { useFormatDateTime, useT } from '../i18n/I18n';
import { QueueInfo } from './RunsPage';

type Run = Schemas['Run'];
type StepRun = Schemas['StepRun'];
type Attempt = Schemas['Attempt'];

/** Requested, started and ended, with how long the run waited and executed between them. */
function Lifecycle({ run }: { run: Run }) {
  const t = useT();
  const formatDuration = useFormatDuration();
  const waited = elapsed(run.requestedAt, run.startedAt ?? run.finishedAt);
  const executed = elapsed(run.startedAt, run.finishedAt);
  const outcome = run.state === 'succeeded' ? 'ok' : run.state === 'failed' ? 'bad' : 'idle';
  const event = (label: string, at: string | null | undefined, tone: string) => (
    <li className="life-event" data-tone={at ? tone : 'todo'}>
      <span className="life-mark" aria-hidden="true" />
      <span className="life-label">{label}</span>
      <DateTime value={at} />
    </li>
  );
  return (
    <ol className="life" aria-label={t('run.lifecycle')}>
      {event(t('run.field.requestedAt'), run.requestedAt, 'idle')}
      <li className="life-span" data-tone="wait">
        <span className="life-line" aria-hidden="true" />
        {run.queue ? (
          <span>
            <QueueInfo queue={run.queue} />
          </span>
        ) : waited !== undefined ? (
          <span>{t('run.waited', { duration: formatDuration(waited) })}</span>
        ) : null}
      </li>
      {event(t('run.field.startedAt'), run.startedAt, 'idle')}
      <li className="life-span" data-tone={executed !== undefined ? outcome : run.startedAt ? 'run' : 'todo'}>
        <span className="life-line" aria-hidden="true" />
        {executed !== undefined ? (
          <span>{t('run.executed', { duration: formatDuration(executed) })}</span>
        ) : null}
      </li>
      {event(t('run.field.finishedAt'), run.finishedAt, outcome)}
    </ol>
  );
}

/** Points at the step that failed and at the logs of its last attempt. */
function FailureNotice({ run, steps }: { run: Run; steps: readonly StepRun[] }) {
  const t = useT();
  if (run.state !== 'failed') return null;
  const step = steps.findLast((s) => s.state === 'failed' && s.kind === 'step');
  const attempt = step?.attempts?.at(-1);
  return (
    <div className="callout bad" role="note">
      <Icon name="stateBad" />
      <div>
        <strong>{step ? t('run.failedAt', { node: step.nodeId }) : t('run.failed')}</strong>
        {run.failureCategory ? (
          <p>{t('run.failureDetail', { category: t(`failure.${run.failureCategory}`) })}</p>
        ) : null}
      </div>
      {attempt ? (
        <Link className="button-link" href={paths.logs(run.id, attempt.id)}>
          <Icon name="logs" />
          {t('run.failureLogs')}
        </Link>
      ) : null}
    </div>
  );
}

function RunSummary({ run }: { run: Run }) {
  const t = useT();
  return (
    <section aria-labelledby="run-summary">
      <h2 id="run-summary">{t('run.summary')}</h2>
      <dl className="properties">
        <Field label={t('run.field.flowVersion')}>
          {t('runs.version', { number: run.flowVersion.number })}
        </Field>
        <Field label={t('run.field.trigger')}>{t(`trigger.${run.triggerKind}`)}</Field>
        {run.triggeredBy ? <Field label={t('run.field.triggeredBy')}>{run.triggeredBy}</Field> : null}
        <Field label={t('run.field.priority')}>{t(`priority.${run.priority}`)}</Field>
        {run.failureCategory ? (
          <Field label={t('run.field.failure')}>{t(`failure.${run.failureCategory}`)}</Field>
        ) : null}
        {run.cancelRequestedAt ? (
          <Field label={t('run.field.cancelRequested')}>
            <DateTime value={run.cancelRequestedAt} />
          </Field>
        ) : null}
        {run.resumeCount ? <Field label={t('run.field.resumeCount')}>{run.resumeCount}</Field> : null}
        {run.dataExpiresAt ? (
          <Field label={t('run.field.dataExpiresAt')}>
            <DateTime value={run.dataExpiresAt} />
          </Field>
        ) : null}
      </dl>
    </section>
  );
}

function AttemptList({ runId, step }: { runId: string; step: StepRun }) {
  const t = useT();
  const formatDateTime = useFormatDateTime();
  const formatDuration = useFormatDuration();
  const attempts: Attempt[] = step.attempts ?? [];
  return (
    <ul className="attempts" aria-label={t('attempts.label', { node: step.nodeId })}>
      {attempts.map((attempt) => {
        const took = elapsed(attempt.startedAt, attempt.finishedAt);
        return (
          <li key={attempt.id}>
            <strong>
              {attempt.number != null
                ? t('attempts.number', { number: attempt.number })
                : t('attempts.numberUnknown')}
            </strong>
            <StateBadge kind="attempt" state={attempt.state} />
            <span className="muted">
              {attempt.agent ? <span>{t('attempts.agent', { agent: attempt.agent })}</span> : null}
              {took !== undefined ? <span> · {formatDuration(took)}</span> : null}
            </span>
            <Link
              className="button-link"
              href={paths.logs(runId, attempt.id)}
              aria-label={
                attempt.number != null
                  ? t('attempts.logs', { number: attempt.number, node: step.nodeId })
                  : t('attempts.logsNoNumber', { node: step.nodeId })
              }
            >
              <Icon name="logs" />
              {t('attempts.openLogs')}
            </Link>
            {(attempt.rejectedResults ?? []).map((r) => (
              <p key={`${r.reason}-${r.receivedAt}`} className="callout rejected">
                <Icon name="alert" />
                <span>
                  {t('attempts.rejected', {
                    reason: t(`rejectedReason.${r.reason}`),
                    at: formatDateTime(r.receivedAt),
                  })}
                </span>
              </p>
            ))}
          </li>
        );
      })}
    </ul>
  );
}

/** The window of time the step bars are drawn on: from the first start to the last end. */
interface Scale {
  from: number;
  span: number;
}

function scaleOf(steps: readonly StepRun[]): Scale {
  const instants = steps
    .flatMap((s) => [s.startedAt, s.finishedAt])
    .flatMap((iso) => (iso ? [Date.parse(iso)] : []));
  if (instants.length === 0) return { from: 0, span: 1 };
  const from = Math.min(...instants);
  return { from, span: Math.max(Math.max(...instants) - from, 1) };
}

function StepItem({ runId, step, scale, few }: { runId: string; step: StepRun; scale: Scale; few: boolean }) {
  const t = useT();
  const formatDateTime = useFormatDateTime();
  const formatDuration = useFormatDuration();
  // Open by itself where there is something to look at, until the person chooses.
  const [chosen, setChosen] = useState<boolean | undefined>(undefined);
  const attention =
    ['running', 'failed', 'waiting_retry'].includes(step.state) ||
    (step.attempts ?? []).some((a) => (a.rejectedResults ?? []).length > 0);
  const open = chosen ?? (few || attention);
  const took = elapsed(step.startedAt, step.finishedAt);
  const segments: Segment[] = [];
  if (step.startedAt) {
    const start = ((Date.parse(step.startedAt) - scale.from) / scale.span) * 100;
    const tone =
      step.state === 'succeeded'
        ? 'ok'
        : step.state === 'failed'
          ? 'bad'
          : step.state === 'running'
            ? 'run'
            : 'idle';
    segments.push({
      start,
      length: took === undefined ? 100 - start : (took / scale.span) * 100,
      tone,
    });
  }
  const row = (
    <>
      <span className="step-name">
        <span className="flow-key">{step.nodeId}</span>
        <small>
          {t(`stepKind.${step.kind}`)}
          {step.iterationPath ? <span> {step.iterationPath}</span> : null}
        </small>
        <span className="visually-hidden">
          <DateTime value={step.startedAt} /> <DateTime value={step.finishedAt} />
        </span>
      </span>
      <span className="step-state">
        <StateBadge kind="step" state={step.state} />
        <small>
          {step.maxAttempts !== undefined ? (
            <span>{t('steps.attemptsUsed', { used: step.attemptsUsed ?? 0, max: step.maxAttempts })}</span>
          ) : null}
          {step.pendingReason ? <span> {t(`pendingReason.${step.pendingReason}`)}</span> : null}
          {step.nextAttemptAt ? (
            <span> {t('steps.nextAttemptAt', { at: formatDateTime(step.nextAttemptAt) })}</span>
          ) : null}
        </small>
      </span>
      <TimeBar segments={segments} />
      <span className="step-duration muted">
        {took === undefined ? <span aria-hidden="true">—</span> : formatDuration(took)}
      </span>
    </>
  );
  return (
    <li className="step">
      {(step.attempts ?? []).length > 0 ? (
        <details open={open}>
          <summary
            onClick={(event) => {
              event.preventDefault();
              setChosen(!open);
            }}
          >
            <Icon name="chevron" />
            {row}
          </summary>
          <AttemptList runId={runId} step={step} />
        </details>
      ) : (
        <div className="step-row">
          <span />
          {row}
        </div>
      )}
    </li>
  );
}

type Artifact = Schemas['Artifact'];

/**
 * The files the run kept, such as the screenshot of a failed page (CA-013.3). Names are the step's text (T-09);
 * only a screenshot the core checked as a PNG is shown as an image, every other file is a download.
 */
export function ArtifactsSection({
  runId,
  query,
}: {
  runId: string;
  query: ReturnType<typeof useRunArtifacts>;
}) {
  const t = useT();
  const unavailable = (title: string, text: string) => (
    <div className="callout locked" role="note">
      <Icon name="lock" />
      <div>
        <strong>{title}</strong>
        <p>{text}</p>
      </div>
    </div>
  );
  let body;
  if (query.isPending) body = <Loading />;
  else if (query.data === undefined) {
    const status = query.error instanceof ApiError ? query.error.status : undefined;
    body =
      status === 403 ? (
        unavailable(t('artifacts.forbiddenTitle'), t('artifacts.forbidden'))
      ) : status === 410 ? (
        unavailable(t('artifacts.purgedTitle'), t('artifacts.purged'))
      ) : (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      );
  } else if (query.data.items.length === 0) body = <p className="muted">{t('artifacts.empty')}</p>;
  else
    body = (
      <ul className="artifacts">
        {query.data.items.map((artifact) => (
          <ArtifactItem key={artifact.id} artifact={artifact} />
        ))}
      </ul>
    );
  return (
    <section aria-labelledby={`artifacts-heading-${runId}`}>
      <h2 id={`artifacts-heading-${runId}`}>{t('artifacts.heading')}</h2>
      {body}
    </section>
  );
}

function ArtifactItem({ artifact }: { artifact: Artifact }) {
  const t = useT();
  const url = contentUrl('/artifacts/{artifactId}/content', artifact.id);
  const preview = artifact.kind === 'screenshot' && artifact.mediaType === 'image/png';
  return (
    <li>
      <Icon name={preview ? 'image' : 'file'} />
      <span>
        <span className="artifact-name">{artifact.name}</span>
        <small>
          {t(`artifactKind.${artifact.kind}`)} · {t('artifacts.size', { bytes: artifact.sizeBytes })}
        </small>
      </span>
      <a
        className="button-link icon-button"
        href={url}
        download
        aria-label={t('artifacts.download', { name: artifact.name })}
        title={t('artifacts.download', { name: artifact.name })}
      >
        <Icon name="download" />
      </a>
      {preview ? (
        <figure>
          <img src={url} alt={t('artifacts.screenshotAlt', { name: artifact.name })} className="screenshot" />
        </figure>
      ) : null}
    </li>
  );
}

export function useRunArtifacts(runId: string) {
  const { client } = useServices();
  return useQuery(runArtifactsQuery(client, runId));
}

/** GET /runs/{id} and GET /runs/{id}/step-runs, kept current by GET /events?run= (RF-015). */
export function RunDetailPage({ runId }: { runId: string }) {
  const t = useT();
  const { client } = useServices();
  const run = useQuery(runQuery(client, runId));
  const steps = useQuery(stepRunsQuery(client, runId));
  const artifacts = useRunArtifacts(runId);
  const mode = useLiveEvents({
    filters: { run: runId, environment: run.data?.environment },
    position: steps.data?.position,
    // Gated on having data: a failed refetch keeps the stream and the polling alive (ADR-009).
    ready: run.data !== undefined && steps.data !== undefined,
    screenKeys: [queryKeys.run(runId), queryKeys.stepRuns(runId), queryKeys.artifacts(runId)],
    // The run is read in parallel with the step runs, whose position starts the stream.
    refreshOnOpen: [queryKeys.run(runId)],
  });

  if (run.isPending) return <Loading />;
  if (run.data === undefined) return <ErrorView error={run.error} onRetry={() => void run.refetch()} />;
  const items = steps.data?.items ?? [];
  const scale = scaleOf(items);

  return (
    <>
      <PageBar
        current={run.data.flow.key}
        parent={{ href: paths.runs(), label: t('runs.heading'), name: t('run.back') }}
      >
        <LiveStatus mode={mode} />
      </PageBar>
      <div className="run-head">
        <h1>
          <span className="visually-hidden">{t('run.headingPrefix')}</span> {run.data.flow.key}
        </h1>
        <span className="tag">{t('runs.version', { number: run.data.flowVersion.number })}</span>
        <StateBadge kind="run" state={run.data.state} />
      </div>
      <StaleNotice error={run.isError ? run.error : steps.isError ? steps.error : null} />
      {run.data.dataPurged ? (
        <p className="notice" role="note">
          {t('run.dataPurged')}
        </p>
      ) : null}
      <FailureNotice run={run.data} steps={items} />
      <Lifecycle run={run.data} />
      <div className="run-columns">
        <section aria-labelledby="steps-heading">
          <h2 id="steps-heading">{t('steps.heading')}</h2>
          {steps.isPending ? (
            <Loading />
          ) : steps.data === undefined ? (
            <ErrorView error={steps.error} onRetry={() => void steps.refetch()} />
          ) : items.length === 0 ? (
            <div className="empty">
              <Icon name="stateQueued" />
              <p>{t('steps.empty')}</p>
            </div>
          ) : (
            <ul className="steps" aria-label={t('steps.tableLabel')}>
              {items.map((step) => (
                <StepItem key={step.id} runId={runId} step={step} scale={scale} few={items.length <= 3} />
              ))}
            </ul>
          )}
        </section>
        <div className="run-side">
          <RunSummary run={run.data} />
          <ArtifactsSection runId={runId} query={artifacts} />
        </div>
      </div>
    </>
  );
}
