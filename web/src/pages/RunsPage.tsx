import { useQuery } from '@tanstack/react-query';
import {
  Button,
  Cell,
  Column,
  Link,
  Row,
  Table,
  TableBody,
  TableHeader,
  ToggleButton,
} from 'react-aria-components';
import type { Schemas } from '../api/client';
import {
  flowChoicesQuery,
  foldersQuery,
  queryKeys,
  runsQuery,
  type RunFilters,
  type RunState,
  type TriggerKind,
} from '../api/queries';
import { useEnvironment, useServices } from '../app/context';
import { navigate, paths, useLocation } from '../app/router';
import { ErrorView, LiveStatus, Loading, Pager, StaleNotice, StateBadge } from '../components/common';
import { SelectField, TextInput } from '../components/forms';
import { useLiveEvents } from '../events/useLiveEvents';
import { Icon } from '../components/Icon';
import { PageBar } from '../components/PageBar';
import { TimeBar, type Segment } from '../components/TimeBar';
import { elapsed, useFormatDuration } from '../components/timing';
import { useFormatDateTime, useFormatDay, useFormatTime, useT } from '../i18n/I18n';
import type { MessageId } from '../i18n/messages';

const RUN_STATES: readonly RunState[] = ['queued', 'running', 'succeeded', 'failed', 'cancelled', 'expired'];
const TRIGGERS: readonly TriggerKind[] = ['manual', 'schedule', 'api', 'subflow', 'retry_run', 'ide'];
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const LOCAL_DATETIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?$/;
const SCREEN_KEYS = [queryKeys.runsAll];
const ALL = 'all';

export function QueueInfo({ queue }: { queue: Schemas['Run']['queue'] }) {
  const t = useT();
  if (!queue) return null;
  return <>{t('queue.position', { position: queue.position, reason: t(`queue.reason.${queue.reason}`) })}</>;
}

function uuidParam(value: string | null): string | undefined {
  return value && UUID.test(value) ? value.toLowerCase() : undefined;
}

/**
 * A period field holds a local date and time of the user (datetime-local); the API takes an instant. A value the
 * browser has not completed yet is not sent.
 */
function instant(local: string | undefined): string | undefined {
  if (!local || !LOCAL_DATETIME.test(local)) return undefined;
  const date = new Date(local);
  return Number.isNaN(date.getTime()) ? undefined : date.toISOString();
}

type Run = Schemas['Run'];
type ListRow = { id: string; day: string } | { id: string; run: Run };

/** The history in the order it came, with a heading row before each new day. */
function withDays(runs: readonly Run[], day: (iso: string) => string): ListRow[] {
  const rows: ListRow[] = [];
  let previous: string | undefined;
  for (const run of runs) {
    const label = day(run.requestedAt);
    if (label !== previous) rows.push({ id: `day-${run.id}`, day: label });
    previous = label;
    rows.push({ id: run.id, run });
  }
  return rows;
}

/** Queue wait and execution of a run, on the scale of the longest finished run of the page. */
function Timing({ run, longest }: { run: Run; longest: number }) {
  const formatDuration = useFormatDuration();
  const waited = elapsed(run.requestedAt, run.startedAt ?? run.finishedAt);
  const executed = elapsed(run.startedAt, run.finishedAt);
  const share = (ms: number) => Math.min((ms / longest) * 100, 100);
  const segments: Segment[] = [];
  const wait = waited === undefined ? 0 : share(waited);
  if (waited !== undefined) segments.push({ start: 0, length: wait, tone: 'wait' });
  const tone = run.state === 'succeeded' ? 'ok' : run.state === 'failed' ? 'bad' : 'idle';
  if (executed !== undefined) segments.push({ start: wait, length: share(executed), tone });
  // A run in progress has no length yet.
  if (run.state === 'running') segments.push({ start: wait, length: 100 - wait, tone: 'run' });
  return (
    <span className="timing">
      <TimeBar segments={segments} />
      <span className="muted">
        {executed === undefined ? <span aria-hidden="true">—</span> : formatDuration(executed)}
      </span>
    </span>
  );
}

/** What is happening with a run: its place in the queue, or when it started or ended. */
function Situation({ run }: { run: Run }) {
  const t = useT();
  const formatTime = useFormatTime();
  const formatDateTime = useFormatDateTime();
  const formatDay = useFormatDay();
  // The day is only repeated when it is not the day the run was requested.
  const at = (iso: string) =>
    formatDay(iso) === formatDay(run.requestedAt) ? formatTime(iso) : formatDateTime(iso);
  if (run.queue) return <QueueInfo queue={run.queue} />;
  if (run.finishedAt) return <>{t('runs.situation.finished', { at: at(run.finishedAt) })}</>;
  if (run.startedAt) return <>{t('runs.situation.started', { at: at(run.startedAt) })}</>;
  return <>{t('runs.situation.notStarted')}</>;
}

