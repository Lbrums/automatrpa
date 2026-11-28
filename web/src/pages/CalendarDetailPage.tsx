import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useState, type FormEvent } from 'react';
import {
  Button,
  Cell,
  Column,
  FileTrigger,
  Form,
  Link,
  Row,
  Table,
  TableBody,
  TableHeader,
} from 'react-aria-components';
import { ifMatch, unwrap, type Schemas } from '../api/client';
import { calendarQuery, queryKeys } from '../api/queries';
import { useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { navigate, paths } from '../app/router';
import { ConfirmButton, DateTime, ErrorView, Field, FormError, Loading } from '../components/common';
import { CheckBox, CheckGroup, TextAreaInput, TextInput } from '../components/forms';
import { useT } from '../i18n/I18n';
import { asWeekdays, useWeekOptions } from './CalendarsPage';

type Calendar = Schemas['Calendar'];
type Holiday = Schemas['Holiday'];

/** GET /calendars/{id}: business days and holidays (RF-022), changed with If-Match by calendar.manage. */
export function CalendarDetailPage({ calendarId }: { calendarId: string }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const queryClient = useQueryClient();
  const query = useQuery(calendarQuery(client, calendarId));
  const calendar = query.data;
  const week = useWeekOptions();

  const remove = useMutation({
    mutationFn: async (c: Calendar) =>
      unwrap(
        await client.DELETE('/calendars/{calendarId}', {
          params: { path: { calendarId }, header: { 'If-Match': ifMatch(c.version) } },
        }),
      ),
    onSuccess: () => {
      queryClient.removeQueries({ queryKey: queryKeys.calendar(calendarId) });
      void queryClient.invalidateQueries({ queryKey: queryKeys.calendarsAll });
      navigate(paths.calendars());
    },
  });

  if (query.isPending) return <Loading />;
  if (calendar === undefined) return <ErrorView error={query.error} onRetry={() => void query.refetch()} />;
  const environment = calendar.environment === 'development' ? 'development' : 'production';
  const canManage = can(session, 'calendar.manage', { environment, folderId: 'environment' });

  return (
    <>
      <p>
        <Link href={paths.calendars()}>{t('calendar.back')}</Link>
      </p>
      <h1>{t('calendar.heading', { name: calendar.name })}</h1>
      <dl className="fields">
        <Field label={t('calendar.businessDays')}>
          {week
            .filter((d) => calendar.businessDays.includes(d.id))
            .map((d) => d.label)
            .join(', ') || t('calendar.noBusinessDays')}
        </Field>
        <Field label={t('calendars.column.holidays')}>{calendar.holidayCount}</Field>
        <Field label={t('calendars.column.updatedAt')}>
          <DateTime value={calendar.updatedAt} />
        </Field>
      </dl>
      {canManage ? (
        <div className="actions">
          <ConfirmButton
            label={t('calendar.delete')}
            heading={t('calendar.deleteHeading', { name: calendar.name })}
            body={t('calendar.deleteBody')}
            confirm={t('calendar.deleteConfirm')}
            isDisabled={remove.isPending}
            onConfirm={() => remove.mutate(calendar)}
          />
        </div>
      ) : null}
      <FormError error={remove.error} />
      {canManage ? <CalendarEditForm key={`edit-${calendar.version}`} calendar={calendar} /> : null}
      <Holidays key={`holidays-${calendar.version}`} calendar={calendar} canManage={canManage} />
      {canManage ? (
        <>
          <ImportForm calendar={calendar} />
          <SeedForm calendar={calendar} />
        </>
      ) : null}
    </>
  );
}

function useStoreCalendar(calendarId: string) {
  const queryClient = useQueryClient();
  return (calendar?: Calendar) => {
    if (calendar) queryClient.setQueryData(queryKeys.calendar(calendarId), calendar);
    else void queryClient.invalidateQueries({ queryKey: queryKeys.calendar(calendarId) });
    void queryClient.invalidateQueries({ queryKey: queryKeys.calendarsAll });
  };
}

function CalendarEditForm({ calendar }: { calendar: Calendar }) {
  const t = useT();
  const { client } = useServices();
  const week = useWeekOptions();
  const store = useStoreCalendar(calendar.id);
  const [name, setName] = useState(calendar.name);
  const [days, setDays] = useState<string[]>([...calendar.businessDays]);
  const save = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.PUT('/calendars/{calendarId}', {
          params: { path: { calendarId: calendar.id }, header: { 'If-Match': ifMatch(calendar.version) } },
          body: { name: name.trim(), businessDays: asWeekdays(days) },
        }),
      ),
    onSuccess: (next) => store(next),
  });
  function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!save.isPending) save.mutate();
  }
  return (
    <section aria-labelledby="calendar-edit">
      <h2 id="calendar-edit">{t('calendar.edit')}</h2>
      <Form className="form-grid" onSubmit={onSubmit} aria-labelledby="calendar-edit">
        <TextInput label={t('calendar.name')} value={name} onChange={setName} isRequired maxLength={64} />
        <CheckGroup label={t('calendar.businessDays')} options={week} value={days} onChange={setDays} />
        <FormError error={save.error} />
        <div className="actions">
          <Button type="submit" className="primary" isDisabled={save.isPending}>
            {t('calendar.save')}
          </Button>
        </div>
      </Form>
    </section>
  );
}

