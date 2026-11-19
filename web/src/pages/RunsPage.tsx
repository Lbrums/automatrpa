import { useQuery } from '@tanstack/react-query';
import {
  Button,
  Cell,
  Column,
  Label,
  Link,
  ListBox,
  ListBoxItem,
  Popover,
  Row,
  Select,
  SelectValue,
  Table,
  TableBody,
  TableHeader,
} from 'react-aria-components';
import type { Schemas } from '../api/client';
import { queryKeys, runsQuery, type RunFilters, type RunState } from '../api/queries';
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
import { useLiveEvents } from '../events/useLiveEvents';
import { useFormatDateTime, useT } from '../i18n/I18n';
import type { MessageId } from '../i18n/messages';

const RUN_STATES: readonly RunState[] = ['queued', 'running', 'succeeded', 'failed', 'cancelled', 'expired'];
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SCREEN_KEYS = [queryKeys.runsAll];

export function QueueInfo({ queue }: { queue: Schemas['Run']['queue'] }) {
  const t = useT();
  if (!queue) return null;
  return <>{t('queue.position', { position: queue.position, reason: t(`queue.reason.${queue.reason}`) })}</>;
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
  const flowParam = search.get('flow') ?? '';
  const flow = UUID.test(flowParam) ? flowParam.toLowerCase() : undefined;
  const flowKey = flow ? (search.get('flowKey') ?? undefined) : undefined;
  const sort = search.get('sort') === 'queue' ? 'queue' : '-requestedAt';
  const cursor = search.get('cursor') ?? undefined;

  const filters: RunFilters = { environment, flow, state, sort, cursor };
  const query = useQuery(runsQuery(client, filters));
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
      flow,
      flowKey,
      sort: sort === 'queue' ? 'queue' : undefined,
      ...changes,
    };
    navigate(paths.runs(next), { replace: true });
  }

  return (
    <>
      <h1>{t('runs.heading')}</h1>
      <LiveStatus mode={mode} />
      <div className="toolbar">
        <Select
          selectedKey={state ?? 'all'}
          onSelectionChange={(key) =>
            setParam({ state: key === 'all' ? undefined : String(key), cursor: undefined })
          }
        >
          <Label>{t('runs.filter.state')}</Label>
          <Button>
            <SelectValue />
          </Button>
          <Popover>
            <ListBox>
              <ListBoxItem id="all">{t('runs.filter.allStates')}</ListBoxItem>
              {RUN_STATES.map((s) => (
                <ListBoxItem key={s} id={s}>
                  {t(`runState.${s}`)}
                </ListBoxItem>
              ))}
            </ListBox>
          </Popover>
        </Select>
        <Select
          selectedKey={sort}
          onSelectionChange={(key) =>
            setParam({ sort: key === 'queue' ? 'queue' : undefined, cursor: undefined })
          }
        >
          <Label>{t('runs.filter.sort')}</Label>
          <Button>
            <SelectValue />
          </Button>
          <Popover>
            <ListBox>
              <ListBoxItem id="-requestedAt">{t('runs.sort.recent')}</ListBoxItem>
              <ListBoxItem id="queue">{t('runs.sort.queue')}</ListBoxItem>
            </ListBox>
          </Popover>
        </Select>
        {flow ? (
          <p className="filter-chip">
            {t('runs.filter.flow', { key: flowKey ?? flow })}{' '}
            <Button onPress={() => setParam({ flow: undefined, flowKey: undefined, cursor: undefined })}>
              {t('runs.filter.clearFlow')}
            </Button>
          </p>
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
