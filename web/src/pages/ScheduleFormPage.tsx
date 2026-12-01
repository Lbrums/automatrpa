import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useState, type FormEvent, type ReactNode } from 'react';
import { Button, Form, Radio, RadioGroup, Label } from 'react-aria-components';
import { ifMatch, unwrap, type Schemas } from '../api/client';
import { calendarsQuery, flowChoicesQuery, queryKeys, scheduleQuery } from '../api/queries';
import { useEnvironment, useServices, useSession } from '../app/context';
import { canReadCalendars } from '../app/permissions';
import { navigate, paths, useLocation } from '../app/router';
import { ErrorView, FormError, Loading } from '../components/common';
import { CheckBox, CheckGroup, SelectField, TextAreaInput, TextInput } from '../components/forms';
import { PageBar } from '../components/PageBar';
import { useFormatDateTime, useT } from '../i18n/I18n';
import {
  EMPTY_RECURRENCE,
  fromRecurrence,
  RECURRENCE_KINDS,
  toRecurrence,
  WEEKDAYS,
  type RecurrenceForm,
} from './recurrence';

type Schedule = Schemas['Schedule'];
type Policy = 'none' | 'skip' | 'previous' | 'next';
const POLICIES: readonly Policy[] = ['none', 'skip', 'previous', 'next'];
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

interface ScheduleForm {
  name: string;
  flowId: string | undefined;
  timeZone: string;
  calendarId: string;
  policy: Policy;
  toleranceMinutes: string;
  parameters: string;
  status: 'active' | 'paused';
  recurrence: RecurrenceForm;
}

function viewerZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || 'America/Sao_Paulo';
  } catch {
    return 'America/Sao_Paulo';
  }
}

function initialForm(schedule: Schedule | undefined, flowId: string | undefined): ScheduleForm {
  if (!schedule) {
    return {
      name: '',
      flowId,
      timeZone: viewerZone(),
      calendarId: '',
      policy: 'none',
      toleranceMinutes: '0',
      parameters: '{}',
      status: 'active',
      recurrence: EMPTY_RECURRENCE,
    };
  }
  return {
    name: schedule.name,
    flowId: schedule.flowId,
    timeZone: schedule.timeZone,
    calendarId: schedule.calendarId ?? '',
    policy: schedule.nonBusinessDayPolicy ?? 'none',
    toleranceMinutes: String(Math.round(schedule.missedFireToleranceMs / 60_000)),
    parameters: JSON.stringify(schedule.parameters, null, 2),
    status: schedule.status,
    recurrence: fromRecurrence(schedule.recurrence),
  };
}

/** A JSON text as its value; one that does not parse goes as the text, and the API refuses it (ADR-008). */
function jsonOrText(text: string): unknown {
  try {
    return JSON.parse(text) as unknown;
  } catch {
    return text;
  }
}

function toleranceMs(minutes: string): unknown {
  const trimmed = minutes.trim();
  return /^\d{1,9}$/.test(trimmed) ? Number(trimmed) * 60_000 : trimmed;
}

/** The parts of a schedule the API checks; values typed in the form go as typed (RF-007, ADR-011). */
function definition(form: ScheduleForm) {
  return {
    name: form.name.trim(),
    timeZone: form.timeZone.trim(),
    calendarId: form.calendarId === '' ? null : form.calendarId,
    nonBusinessDayPolicy: form.policy === 'none' ? null : form.policy,
    missedFireToleranceMs: toleranceMs(form.toleranceMinutes) as number,
    parameters: jsonOrText(form.parameters) as Record<string, unknown>,
    recurrence: toRecurrence(form.recurrence) as Schemas['Recurrence'],
  };
}

/** A block of the form: what it is about on one side, its fields on the other. */
function Section({ title, help, children }: { title: string; help: string; children: ReactNode }) {
  return (
    <div className="form-section">
      <div>
        <h2>{title}</h2>
        <p className="muted">{help}</p>
      </div>
      <div className="form-grid">{children}</div>
    </div>
  );
}

