import { useQuery } from '@tanstack/react-query';
import { Button, Cell, Column, Link, Row, Table, TableBody, TableHeader } from 'react-aria-components';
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
import {
  DateTime,
  ErrorView,
  LiveStatus,
  Loading,
  Pager,
  StaleNotice,
  StateBadge,
} from '../components/common';
import { SelectField, TextInput } from '../components/forms';
import { useLiveEvents } from '../events/useLiveEvents';
import { useFormatDateTime, useT } from '../i18n/I18n';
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

/** GET /runs: history and queue (RF-015, CA-015.2, CA-015.3), kept current by GET /events. */
export function RunsPage() {
  const t = useT();
  const formatDateTime = useFormatDateTime();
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

  return (
    <>
      <h1>{t('runs.heading')}</h1>
      <LiveStatus mode={mode} />
      <div className="toolbar" role="group" aria-label={t('runs.filter.label')}>
        <SelectField
          label={t('runs.filter.state')}
          options={[
            { id: ALL, label: t('runs.filter.allStates') },
            ...RUN_STATES.map((s) => ({ id: s, label: t(`runState.${s}`) })),
          ]}
          value={state ?? ALL}
          onChange={(key) => setParam({ state: key === ALL ? undefined : key })}
        />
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
          <Table aria-label={t('runs.tableLabel')} className="table">
            <TableHeader>
              <Column isRowHeader>{t('runs.column.flow')}</Column>
              <Column>{t('runs.column.version')}</Column>
              <Column>{t('runs.column.state')}</Column>
              <Column>{t('runs.column.queue')}</Column>
              <Column>{t('runs.column.trigger')}</Column>
              <Column>{t('runs.column.requestedAt')}</Column>
              <Column>{t('runs.column.startedAt')}</Column>
              <Column>{t('runs.column.finishedAt')}</Column>
            </TableHeader>
            <TableBody items={query.data.items} renderEmptyState={() => t('runs.empty')}>
              {(run) => (
                <Row id={run.id}>
                  <Cell textValue={run.flow.key}>
                    <Link
                      href={paths.run(run.id)}
                      aria-label={t('runs.open', { key: run.flow.key, at: formatDateTime(run.requestedAt) })}
                    >
                      {run.flow.key}
                    </Link>
                  </Cell>
                  <Cell>{t('runs.version', { number: run.flowVersion.number })}</Cell>
                  <Cell>
                    <StateBadge kind="run" state={run.state} />
                  </Cell>
                  <Cell>
                    <QueueInfo queue={run.queue} />
                  </Cell>
                  <Cell>{t(`trigger.${run.triggerKind}` satisfies MessageId)}</Cell>
                  <Cell>
                    <DateTime value={run.requestedAt} />
                  </Cell>
                  <Cell>
                    <DateTime value={run.startedAt} />
                  </Cell>
                  <Cell>
                    <DateTime value={run.finishedAt} />
                  </Cell>
                </Row>
              )}
            </TableBody>
          </Table>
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
