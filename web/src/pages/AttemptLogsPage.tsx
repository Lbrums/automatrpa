import { useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import {
  Button,
  Input,
  Label,
  Link,
  ListBox,
  ListBoxItem,
  Popover,
  SearchField,
  Select,
  SelectValue,
} from 'react-aria-components';
import type { Schemas } from '../api/client';
import { attemptQuery, queryKeys, runQuery, stepRunsQuery } from '../api/queries';
import { useServices } from '../app/context';
import { paths } from '../app/router';
import { DateTime, ErrorView, Field, LiveStatus, Loading, StateBadge } from '../components/common';
import { useLiveEvents } from '../events/useLiveEvents';
import { useT } from '../i18n/I18n';
import { LogView } from '../logs/LogView';
import { QueueInfo } from './RunsPage';
import { useAttemptLogs, type AttemptAtStart, type LogFilter } from '../logs/useAttemptLogs';

const LEVELS: readonly Schemas['LogLevel'][] = ['debug', 'info', 'warning', 'error'];
const FINAL_ATTEMPT_STATES = new Set<Schemas['AttemptState']>([
  'succeeded',
  'failed',
  'cancelled',
  'refused',
]);

/** GET /attempts/{id}/logs, then the live stream from that position (RF-015, ADR-009). */
export function AttemptLogsPage({ runId, attemptId }: { runId: string; attemptId: string }) {
  const t = useT();
  const { client } = useServices();
  const run = useQuery(runQuery(client, runId));
  const steps = useQuery(stepRunsQuery(client, runId));
  useLiveEvents({
    filters: { run: runId, environment: run.data?.environment },
    position: steps.data?.position,
    // Gated on having data, not on the last fetch succeeding: a failed refetch keeps the stream (ADR-009).
    ready: run.data !== undefined && steps.data !== undefined,
    screenKeys: [queryKeys.run(runId), queryKeys.stepRuns(runId), queryKeys.attempt(attemptId)],
    refreshOnOpen: [queryKeys.run(runId)],
  });

  // The attempt alone carries its error (DEC-161); refetched when the step runs change, so a failure shows up.
  const detail = useQuery({ ...attemptQuery(client, attemptId), enabled: steps.data !== undefined });
  const step = steps.data?.items.find((s) => (s.attempts ?? []).some((a) => a.id === attemptId));
  const attempt = step?.attempts?.find((a) => a.id === attemptId);
  // An attempt the step runs do not list (or step runs that could not be read) has an unknown state: its
  // stored lines are shown, unfollowed, and the log is never called complete.
  const atStart: AttemptAtStart = attempt
    ? FINAL_ATTEMPT_STATES.has(attempt.state)
      ? 'ended'
      : 'running'
    : 'unknown';

  const [level, setLevel] = useState<Schemas['LogLevel'] | undefined>(undefined);
  const [text, setText] = useState('');
  const [filter, setFilter] = useState<LogFilter>({});
  const filtered = filter.level !== undefined || (filter.q ?? '') !== '';

  const heading =
    step && attempt?.number != null
      ? t('logs.heading', { number: attempt.number, node: step.nodeId })
      : t('logs.headingNoStep');

  return (
    <>
      <p>
        <Link href={paths.run(runId)}>{t('logs.back')}</Link>
      </p>
      <h1>{heading}</h1>
      {attempt ? <StateBadge kind="attempt" state={attempt.state} /> : null}
      {attempt ? <AttemptSummary attempt={attempt} run={run.data} error={detail.data?.error} /> : null}
      <form
        className="toolbar"
        onSubmit={(e) => {
          e.preventDefault();
          setFilter({ level, q: text.trim() || undefined });
        }}
      >
        <Select
          selectedKey={level ?? 'all'}
          onSelectionChange={(key) => setLevel(LEVELS.find((l) => l === key))}
        >
          <Label>{t('logs.filter.level')}</Label>
          <Button>
            <SelectValue />
          </Button>
          <Popover>
            <ListBox>
              <ListBoxItem id="all">{t('logs.filter.allLevels')}</ListBoxItem>
              {LEVELS.map((l) => (
                <ListBoxItem key={l} id={l}>
                  {t(`logLevel.${l}`)}
                </ListBoxItem>
              ))}
            </ListBox>
          </Popover>
        </Select>
        <SearchField value={text} onChange={setText}>
          <Label>{t('logs.filter.search')}</Label>
          <Input maxLength={200} />
        </SearchField>
        <Button type="submit">{t('logs.filter.apply')}</Button>
        {filtered ? (
          <Button
            onPress={() => {
              setLevel(undefined);
              setText('');
              setFilter({});
            }}
          >
            {t('logs.filter.clear')}
          </Button>
        ) : null}
      </form>
      {steps.isPending ? (
        <Loading />
      ) : (
        <LogsPanel key={JSON.stringify(filter)} attemptId={attemptId} filter={filter} atStart={atStart} />
      )}
    </>
  );
}

/**
 * The attempt as the step runs list it: its agent, its times, the queue of its run while queued (CA-015.2) and
 * the results refused because they arrived after the attempt was reassigned, with their reception time
 * (CA-015.7, DEC-59).
 */
function AttemptSummary({
  attempt,
  run,
  error,
}: {
  attempt: Schemas['Attempt'];
  run: Schemas['Run'] | undefined;
  error: Schemas['Attempt']['error'] | undefined;
}) {
  const t = useT();
  const rejected = attempt.rejectedResults ?? [];
  return (
    <section aria-labelledby="attempt-summary">
      <h2 id="attempt-summary">{t('attempt.summary')}</h2>
      <dl className="fields">
        {run?.queue ? (
          <Field label={t('run.field.queue')}>
            <QueueInfo queue={run.queue} />
          </Field>
        ) : null}
        {attempt.agent ? <Field label={t('attempt.field.agent')}>{attempt.agent}</Field> : null}
        <Field label={t('attempt.field.dispatchedAt')}>
          <DateTime value={attempt.dispatchedAt} />
        </Field>
        <Field label={t('attempt.field.startedAt')}>
          <DateTime value={attempt.startedAt} />
        </Field>
        <Field label={t('attempt.field.finishedAt')}>
          <DateTime value={attempt.finishedAt} />
        </Field>
        {attempt.failureCategory ? (
          <Field label={t('run.field.failure')}>{t(`failure.${attempt.failureCategory}`)}</Field>
        ) : null}
        {error ? (
          // Untrusted text from the step, already masked by the core (CA-003.6): rendered as text (T-09).
          <Field label={t('attempt.field.error')}>
            <span className="attempt-error">{error.message}</span>
          </Field>
        ) : null}
      </dl>
      {rejected.length > 0 ? (
        <>
          <h3>{t('attempt.rejectedHeading')}</h3>
          <ul aria-label={t('attempt.rejectedHeading')}>
            {rejected.map((r) => (
              <li key={`${r.reason}-${r.receivedAt}`} className="rejected">
                {t('attempt.rejected', { reason: t(`rejectedReason.${r.reason}`) })}{' '}
                <DateTime value={r.receivedAt} />
              </li>
            ))}
          </ul>
        </>
      ) : null}
    </section>
  );
}

function LogsPanel({
  attemptId,
  filter,
  atStart,
}: {
  attemptId: string;
  filter: LogFilter;
  atStart: AttemptAtStart;
}) {
  const t = useT();
  // The state of the attempt when the panel opened decides whether there is anything to follow.
  const [initial] = useState(atStart);
  const logs = useAttemptLogs(attemptId, filter, initial);
  const filtered = filter.level !== undefined || (filter.q ?? '') !== '';
  return (
    <>
      {filtered ? (
        <p className="notice" role="status">
          {t('logs.filtered')}
        </p>
      ) : logs.ended ? (
        <p className="notice" role="status">
          {t('logs.ended')}
        </p>
      ) : logs.status !== 'ready' ? null : initial === 'unknown' ? (
        <p className="notice" role="status">
          {t('logs.stateUnknown')}
        </p>
      ) : initial === 'ended' ? (
        <p className="notice" role="status">
          {t('logs.moreStored')}
        </p>
      ) : (
        <LiveStatus mode={logs.mode} />
      )}
      {logs.trimmed ? (
        <p className="notice" role="note">
          {t('logs.trimmed')}
        </p>
      ) : null}
      {logs.status === 'loading' ? (
        <Loading />
      ) : logs.status === 'error' ? (
        <ErrorView error={logs.error} />
      ) : logs.lines.length === 0 ? (
        <p>{t('logs.empty')}</p>
      ) : (
        <LogView lines={logs.lines} label={t('logs.listLabel')} />
      )}
      {logs.hasMore ? <Button onPress={logs.loadMore}>{t('logs.loadMore')}</Button> : null}
    </>
  );
}