/** Create (POST /schedules) or change (PUT /schedules/{id}, If-Match) a schedule, with a preview of its fires. */
export function ScheduleFormPage({ scheduleId }: { scheduleId?: string }) {
  const { client } = useServices();
  const { search } = useLocation();
  const existing = useQuery({
    ...scheduleQuery(client, scheduleId ?? ''),
    enabled: scheduleId !== undefined,
  });
  if (scheduleId !== undefined) {
    if (existing.isPending) return <Loading />;
    if (existing.data === undefined)
      return <ErrorView error={existing.error} onRetry={() => void existing.refetch()} />;
  }
  const flowParam = search.get('flowId') ?? '';
  const flowId = UUID.test(flowParam) ? flowParam.toLowerCase() : undefined;
  return <ScheduleFormBody key={existing.data?.version ?? 'new'} schedule={existing.data} flowId={flowId} />;
}

function ScheduleFormBody({
  schedule,
  flowId,
}: {
  schedule: Schedule | undefined;
  flowId: string | undefined;
}) {
  const t = useT();
  const formatDateTime = useFormatDateTime();
  const { client } = useServices();
  const session = useSession();
  const queryClient = useQueryClient();
  const { environment, current } = useEnvironment();
  const [form, setForm] = useState<ScheduleForm>(() => initialForm(schedule, flowId));
  const set = (changes: Partial<ScheduleForm>) => setForm((f) => ({ ...f, ...changes }));
  const setRule = (changes: Partial<RecurrenceForm>) =>
    setForm((f) => ({ ...f, recurrence: { ...f.recurrence, ...changes } }));
  const rule = form.recurrence;

  const flows = useQuery({ ...flowChoicesQuery(client, environment), enabled: schedule === undefined });
  const calendarEnvironment = schedule?.environment ?? current;
  const calendars = useQuery({
    ...calendarsQuery(client, environment),
    enabled: canReadCalendars(session, calendarEnvironment),
  });

  const save = useMutation({
    mutationFn: async (f: ScheduleForm): Promise<Schedule> => {
      if (schedule) {
        return unwrap(
          await client.PUT('/schedules/{scheduleId}', {
            params: { path: { scheduleId: schedule.id }, header: { 'If-Match': ifMatch(schedule.version) } },
            body: { ...definition(f), flowId: schedule.flowId },
          }),
        );
      }
      return unwrap(
        await client.POST('/schedules', {
          body: { ...definition(f), flowId: f.flowId ?? '', status: f.status },
        }),
      );
    },
    onSuccess: (saved) => {
      queryClient.setQueryData(queryKeys.schedule(saved.id), saved);
      void queryClient.invalidateQueries({ queryKey: queryKeys.schedulesAll });
      navigate(paths.schedule(saved.id));
    },
  });

  const preview = useMutation({
    mutationFn: async (f: ScheduleForm) => {
      const d = definition(f);
      return unwrap(
        await client.POST('/schedules/preview', {
          params: { query: { environment: schedule?.environment ?? environment } },
          body: {
            recurrence: d.recurrence,
            timeZone: d.timeZone,
            calendarId: d.calendarId,
            nonBusinessDayPolicy: d.nonBusinessDayPolicy,
            count: 10,
          },
        }),
      );
    },
  });

  function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!save.isPending) save.mutate(form);
  }

  const flowOptions = (flows.data?.items ?? []).map((f) => ({ id: f.id, label: f.key }));
  const calendarOptions = [
    { id: 'none', label: t('schedule.noCalendar') },
    ...(calendars.data?.items ?? []).map((c) => ({ id: c.id, label: c.name })),
  ];
  if (form.calendarId !== '' && !calendarOptions.some((c) => c.id === form.calendarId))
    calendarOptions.push({ id: form.calendarId, label: form.calendarId });
  const hasTiming = rule.kind === 'daily' || rule.kind === 'weekly' || rule.kind === 'monthly';

  return (
    <>
      <PageBar
        current={schedule ? t('schedule.edit') : t('schedules.new')}
        parent={{
          href: schedule ? paths.schedule(schedule.id) : paths.schedules(),
          label: schedule ? schedule.name : t('schedules.heading'),
          name: t('scheduleForm.back', { name: schedule ? schedule.name : t('schedules.heading') }),
        }}
      />
      <h1>
        {schedule ? t('scheduleForm.editHeading', { name: schedule.name }) : t('scheduleForm.newHeading')}
      </h1>
      <div className="columns">
        <Form className="sections" onSubmit={onSubmit} aria-label={t('scheduleForm.label')}>
          <Section title={t('scheduleForm.section.what')} help={t('scheduleForm.section.whatHelp')}>
            <TextInput
              label={t('scheduleForm.name')}
              value={form.name}
              onChange={(name) => set({ name })}
              isRequired
              maxLength={200}
            />
            {schedule ? (
              <p>{t('scheduleForm.flowFixed', { key: schedule.flowKey })}</p>
            ) : (
              <SelectField
                label={t('scheduleForm.flow')}
                options={flowOptions}
                value={form.flowId}
                onChange={(id) => set({ flowId: id })}
                isRequired
              />
            )}
          </Section>
          <Section title={t('scheduleForm.section.when')} help={t('scheduleForm.section.whenHelp')}>
            <TextInput
              label={t('scheduleForm.timeZone')}
              description={t('scheduleForm.timeZoneHelp')}
              value={form.timeZone}
              onChange={(timeZone) => set({ timeZone })}
              isRequired
              maxLength={64}
            />
            <RadioGroup
              className="react-aria-RadioGroup choices"
              value={rule.kind}
              onChange={(v) => {
                const kind = RECURRENCE_KINDS.find((k) => k === v);
                if (kind) setRule({ kind });
              }}
            >
              <Label>{t('scheduleForm.kind')}</Label>
              <div>
                {RECURRENCE_KINDS.map((k) => (
                  <Radio key={k} value={k} aria-label={t(`recurrence.kind.${k}`)}>
                    <strong>{t(`recurrence.kind.${k}`)}</strong>
                    <small>{t(`recurrence.hint.${k}`)}</small>
                  </Radio>
                ))}
              </div>
            </RadioGroup>
            {rule.kind === 'weekly' ? (
              <div className="pills">
                <CheckGroup
                  label={t('scheduleForm.weekdays')}
                  options={WEEKDAYS.map((d) => ({ id: d, label: t(`weekday.${d}`) }))}
                  value={rule.weekdays}
                  onChange={(weekdays) => setRule({ weekdays })}
                />
              </div>
            ) : null}
            {rule.kind === 'monthly' ? (
              <>
                <RadioGroup
                  value={rule.monthMode}
                  onChange={(v) => setRule({ monthMode: v === 'businessDays' ? 'businessDays' : 'days' })}
                >
                  <Label>{t('scheduleForm.monthMode')}</Label>
                  <Radio value="days">
                    <span className="box" aria-hidden="true" />
                    {t('scheduleForm.monthMode.days')}
                  </Radio>
                  <Radio value="businessDays">
                    <span className="box" aria-hidden="true" />
                    {t('scheduleForm.monthMode.businessDays')}
                  </Radio>
                </RadioGroup>
                <TextInput
                  label={t('scheduleForm.monthDays')}
                  description={t('scheduleForm.monthDaysHelp')}
                  value={rule.monthDays}
                  onChange={(monthDays) => setRule({ monthDays })}
                />
              </>
            ) : null}
            {hasTiming ? (
              <>
                <RadioGroup
                  value={rule.timing}
                  onChange={(v) => setRule({ timing: v === 'every' ? 'every' : 'at' })}
                >
                  <Label>{t('scheduleForm.timing')}</Label>
                  <Radio value="at">
                    <span className="box" aria-hidden="true" />
                    {t('scheduleForm.timing.at')}
                  </Radio>
                  <Radio value="every">
                    <span className="box" aria-hidden="true" />
                    {t('scheduleForm.timing.every')}
                  </Radio>
                </RadioGroup>
                {rule.timing === 'at' ? (
                  <TextInput
                    label={t('scheduleForm.times')}
                    description={t('scheduleForm.timesHelp')}
                    value={rule.times}
                    onChange={(times) => setRule({ times })}
                  />
                ) : (
                  <div className="toolbar">
                    <TextInput
                      label={t('scheduleForm.everyMinutes')}
                      value={rule.everyMinutes}
                      inputMode="numeric"
                      onChange={(everyMinutes) => setRule({ everyMinutes })}
                    />
                    <TextInput
                      label={t('scheduleForm.everyFrom')}
                      value={rule.everyFrom}
                      onChange={(everyFrom) => setRule({ everyFrom })}
                    />
                    <TextInput
                      label={t('scheduleForm.everyTo')}
                      value={rule.everyTo}
                      onChange={(everyTo) => setRule({ everyTo })}
                    />
                  </div>
                )}
              </>
            ) : null}
            {rule.kind === 'once' ? (
              <TextInput
                label={t('scheduleForm.once')}
                description={t('scheduleForm.onceHelp')}
                value={rule.once}
                onChange={(once) => setRule({ once })}
              />
            ) : null}
            {rule.kind === 'cron' ? (
              <TextInput
                label={t('scheduleForm.cron')}
                description={t('scheduleForm.cronHelp')}
                value={rule.cron}
                onChange={(cron) => setRule({ cron })}
                maxLength={120}
              />
            ) : null}
            {rule.kind === 'json' ? (
              <TextAreaInput
                label={t('scheduleForm.json')}
                description={t('scheduleForm.jsonHelp')}
                value={rule.json}
                onChange={(json) => setRule({ json })}
              />
            ) : null}
            {rule.kind !== 'once' && rule.kind !== 'json' ? (
              <CheckBox
                isSelected={rule.businessDaysOnly}
                onChange={(businessDaysOnly) => setRule({ businessDaysOnly })}
              >
                {t('scheduleForm.businessDaysOnly')}
              </CheckBox>
            ) : null}
          </Section>
          <Section title={t('scheduleForm.section.calendar')} help={t('scheduleForm.section.calendarHelp')}>
            <SelectField
              label={t('scheduleForm.calendar')}
              options={calendarOptions}
              value={form.calendarId || 'none'}
              onChange={(id) => set({ calendarId: id === 'none' ? '' : id })}
            />
            <SelectField
              label={t('scheduleForm.policy')}
              options={POLICIES.map((p) => ({ id: p, label: t(`policy.${p}`) }))}
              value={form.policy}
              onChange={(policy) => set({ policy })}
            />
          </Section>
          <Section title={t('scheduleForm.section.runs')} help={t('scheduleForm.section.runsHelp')}>
            <TextInput
              label={t('scheduleForm.tolerance')}
              description={t('scheduleForm.toleranceHelp')}
              value={form.toleranceMinutes}
              inputMode="numeric"
              onChange={(toleranceMinutes) => set({ toleranceMinutes })}
            />
            <TextAreaInput
              label={t('scheduleForm.parameters')}
              description={t('scheduleForm.parametersHelp')}
              value={form.parameters}
              rows={4}
              onChange={(parameters) => set({ parameters })}
            />
            {schedule ? null : (
              <CheckBox
                isSelected={form.status === 'paused'}
                onChange={(paused) => set({ status: paused ? 'paused' : 'active' })}
              >
                {t('scheduleForm.startPaused')}
              </CheckBox>
            )}
          </Section>
          <FormError error={save.error} />
          <div className="actions save-bar">
            <Button onPress={() => preview.mutate(form)} isDisabled={preview.isPending}>
              {t('scheduleForm.preview')}
            </Button>
            <Button type="submit" className="primary" isDisabled={save.isPending}>
              {t('scheduleForm.save')}
            </Button>
          </div>
        </Form>
        <section className="panel sticky" aria-labelledby="preview-heading">
          <h2 id="preview-heading">{t('preview.heading')}</h2>
          <FormError error={preview.error} />
          {preview.data ? (
            preview.data.fires.length === 0 ? (
              <p>{t('preview.empty')}</p>
            ) : (
              <ol className="preview" aria-label={t('preview.listLabel')}>
                {preview.data.fires.map((fire) => (
                  <li key={fire.at}>
                    {t('preview.fire', { local: fire.local, viewer: formatDateTime(fire.at) })}
                  </li>
                ))}
              </ol>
            )
          ) : (
            <p className="muted">{t('preview.hint')}</p>
          )}
        </section>
      </div>
    </>
  );
}