interface HolidayRow extends Holiday {
  key: number;
}

function Holidays({ calendar, canManage }: { calendar: Calendar; canManage: boolean }) {
  const t = useT();
  const { client } = useServices();
  const store = useStoreCalendar(calendar.id);
  const [editing, setEditing] = useState(false);
  const [rows, setRows] = useState<HolidayRow[]>(() => calendar.holidays.map((h, key) => ({ ...h, key })));
  const [nextKey, setNextKey] = useState(calendar.holidays.length);
  const save = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.PUT('/calendars/{calendarId}/holidays', {
          params: { path: { calendarId: calendar.id }, header: { 'If-Match': ifMatch(calendar.version) } },
          body: { items: rows.map(({ date, name }) => ({ date: date.trim(), name: name.trim() })) },
        }),
      ),
    onSuccess: () => {
      setEditing(false);
      store();
    },
  });
  const update = (key: number, changes: Partial<Holiday>) =>
    setRows((r) => r.map((row) => (row.key === key ? { ...row, ...changes } : row)));

  return (
    <section aria-labelledby="holidays-heading">
      <h2 id="holidays-heading">{t('holidays.heading')}</h2>
      {editing ? (
        <Form
          className="form-grid"
          aria-labelledby="holidays-heading"
          onSubmit={(e) => {
            e.preventDefault();
            if (!save.isPending) save.mutate();
          }}
        >
          {rows.map((row, i) => (
            <div className="holiday-row" key={row.key}>
              <TextInput
                label={t('holidays.date', { n: i + 1 })}
                description={t('holidays.dateHelp')}
                value={row.date}
                onChange={(date) => update(row.key, { date })}
                isRequired
              />
              <TextInput
                label={t('holidays.name', { n: i + 1 })}
                value={row.name}
                onChange={(name) => update(row.key, { name })}
                isRequired
                maxLength={200}
              />
              <Button onPress={() => setRows((r) => r.filter((x) => x.key !== row.key))}>
                {t('holidays.remove', { n: i + 1 })}
              </Button>
            </div>
          ))}
          <div className="actions">
            <Button
              onPress={() => {
                setRows((r) => [...r, { key: nextKey, date: '', name: '' }]);
                setNextKey((k) => k + 1);
              }}
            >
              {t('holidays.add')}
            </Button>
          </div>
          <FormError error={save.error} />
          <div className="actions">
            <Button
              onPress={() => {
                setEditing(false);
                setRows(calendar.holidays.map((h, key) => ({ ...h, key })));
              }}
            >
              {t('form.cancel')}
            </Button>
            <Button type="submit" className="primary" isDisabled={save.isPending}>
              {t('holidays.save')}
            </Button>
          </div>
        </Form>
      ) : (
        <>
          {canManage ? (
            <div className="actions">
              <Button onPress={() => setEditing(true)}>{t('holidays.edit')}</Button>
            </div>
          ) : null}
          <Table aria-label={t('holidays.tableLabel')} className="table">
            <TableHeader>
              <Column isRowHeader>{t('holidays.column.date')}</Column>
              <Column>{t('holidays.column.name')}</Column>
            </TableHeader>
            <TableBody
              items={calendar.holidays.map((h) => ({ ...h, id: h.date }))}
              renderEmptyState={() => t('holidays.empty')}
            >
              {(h) => (
                <Row id={h.id}>
                  <Cell>{h.date}</Cell>
                  <Cell>{h.name}</Cell>
                </Row>
              )}
            </TableBody>
          </Table>
        </>
      )}
    </section>
  );
}

