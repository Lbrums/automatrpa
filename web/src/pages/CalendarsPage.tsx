import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useState, type FormEvent } from 'react';
import { Button, Cell, Column, Form, Link, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { unwrap, type Schemas } from '../api/client';
import { calendarsQuery, queryKeys } from '../api/queries';
import { useEnvironment, useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { navigate, paths } from '../app/router';
import { DateTime, ErrorView, FormError, Loading, StaleNotice } from '../components/common';
import { CheckGroup, TextInput } from '../components/forms';
import { useT } from '../i18n/I18n';

export type Weekday = Schemas['Weekday'];
export const WEEK: readonly Weekday[] = [
  'monday',
  'tuesday',
  'wednesday',
  'thursday',
  'friday',
  'saturday',
  'sunday',
];
export const WORK_WEEK: readonly Weekday[] = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'];

export function useWeekOptions(): { id: Weekday; label: string }[] {
  const t = useT();
  return WEEK.map((d) => ({ id: d, label: t(`day.${d}`) }));
}

export function asWeekdays(values: readonly string[]): Weekday[] {
  return WEEK.filter((d) => values.includes(d));
}

/** GET /calendars of the environment (RF-022); creating needs calendar.manage on the whole environment. */
export function CalendarsPage() {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const { environment, current } = useEnvironment();
  const query = useQuery(calendarsQuery(client, environment));
  const canManage = can(session, 'calendar.manage', { environment: current, folderId: 'environment' });
  const week = useWeekOptions();

  return (
    <>
      <h1>{t('calendars.heading')}</h1>
      {query.isPending ? (
        <Loading />
      ) : query.data === undefined ? (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      ) : (
        <>
          <StaleNotice error={query.isError ? query.error : null} />
          <Table aria-label={t('calendars.tableLabel')} className="table">
            <TableHeader>
              <Column isRowHeader>{t('calendars.column.name')}</Column>
              <Column>{t('calendars.column.businessDays')}</Column>
              <Column>{t('calendars.column.holidays')}</Column>
              <Column>{t('calendars.column.updatedAt')}</Column>
            </TableHeader>
            <TableBody items={query.data.items} renderEmptyState={() => t('calendars.empty')}>
              {(calendar) => (
                <Row id={calendar.id}>
                  <Cell textValue={calendar.name}>
                    <Link href={paths.calendar(calendar.id)}>{calendar.name}</Link>
                  </Cell>
                  <Cell>
                    {week
                      .filter((d) => calendar.businessDays.includes(d.id))
                      .map((d) => d.label)
                      .join(', ')}
                  </Cell>
                  <Cell>{calendar.holidayCount}</Cell>
                  <Cell>
                    <DateTime value={calendar.updatedAt} />
                  </Cell>
                </Row>
              )}
            </TableBody>
          </Table>
        </>
      )}
      {canManage ? <NewCalendarForm /> : null}
    </>
  );
}

function NewCalendarForm() {
  const t = useT();
  const { client } = useServices();
  const queryClient = useQueryClient();
  const { environment } = useEnvironment();
  const week = useWeekOptions();
  const [name, setName] = useState('');
  const [days, setDays] = useState<string[]>([...WORK_WEEK]);
  const create = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/calendars', {
          params: { query: { environment } },
          body: { name: name.trim(), businessDays: asWeekdays(days) },
        }),
      ),
    onSuccess: (calendar) => {
      queryClient.setQueryData(queryKeys.calendar(calendar.id), calendar);
      void queryClient.invalidateQueries({ queryKey: queryKeys.calendarsAll });
      navigate(paths.calendar(calendar.id));
    },
  });
  function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!create.isPending) create.mutate();
  }
  return (
    <section aria-labelledby="new-calendar">
      <h2 id="new-calendar">{t('calendars.new')}</h2>
      <Form className="form-grid" onSubmit={onSubmit} aria-labelledby="new-calendar">
        <TextInput label={t('calendar.name')} value={name} onChange={setName} isRequired maxLength={64} />
        <CheckGroup label={t('calendar.businessDays')} options={week} value={days} onChange={setDays} />
        <FormError error={create.error} />
        <div className="actions">
          <Button type="submit" className="primary" isDisabled={create.isPending}>
            {t('calendars.create')}
          </Button>
        </div>
      </Form>
    </section>
  );
}
