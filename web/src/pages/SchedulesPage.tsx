import { useQuery } from '@tanstack/react-query';
import { Cell, Column, Link, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import type { Schemas } from '../api/client';
import { schedulesQuery } from '../api/queries';
import { useEnvironment, useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { paths, useLocation } from '../app/router';
import {
  DateTime,
  ErrorView,
  Loading,
  Pager,
  StaleNotice,
  StateBadge,
  usePages,
  ZonedTime,
} from '../components/common';
import { Icon } from '../components/Icon';
import { PageBar } from '../components/PageBar';
import { useT } from '../i18n/I18n';
import { recurrenceKind } from './recurrence';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The kind of a recurrence rule, from the catalog; the rule itself is shown in the detail. */
export function RecurrenceLabel({ rule }: { rule: Schemas['Recurrence'] }) {
  const t = useT();
  const kind = recurrenceKind(rule);
  if (!kind) return <>{t('recurrence.kind.json')}</>;
  if (kind === 'cron' && typeof rule.cron === 'string')
    return <>{t('recurrence.summary.cron', { cron: rule.cron })}</>;
  if (kind === 'once' && typeof rule.once === 'string')
    return <>{t('recurrence.summary.once', { at: rule.once })}</>;
  return <>{t(`recurrence.kind.${kind}`)}</>;
}

/** GET /schedules: the schedules of the environment with their next fire (RF-007, CA-007.2). */
export function SchedulesPage() {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const { environment, current } = useEnvironment();
  const { search } = useLocation();
  const flowParam = search.get('flowId') ?? '';
  const flowId = UUID.test(flowParam) ? flowParam.toLowerCase() : undefined;
  const pages = usePages();
  const query = useQuery(schedulesQuery(client, environment, flowId, pages.cursor));
  const canManage = can(session, 'schedule.manage', { environment: current });

  return (
    <>
      <PageBar current={t('schedules.heading')} />
      <div className="head">
        <h1>{t('schedules.heading')}</h1>
        {canManage ? (
          <Link className="button-link primary" href={paths.scheduleNew(flowId ? { flowId } : undefined)}>
            {t('schedules.new')}
          </Link>
        ) : null}
      </div>
      <p className="lede">{t('schedules.lede')}</p>
      {flowId ? (
        <p className="filter-chip">
          {t('schedules.filtered')} <Link href={paths.schedules()}>{t('schedules.showAll')}</Link>
        </p>
      ) : null}
      {query.isPending ? (
        <Loading />
      ) : query.data === undefined ? (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      ) : (
        <>
          <StaleNotice error={query.isError ? query.error : null} />
          <div className="table-card">
            <Table aria-label={t('schedules.tableLabel')} className="table panel-table stacked">
              <TableHeader>
                <Column>{t('schedules.column.status')}</Column>
                <Column isRowHeader>{t('schedules.column.name')}</Column>
                <Column>{t('schedules.column.recurrence')}</Column>
                <Column>{t('schedules.column.nextFire')}</Column>
                <Column>{t('schedules.column.timeZone')}</Column>
              </TableHeader>
              <TableBody
                items={query.data.items}
                renderEmptyState={() => (
                  <div className="empty">
                    <Icon name="schedules" />
                    <strong>{t('schedules.empty')}</strong>
                  </div>
                )}
              >
                {(schedule) => (
                  <Row id={schedule.id}>
                    <Cell>
                      <StateBadge kind="schedule" state={schedule.status} />
                    </Cell>
                    <Cell textValue={schedule.name}>
                      <Link className="flow-key" href={paths.schedule(schedule.id)}>
                        {schedule.name}
                      </Link>
                      <small>{schedule.flowKey}</small>
                    </Cell>
                    <Cell>
                      <RecurrenceLabel rule={schedule.recurrence} />
                    </Cell>
                    <Cell>
                      <DateTime value={schedule.nextFireAt} />
                      {schedule.nextFireLocal ? (
                        <small>
                          <ZonedTime value={schedule.nextFireLocal} />
                        </small>
                      ) : null}
                    </Cell>
                    <Cell>{schedule.timeZone}</Cell>
                  </Row>
                )}
              </TableBody>
            </Table>
          </div>
          <Pager
            nextCursor={query.data.page.nextCursor}
            isFirst={pages.isFirst}
            onNext={pages.next}
            onFirst={pages.first}
          />
        </>
      )}
    </>
  );
}