function MergeResult({ merge }: { merge: Schemas['HolidayMerge'] | undefined }) {
  const t = useT();
  if (!merge) return null;
  return (
    <p className="notice" role="status">
      {t('holidays.merged', { added: merge.added, updated: merge.updated, kept: merge.kept })}
    </p>
  );
}

/** POST /calendars/{id}/holidays/import: the file `YYYY-MM-DD;name`, checked by the API line by line. */
function ImportForm({ calendar }: { calendar: Calendar }) {
  const t = useT();
  const { client } = useServices();
  const store = useStoreCalendar(calendar.id);
  const [text, setText] = useState('');
  const run = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/calendars/{calendarId}/holidays/import', {
          params: { path: { calendarId: calendar.id }, header: { 'If-Match': ifMatch(calendar.version) } },
          body: text,
          headers: { 'Content-Type': 'text/csv; charset=utf-8' },
          bodySerializer: (body: string) => body,
        }),
      ),
    onSuccess: (merge) => {
      setText('');
      store(merge.calendar);
    },
  });
  return (
    <section aria-labelledby="import-heading">
      <h2 id="import-heading">{t('import.heading')}</h2>
      <Form
        className="form-grid"
        aria-labelledby="import-heading"
        onSubmit={(e) => {
          e.preventDefault();
          if (!run.isPending) run.mutate();
        }}
      >
        <FileTrigger
          acceptedFileTypes={['text/csv', 'text/plain', '.csv', '.txt']}
          onSelect={(files) => {
            const file = files?.[0];
            if (file) void file.text().then(setText);
          }}
        >
          <Button>{t('import.choose')}</Button>
        </FileTrigger>
        <TextAreaInput
          label={t('import.content')}
          description={t('import.help')}
          value={text}
          onChange={setText}
        />
        <FormError error={run.error} />
        <MergeResult merge={run.data} />
        <div className="actions">
          <Button type="submit" className="primary" isDisabled={run.isPending}>
            {t('import.submit')}
          </Button>
        </div>
      </Form>
    </section>
  );
}

/** POST /calendars/{id}/seed: the optional Brazilian national holidays of a range of years (RF-022). */
function SeedForm({ calendar }: { calendar: Calendar }) {
  const t = useT();
  const { client } = useServices();
  const store = useStoreCalendar(calendar.id);
  const year = new Date().getFullYear();
  const [fromYear, setFromYear] = useState(String(year));
  const [toYear, setToYear] = useState(String(year + 1));
  const [optional, setOptional] = useState(false);
  const run = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/calendars/{calendarId}/seed', {
          params: { path: { calendarId: calendar.id }, header: { 'If-Match': ifMatch(calendar.version) } },
          // The years go as typed: the API says when one is not a year (ADR-008).
          body: {
            fromYear: yearValue(fromYear),
            toYear: yearValue(toYear),
            optionalDaysOff: optional,
          },
        }),
      ),
    onSuccess: (merge) => store(merge.calendar),
  });
  return (
    <section aria-labelledby="seed-heading">
      <h2 id="seed-heading">{t('seed.heading')}</h2>
      <p className="muted">{t('seed.help')}</p>
      <Form
        className="form-grid"
        aria-labelledby="seed-heading"
        onSubmit={(e) => {
          e.preventDefault();
          if (!run.isPending) run.mutate();
        }}
      >
        <div className="toolbar">
          <TextInput
            label={t('seed.fromYear')}
            value={fromYear}
            onChange={setFromYear}
            inputMode="numeric"
            isRequired
          />
          <TextInput
            label={t('seed.toYear')}
            value={toYear}
            onChange={setToYear}
            inputMode="numeric"
            isRequired
          />
        </div>
        <CheckBox isSelected={optional} onChange={setOptional}>
          {t('seed.optionalDaysOff')}
        </CheckBox>
        <FormError error={run.error} />
        <MergeResult merge={run.data} />
        <div className="actions">
          <Button type="submit" className="primary" isDisabled={run.isPending}>
            {t('seed.submit')}
          </Button>
        </div>
      </Form>
    </section>
  );
}

function yearValue(text: string): number {
  const trimmed = text.trim();
  return (/^\d{1,4}$/.test(trimmed) ? Number(trimmed) : trimmed) as number;
}