/** GET /runs: history and queue (RF-015, CA-015.2, CA-015.3), kept current by GET /events. */
export function RunsPage() {
  const t = useT();
  const formatDateTime = useFormatDateTime();
  const formatTime = useFormatTime();
  const formatDay = useFormatDay();
  const { client } = useServices();
  const { environment } = useEnvironment();
  const { search } = useLocation();

  const stateParam = search.get('state');
  const state = RUN_STATES.find((s) => s === stateParam);
  const triggerParam = search.get('trigger');
  const trigger = TRIGGERS.find((s) => s === triggerParam);
  const flow = uuidParam(search.get('flow'));
  const flowKey = flow ? (search.get('flowKey') ?? undefined) : undefined;
  const folder = uuidParam(search.get('folder'));
  const schedule = uuidParam(search.get('schedule'));
  const scheduleName = schedule ? (search.get('scheduleName') ?? undefined) : undefined;
  const from = search.get('from') ?? undefined;
  const to = search.get('to') ?? undefined;
  const sort = search.get('sort') === 'queue' ? 'queue' : '-requestedAt';
  const cursor = search.get('cursor') ?? undefined;

  const filters: RunFilters = {
    environment,
    flow,
    folder,
    state,
    trigger,
    schedule,
    requestedFrom: instant(from),
    requestedTo: instant(to),
    sort,
    cursor,
  };
  const query = useQuery(runsQuery(client, filters));
  const flows = useQuery(flowChoicesQuery(client, environment));
  const folders = useQuery(foldersQuery(client, environment));
  const mode = useLiveEvents({
    filters: { environment, flow },
    position: query.data?.position,
    // Gated on having data: a failed refetch keeps the stream and the polling alive (ADR-009).
    ready: query.data !== undefined,
    screenKeys: SCREEN_KEYS,
  });

  function setParam(changes: Record<string, string | undefined>) {
    const next = {
      state,
      trigger,
      flow,
      flowKey,
      folder,
      schedule,
      scheduleName,
      from,
      to,
      sort: sort === 'queue' ? 'queue' : undefined,
      cursor: undefined,
      ...changes,
    };
    navigate(paths.runs(next), { replace: true });
  }

  const flowOptions = [
    { id: ALL, label: t('runs.filter.allFlows') },
    ...(flows.data?.items ?? []).map((f) => ({ id: f.id, label: f.key })),
  ];
  if (flow && !flowOptions.some((f) => f.id === flow)) flowOptions.push({ id: flow, label: flowKey ?? flow });
  const folderOptions = [
    { id: ALL, label: t('runs.filter.allFolders') },
    ...(folders.data?.items ?? []).map((f) => ({ id: f.id, label: f.name })),
  ];
  if (folder && !folderOptions.some((f) => f.id === folder))
    folderOptions.push({ id: folder, label: folder });
  const filtered = Boolean(state || trigger || flow || folder || schedule || from || to);

  const longest = Math.max(
    1,
    ...(query.data?.items ?? []).map((r) => elapsed(r.requestedAt, r.finishedAt) ?? 0),
  );

  return (
    <>
      <PageBar current={t('runs.heading')}>
        <LiveStatus mode={mode} />
      </PageBar>
      <h1>{t('runs.heading')}</h1>
      <div className="state-tabs" role="group" aria-label={t('runs.filter.state')}>
        {[undefined, ...RUN_STATES].map((s) => (
          <ToggleButton
            key={s ?? ALL}
            isSelected={state === s}
            onChange={() => setParam({ state: s })}
            className="state-tab"
          >
            {s ? t(`runState.${s}`) : t('runs.state.all')}
          </ToggleButton>
        ))}
      </div>
      <div className="toolbar filters" role="group" aria-label={t('runs.filter.label')}>
        <SelectField
          label={t('runs.filter.flowSelect')}
          options={flowOptions}
          value={flow ?? ALL}
          onChange={(key) => {
            const chosen = flowOptions.find((f) => f.id === key);
            setParam(
              key === ALL ? { flow: undefined, flowKey: undefined } : { flow: key, flowKey: chosen?.label },
            );
          }}
        />
        <SelectField
          label={t('runs.filter.folder')}
          options={folderOptions}
          value={folder ?? ALL}
          onChange={(key) => setParam({ folder: key === ALL ? undefined : key })}
        />
        <SelectField
          label={t('runs.filter.trigger')}
          options={[
            { id: ALL, label: t('runs.filter.allTriggers') },
            ...TRIGGERS.map((k) => ({ id: k, label: t(`trigger.${k}`) })),
          ]}
          value={trigger ?? ALL}
          onChange={(key) => setParam({ trigger: key === ALL ? undefined : key })}
        />
        <TextInput
          label={t('runs.filter.from')}
          type="datetime-local"
          value={from ?? ''}
          onChange={(value) => setParam({ from: value || undefined })}
        />
        <TextInput
          label={t('runs.filter.to')}
          type="datetime-local"
          value={to ?? ''}
          onChange={(value) => setParam({ to: value || undefined })}
        />
        <SelectField
          label={t('runs.filter.sort')}
          options={[
            { id: '-requestedAt', label: t('runs.sort.recent') },
            { id: 'queue', label: t('runs.sort.queue') },
          ]}
          value={sort}
          onChange={(key) => setParam({ sort: key === 'queue' ? 'queue' : undefined })}
        />
        {schedule ? (
          <p className="filter-chip">
            {t('runs.filter.schedule', { name: scheduleName ?? schedule })}{' '}
            <Button onPress={() => setParam({ schedule: undefined, scheduleName: undefined })}>
              {t('runs.filter.clearSchedule')}
            </Button>
          </p>
        ) : null}
        {filtered ? (
          <Button
            onPress={() =>
              navigate(paths.runs({ sort: sort === 'queue' ? 'queue' : undefined }), { replace: true })
            }
          >
            {t('runs.filter.clearAll')}
          </Button>
        ) : null}
      </div>
      {query.isPending ? (
        <Loading />
      ) : query.data === undefined ? (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      ) : (
        <>
          <StaleNotice error={query.isError ? query.error : null} />
          <div className="table-card">
            <Table
              aria-label={t('runs.tableLabel')}
              className="table runs-table"
              onRowAction={(key) => {
                const run = query.data.items.find((r) => r.id === key);
                if (run) navigate(paths.run(run.id));
              }}
            >
              <TableHeader>
                <Column>{t('runs.column.state')}</Column>
                <Column isRowHeader>{t('runs.column.flow')}</Column>
                <Column>{t('runs.column.situation')}</Column>
                <Column>{t('runs.column.trigger')}</Column>
                <Column>{t('runs.column.timing')}</Column>
                <Column>{t('runs.column.requestedAt')}</Column>
              </TableHeader>
              <TableBody
                items={
                  sort === 'queue'
                    ? query.data.items.map((run) => ({ id: run.id, run }))
                    : withDays(query.data.items, formatDay)
                }
                dependencies={[longest]}
                renderEmptyState={() => (
                  <div className="empty">
                    <Icon name="runs" />
                    <strong>{t('runs.empty')}</strong>
                    <p>{filtered ? t('runs.emptyFiltered') : t('runs.emptyAll')}</p>
                    {filtered ? null : <Link href={paths.flows()}>{t('runs.emptyFlows')}</Link>}
                  </div>
                )}
              >
                {(row: ListRow) =>
                  'day' in row ? (
                    <Row id={row.id} className="day-row" textValue={row.day}>
                      <Cell colSpan={6}>{row.day}</Cell>
                    </Row>
                  ) : (
                    <Row id={row.id}>
                      <Cell>
                        <StateBadge kind="run" state={row.run.state} />
                      </Cell>
                      <Cell textValue={row.run.flow.key}>
                        <Link
                          className="flow-key"
                          href={paths.run(row.run.id)}
                          aria-label={t('runs.open', {
                            key: row.run.flow.key,
                            at: formatDateTime(row.run.requestedAt),
                          })}
                        >
                          {row.run.flow.key}
                        </Link>
                        <small>{t('runs.version', { number: row.run.flowVersion.number })}</small>
                      </Cell>
                      <Cell>
                        <Situation run={row.run} />
                      </Cell>
                      <Cell>{t(`trigger.${row.run.triggerKind}` satisfies MessageId)}</Cell>
                      <Cell>
                        <Timing run={row.run} longest={longest} />
                      </Cell>
                      <Cell>
                        <time dateTime={row.run.requestedAt} title={formatDateTime(row.run.requestedAt)}>
                          {sort === 'queue'
                            ? formatDateTime(row.run.requestedAt)
                            : formatTime(row.run.requestedAt)}
                        </time>
                      </Cell>
                    </Row>
                  )
                }
              </TableBody>
            </Table>
          </div>
          <div className="legend" aria-hidden="true">
            <span className="legend-wait">{t('runs.legend.wait')}</span>
            <span className="legend-execution">{t('runs.legend.execution')}</span>
          </div>
          <Pager
            nextCursor={query.data.page.nextCursor}
            isFirst={cursor === undefined}
            onNext={(next) => setParam({ cursor: next })}
            onFirst={() => setParam({ cursor: undefined })}
          />
        </>
      )}
    </>
  );
}
