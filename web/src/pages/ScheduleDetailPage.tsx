import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, Cell, Column, Link, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { ifMatch, unwrap, type Schemas } from '../api/client';
import { calendarsQuery, firesQuery, flowQuery, queryKeys, scheduleQuery } from '../api/queries';
import { useServices, useSession } from '../app/context';
import { can, canReadCalendars } from '../app/permissions';
import { navigate, paths } from '../app/router';
import {
  ConfirmButton,
  DateTime,
  ErrorView,
  Field,
  FormError,
  Loading,
  Pager,
  StateBadge,
  usePages,
  ZonedTime,
} from '../components/common';
import { PageBar } from '../components/PageBar';
import { useT } from '../i18n/I18n';
import { RecurrenceLabel } from './SchedulesPage';

type Schedule = Schemas['Schedule'];

/** GET /schedules/{id} with its fire history; pause, resume, change and delete with If-Match (RF-007). */
export function ScheduleDetailPage({ scheduleId }: { scheduleId: string }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const queryClient = useQueryClient();
  const query = useQuery(scheduleQuery(client, scheduleId));
  const schedule = query.data;
  // The folder of the flow decides whether the caller manages the schedule (schedule.manage per folder).
  const flow = useQuery({ ...flowQuery(client, schedule?.flowId ?? ''), enabled: schedule !== undefined });
  const calendars = useQuery({
    ...calendarsQuery(client, schedule?.environment),
    enabled: schedule?.calendarId != null && canReadCalendars(session, schedule.environment),
  });

  const canManage =
    schedule !== undefined &&
    can(session, 'schedule.manage', {
      environment: schedule.environment,
      folderId: flow.data?.folderId ?? undefined,
    });

  const stored = (next: Schedule) => {
    queryClient.setQueryData(queryKeys.schedule(scheduleId), next);
    void queryClient.invalidateQueries({ queryKey: queryKeys.schedulesAll });
    void queryClient.invalidateQueries({ queryKey: ['fires', scheduleId] });
  };

  const pause = useMutation({
    mutationFn: async (s: Schedule) => {
      const params = { path: { scheduleId }, header: { 'If-Match': ifMatch(s.version) } };
      return unwrap(
        s.status === 'active'
          ? await client.POST('/schedules/{scheduleId}/pause', { params })
          : await client.POST('/schedules/{scheduleId}/resume', { params }),
      );
    },
    onSuccess: stored,
  });

  const remove = useMutation({
    mutationFn: async (s: Schedule) =>
      unwrap(
        await client.DELETE('/schedules/{scheduleId}', {
          params: { path: { scheduleId }, header: { 'If-Match': ifMatch(s.version) } },
        }),
      ),
    onSuccess: () => {
      queryClient.removeQueries({ queryKey: queryKeys.schedule(scheduleId) });
      void queryClient.invalidateQueries({ queryKey: queryKeys.schedulesAll });
      navigate(paths.schedules());
    },
  });

  if (query.isPending) return <Loading />;
  if (schedule === undefined) return <ErrorView error={query.error} onRetry={() => void query.refetch()} />;

  const calendarName =
    schedule.calendarId != null
      ? (calendars.data?.items.find((c) => c.id === schedule.calendarId)?.name ?? schedule.calendarId)
      : undefined;
  const busy = pause.isPending || remove.isPending;

  return (
    <>
      <PageBar
        current={schedule.name}
        parent={{ href: paths.schedules(), label: t('schedules.heading'), name: t('schedule.back') }}
      />
      <div className="head">
        <h1>{t('schedule.heading', { name: schedule.name })}</h1>
        <div className="actions">
          <Link
            className="button-link"
            href={paths.runs({ schedule: schedule.id, scheduleName: schedule.name })}
          >
            {t('schedule.runs')}
          </Link>
          {canManage ? (
            <>
              <Button isDisabled={busy} onPress={() => pause.mutate(schedule)}>
                {schedule.status === 'active' ? t('schedule.pause') : t('schedule.resume')}
              </Button>
              <Link className="button-link primary" href={paths.scheduleEdit(schedule.id)}>
                {t('schedule.edit')}
              </Link>
              <ConfirmButton
                label={t('schedule.delete')}
                heading={t('schedule.deleteHeading', { name: schedule.name })}
                body={t('schedule.deleteBody')}
                confirm={t('schedule.deleteConfirm')}
                isDisabled={busy}
                onConfirm={() => remove.mutate(schedule)}
              />
            </>
          ) : null}
        </div>
      </div>
      <FormError error={pause.error ?? remove.error} />
      <dl className="facts">
        <Field label={t('schedule.field.status')}>
          <StateBadge kind="schedule" state={schedule.status} />
        </Field>
        <Field label={t('schedule.field.nextFire')}>
          <DateTime value={schedule.nextFireAt} />
        </Field>
        <Field label={t('schedule.field.nextFireLocal')}>
          <ZonedTime value={schedule.nextFireLocal} />
        </Field>
        <Field label={t('schedule.field.lastFire')}>
          <DateTime value={schedule.lastFireAt} />
        </Field>
        <Field label={t('schedule.field.timeZone')}>{schedule.timeZone}</Field>
        <Field label={t('schedule.field.calendar')}>{calendarName ?? t('schedule.noCalendar')}</Field>
      </dl>
      <div className="columns">
        <FireHistory scheduleId={scheduleId} />
        <section className="panel" aria-labelledby="schedule-summary">
          <h2 id="schedule-summary">{t('schedule.summary')}</h2>
          <dl className="properties">
            <Field label={t('schedule.field.flow')}>{schedule.flowKey}</Field>
            <Field label={t('schedule.field.recurrence')}>
              <RecurrenceLabel rule={schedule.recurrence} />
            </Field>
            <Field label={t('schedule.field.policy')}>
              {t(`policy.${schedule.nonBusinessDayPolicy ?? 'none'}`)}
            </Field>
            <Field label={t('schedule.field.tolerance')}>
              {t('schedule.toleranceValue', {
                minutes: Math.round(schedule.missedFireToleranceMs / 60_000),
              })}
            </Field>
            <Field label={t('schedule.field.createdBy')}>{schedule.createdBy}</Field>
            <Field label={t('schedule.field.updatedAt')}>
              <DateTime value={schedule.updatedAt} />
            </Field>
          </dl>
          <h3>{t('schedule.field.rule')}</h3>
          <pre className="code">{JSON.stringify(schedule.recurrence, null, 2)}</pre>
          <h3>{t('schedule.field.parameters')}</h3>
          <pre className="code">{JSON.stringify(schedule.parameters, null, 2)}</pre>
        </section>
      </div>
    </>
  );
}

