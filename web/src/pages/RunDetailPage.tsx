import { useQuery } from '@tanstack/react-query';
import { Cell, Column, Link, Row, Table, TableBody, TableHeader } from 'react-aria-components';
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
import { useLiveEvents } from '../events/useLiveEvents';
import { useFormatDateTime, useT } from '../i18n/I18n';
import { QueueInfo } from './RunsPage';

type StepRun = Schemas['StepRun'];
type Attempt = Schemas['Attempt'];

function RunSummary({ run }: { run: Schemas['Run'] }) {
  const t = useT();
  return (
    <section aria-labelledby="run-summary">
      <h2 id="run-summary">{t('run.summary')}</h2>
      {run.dataPurged ? (
        <p className="notice" role="note">
          {t('run.dataPurged')}
        </p>
      ) : null}
      <dl className="fields">
        <Field label={t('run.field.state')}>
          <StateBadge kind="run" state={run.state} />
        </Field>
        {run.queue ? (
          <Field label={t('run.field.queue')}>
            <QueueInfo queue={run.queue} />
          </Field>
        ) : null}
        <Field label={t('run.field.flowVersion')}>
          {t('runs.version', { number: run.flowVersion.number })}
        </Field>
        <Field label={t('run.field.trigger')}>{t(`trigger.${run.triggerKind}`)}</Field>
        {run.triggeredBy ? <Field label={t('run.field.triggeredBy')}>{run.triggeredBy}</Field> : null}
        <Field label={t('run.field.priority')}>{t(`priority.${run.priority}`)}</Field>
        <Field label={t('run.field.requestedAt')}>
          <DateTime value={run.requestedAt} />
        </Field>
        <Field label={t('run.field.startedAt')}>
          <DateTime value={run.startedAt} />
        </Field>
        <Field label={t('run.field.finishedAt')}>
          <DateTime value={run.finishedAt} />
        </Field>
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
  const attempts: Attempt[] = step.attempts ?? [];
  if (attempts.length === 0) return null;
  return (
    <ul className="attempts" aria-label={t('attempts.label', { node: step.nodeId })}>
      {attempts.map((attempt) => {
        return (
          <li key={attempt.id}>
            <Link href={paths.logs(runId, attempt.id)}>
              {attempt.number != null
                ? t('attempts.logs', { number: attempt.number, node: step.nodeId })
                : t('attempts.logsNoNumber', { node: step.nodeId })}
            </Link>{' '}
            <StateBadge kind="attempt" state={attempt.state} />
            {attempt.agent ? (
              <span className="muted"> {t('attempts.agent', { agent: attempt.agent })}</span>
            ) : null}
            {(attempt.rejectedResults ?? []).map((r) => (
              <p key={`${r.reason}-${r.receivedAt}`} className="rejected">
                {t('attempts.rejected', {
                  reason: t(`rejectedReason.${r.reason}`),
                  at: formatDateTime(r.receivedAt),
                })}
              </p>
            ))}
          </li>
        );
      })}
    </ul>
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
  let body;
  if (query.isPending) body = <Loading />;
  else if (query.data === undefined) {
    const status = query.error instanceof ApiError ? query.error.status : undefined;
    body =
      status === 403 ? (
        <p className="notice" role="note">
          {t('artifacts.forbidden')}
        </p>
      ) : status === 410 ? (
        <p className="notice" role="note">
          {t('artifacts.purged')}
        </p>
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
      <span className="artifact-name">{artifact.name}</span>{' '}
      <span className="muted">
        {t(`artifactKind.${artifact.kind}`)} · {t('artifacts.size', { bytes: artifact.sizeBytes })}
      </span>{' '}
      <a href={url} download>
        {t('artifacts.download', { name: artifact.name })}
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
  const formatDateTime = useFormatDateTime();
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

  return (
    <>
      <p>
        <Link href={paths.runs()}>{t('run.back')}</Link>
      </p>
      <h1>{t('run.heading', { key: run.data.flow.key })}</h1>
      <LiveStatus mode={mode} />
      <StaleNotice error={run.isError ? run.error : steps.isError ? steps.error : null} />
      <RunSummary run={run.data} />
      <section aria-labelledby="steps-heading">
        <h2 id="steps-heading">{t('steps.heading')}</h2>
        {steps.isPending ? (
          <Loading />
        ) : steps.data === undefined ? (
          <ErrorView error={steps.error} onRetry={() => void steps.refetch()} />
        ) : (
          <Table aria-label={t('steps.tableLabel')} className="table">
            <TableHeader>
              <Column isRowHeader>{t('steps.column.node')}</Column>
              <Column>{t('steps.column.kind')}</Column>
              <Column>{t('steps.column.state')}</Column>
              <Column>{t('steps.column.attempts')}</Column>
              <Column>{t('steps.column.startedAt')}</Column>
              <Column>{t('steps.column.finishedAt')}</Column>
            </TableHeader>
            <TableBody items={steps.data.items} renderEmptyState={() => t('steps.empty')}>
              {(step) => (
                <Row id={step.id}>
                  <Cell textValue={step.nodeId}>
                    <span className="node-id">{step.nodeId}</span>
                    {step.iterationPath ? <span className="muted"> {step.iterationPath}</span> : null}
                  </Cell>
                  <Cell>{t(`stepKind.${step.kind}`)}</Cell>
                  <Cell>
                    <StateBadge kind="step" state={step.state} />
                    {step.pendingReason ? (
                      <span className="muted"> {t(`pendingReason.${step.pendingReason}`)}</span>
                    ) : null}
                    {step.nextAttemptAt ? (
                      <span className="muted">
                        {' '}
                        {t('steps.nextAttemptAt', { at: formatDateTime(step.nextAttemptAt) })}
                      </span>
                    ) : null}
                  </Cell>
                  <Cell>
                    {step.maxAttempts !== undefined ? (
                      <span>
                        {t('steps.attemptsUsed', { used: step.attemptsUsed ?? 0, max: step.maxAttempts })}
                      </span>
                    ) : null}
                    <AttemptList runId={runId} step={step} />
                  </Cell>
                  <Cell>
                    <DateTime value={step.startedAt} />
                  </Cell>
                  <Cell>
                    <DateTime value={step.finishedAt} />
                  </Cell>
                </Row>
              )}
            </TableBody>
          </Table>
        )}
      </section>
      <ArtifactsSection runId={runId} query={artifacts} />
    </>
  );
}