function FireHistory({ scheduleId }: { scheduleId: string }) {
  const t = useT();
  const { client } = useServices();
  const pages = usePages();
  const fires = useQuery(firesQuery(client, scheduleId, pages.cursor));
  return (
    <section aria-labelledby="fires-heading">
      <h2 id="fires-heading">{t('fires.heading')}</h2>
      {fires.isPending ? (
        <Loading />
      ) : fires.data === undefined ? (
        <ErrorView error={fires.error} onRetry={() => void fires.refetch()} />
      ) : (
        <>
          <div className="table-card">
            <Table aria-label={t('fires.tableLabel')} className="table panel-table">
              <TableHeader>
                <Column isRowHeader>{t('fires.column.dueLocal')}</Column>
                <Column>{t('fires.column.due')}</Column>
                <Column>{t('fires.column.outcome')}</Column>
                <Column>{t('fires.column.firedAt')}</Column>
                <Column>{t('fires.column.run')}</Column>
              </TableHeader>
              <TableBody items={fires.data.items} renderEmptyState={() => t('fires.empty')}>
                {(fire) => (
                  <Row id={fire.id}>
                    <Cell textValue={fire.dueLocal ?? fire.dueAt}>
                      <ZonedTime value={fire.dueLocal ?? fire.dueAt} />
                    </Cell>
                    <Cell>
                      <DateTime value={fire.dueAt} />
                    </Cell>
                    <Cell>{t(`fireOutcome.${fire.outcome}`)}</Cell>
                    <Cell>
                      <DateTime value={fire.firedAt} />
                    </Cell>
                    <Cell>
                      {fire.runId ? <Link href={paths.run(fire.runId)}>{t('fires.openRun')}</Link> : null}
                    </Cell>
                  </Row>
                )}
              </TableBody>
            </Table>
          </div>
          <Pager
            nextCursor={fires.data.page.nextCursor}
            isFirst={pages.isFirst}
            onNext={pages.next}
            onFirst={pages.first}
          />
        </>
      )}
    </section>
  );
}
