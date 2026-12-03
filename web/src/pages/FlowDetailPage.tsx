// GET /flows/{id} and what the API tells about it, in sections: overview, steps, inputs and outputs, variables,
// versions, schedules, runs and notifications (RF-001, RF-008, RF-016, RF-027, RF-028).
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useState, type ReactNode } from 'react';
import { Button, Cell, Column, Form, Link, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { ifMatch, unwrap, type Schemas } from '../api/client';
import {
  flowContentQuery,
  flowQuery,
  flowSettingsQuery,
  flowVersionsQuery,
  queryKeys,
  runsQuery,
  schedulesQuery,
  stateVariablesQuery,
} from '../api/queries';
import { useEnvironment, useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { paths, type FlowSection } from '../app/router';
import {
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
import { SelectField, TextInput } from '../components/forms';
import { PageBar } from '../components/PageBar';
import { diffLines } from '../flow/diff';
import { allSteps, readFlow, type FlowModel } from '../flow/model';
import { Studio } from '../flow/Studio';
import { useT } from '../i18n/I18n';
import { FlowNotifications } from './FlowNotificationsPage';
import { FlowState } from './FlowsPage';
import { RecurrenceLabel } from './SchedulesPage';

type Flow = Schemas['Flow'];

export default function FlowDetailPage({ flowId, section }: { flowId: string; section: FlowSection }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const query = useQuery(flowQuery(client, flowId));
  const flow = query.data;
  if (query.isPending) return <Loading />;
  if (flow === undefined) return <ErrorView error={query.error} onRetry={() => void query.refetch()} />;
  const scope = { environment: flow.environment, folderId: flow.folderId };
  const editable = flow.environment === 'development' && !flow.archivedAt && can(session, 'ide.use', scope);
  const sections: FlowSection[] = [
    'overview',
    'steps',
    'io',
    'variables',
    'versions',
    'schedules',
    'runs',
    ...(can(session, 'flow.settings.manage', scope) ? (['notifications'] as const) : []),
  ];
  return (
    <>
      <PageBar
        current={flow.key}
        parent={{ href: paths.flows(), label: t('flows.heading'), name: t('notifications.back') }}
      />
      <div className="head">
        <h1>{flow.key}</h1>
        {flow.activeVersion ? (
          <span className="tag">{t('flows.activeVersion', { number: flow.activeVersion.number })}</span>
        ) : null}
        <FlowState flow={flow} />
        {editable ? (
          <Link
            className="button-link primary"
            href={paths.ideFlow(flow.id)}
            aria-label={t('flows.editLabel', { key: flow.key })}
          >
            {t('flow.edit')}
          </Link>
        ) : null}
      </div>
      {flow.description ? <p className="lede">{flow.description}</p> : null}
      {!editable && flow.environment !== 'development' ? <p className="muted">{t('flow.readOnly')}</p> : null}
      <nav className="section-nav" aria-label={t('flow.sections')}>
        {sections.map((s) => (
          <Link
            key={s}
            href={paths.flow(flow.id, s)}
            {...(s === section ? { 'aria-current': 'page' as const } : {})}
          >
            {t(`flow.section.${s}`)}
          </Link>
        ))}
      </nav>
      <Section flow={flow} section={section} />
    </>
  );
}

function Section({ flow, section }: { flow: Flow; section: FlowSection }) {
  switch (section) {
    case 'overview':
      return <Overview flow={flow} />;
    case 'steps':
      return (
        <WithModel flow={flow}>
          {(model, text) => (
            <Studio
              model={model}
              initialView="visual"
              code={
                <pre className="code source" tabIndex={0}>
                  {text}
                </pre>
              }
            />
          )}
        </WithModel>
      );
    case 'io':
      return <WithModel flow={flow}>{(model) => <InputsOutputs model={model} />}</WithModel>;
    case 'variables':
      return <WithModel flow={flow}>{(model) => <Variables flow={flow} model={model} />}</WithModel>;
    case 'versions':
      return <Versions flow={flow} />;
    case 'schedules':
      return <Schedules flow={flow} />;
    case 'runs':
      return <Runs flow={flow} />;
    case 'notifications':
      return <FlowNotifications flowId={flow.id} />;
  }
}

/** The active version's text, read once and drawn. */
function WithModel({
  flow,
  children,
}: {
  flow: Flow;
  children: (model: FlowModel, text: string) => ReactNode;
}) {
  const t = useT();
  const { client } = useServices();
  const id = flow.activeVersion?.id;
  const content = useQuery({ ...flowContentQuery(client, id ?? ''), enabled: id !== undefined });
  if (id === undefined) return <p className="muted">{t('flow.noVersion')}</p>;
  if (content.isPending) return <Loading />;
  if (content.data === undefined)
    return <ErrorView error={content.error} onRetry={() => void content.refetch()} />;
  return <>{children(readFlow(content.data), content.data)}</>;
}

function SimpleTable<T extends { id: string }>({
  label,
  columns,
  items,
  empty,
  cells,
}: {
  label: string;
  columns: string[];
  items: T[];
  empty: string;
  cells: (item: T) => ReactNode[];
}) {
  return (
    <div className="table-card">
      <Table aria-label={label} className="table panel-table">
        <TableHeader>
          {columns.map((c, i) => (
            <Column key={c} isRowHeader={i === 0}>
              {c}
            </Column>
          ))}
        </TableHeader>
        <TableBody items={items} renderEmptyState={() => empty} dependencies={[cells]}>
          {(item) => (
            <Row id={item.id}>
              {cells(item).map((content, i) => (
                <Cell key={i}>{content}</Cell>
              ))}
            </Row>
          )}
        </TableBody>
      </Table>
    </div>
  );
}

function RecentRuns({ flow }: { flow: Flow }) {
  const t = useT();
  const { client } = useServices();
  const { environment } = useEnvironment();
  const runs = useQuery(runsQuery(client, { environment, flow: flow.id, sort: '-requestedAt' }));
  if (runs.isPending) return <Loading />;
  if (runs.data === undefined) return <ErrorView error={runs.error} onRetry={() => void runs.refetch()} />;
  return (
    <SimpleTable
      label={t('flow.recentRuns')}
      columns={[t('runs.column.state'), t('runs.column.requestedAt'), t('runs.column.trigger')]}
      items={runs.data.items.slice(0, 5)}
      empty={t('runs.empty')}
      cells={(run) => [
        <StateBadge key="s" kind="run" state={run.state} />,
        <Link key="r" href={paths.run(run.id)}>
          <DateTime value={run.requestedAt} />
        </Link>,
        t(`trigger.${run.triggerKind}`),
      ]}
    />
  );
}

function Overview({ flow }: { flow: Flow }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const { environment } = useEnvironment();
  const schedules = useQuery(schedulesQuery(client, environment, flow.id, undefined));
  const next = (schedules.data?.items ?? [])
    .filter((s) => s.nextFireAt)
    .sort((a, b) => Date.parse(a.nextFireAt ?? '') - Date.parse(b.nextFireAt ?? ''))[0];
  const manage = can(session, 'flow.settings.manage', {
    environment: flow.environment,
    folderId: flow.folderId,
  });
  return (
    <>
      <dl className="facts">
        <Field label={t('flow.nextRun')}>
          {next ? <DateTime value={next.nextFireAt} /> : t('flow.noNextRun')}
        </Field>
        <Field label={t('flows.column.activeVersion')}>
          {flow.activeVersion
            ? t('flows.activeVersion', { number: flow.activeVersion.number })
            : t('flows.noActiveVersion')}
        </Field>
        <Field label={t('flow.publishedAt')}>
          <DateTime value={flow.activeVersion?.createdAt} />
        </Field>
        <Field label={t('flows.column.environment')}>{t(`environment.${flow.environment}`)}</Field>
      </dl>
      <div className="columns">
        <div>
          <section aria-labelledby="flow-how">
            <h2 id="flow-how">{t('flow.how')}</h2>
            <WithModel flow={flow}>
              {(model) => (
                <>
                  <ol className="summary-steps">
                    {model.steps.map((s) => (
                      <li key={s.id}>
                        <strong>{s.id}</strong>
                        <small>{s.kind === 'step' ? s.uses : t(`studio.kind.${s.kind}`)}</small>
                      </li>
                    ))}
                  </ol>
                  <Link href={paths.flow(flow.id, 'steps')}>{t('flow.openSteps')}</Link>
                </>
              )}
            </WithModel>
          </section>
          <section aria-labelledby="flow-recent">
            <h2 id="flow-recent">{t('flow.recentRuns')}</h2>
            <RecentRuns flow={flow} />
          </section>
        </div>
        <div>
          {manage ? <Settings flow={flow} /> : null}
          {flow.activeVersion ? (
            <WithModel flow={flow}>{(model) => <Dependencies model={model} />}</WithModel>
          ) : null}
        </div>
      </div>
    </>
  );
}

function Dependencies({ model }: { model: FlowModel }) {
  const t = useT();
  const steps = allSteps([...model.steps, ...model.finallySteps]).map((s) => s.step);
  const credentials = [...new Set(steps.flatMap((s) => s.credentials.map(([, name]) => name)))];
  const types = [...new Set(steps.map((s) => s.uses).filter(Boolean))];
  return (
    <section className="panel" aria-labelledby="flow-depends">
      <h2 id="flow-depends">{t('flow.depends')}</h2>
      <h3>{t('studio.credentials')}</h3>
      {credentials.length === 0 ? <p className="muted">{t('flow.none')}</p> : null}
      <ul>
        {credentials.map((c) => (
          <li key={c}>
            <code>{c}</code>
          </li>
        ))}
      </ul>
      <h3>{t('flow.stepTypes')}</h3>
      <ul>
        {types.map((c) => (
          <li key={c}>
            <code>{c}</code>
          </li>
        ))}
      </ul>
    </section>
  );
}

type Overlap = NonNullable<Schemas['FlowSettings']['overlapPolicy']>;
type Priority = NonNullable<Schemas['FlowSettings']['defaultPriority']>;
const OVERLAPS: readonly Overlap[] = ['queue', 'allow', 'drop'];
const PRIORITIES: readonly Priority[] = ['low', 'normal', 'high'];

/** A whole number as a number, empty as no limit; anything else goes as typed, for the API to refuse. */
function optional(text: string, factor = 1): number | null {
  const trimmed = text.trim();
  if (trimmed === '') return null;
  return (/^\d{1,9}$/.test(trimmed) ? Number(trimmed) * factor : trimmed) as number;
}

/** GET and PUT /flows/{id}/settings (RF-008). */
function Settings({ flow }: { flow: Flow }) {
  const t = useT();
  const { client } = useServices();
  const query = useQuery(flowSettingsQuery(client, flow.id));
  return (
    <section className="panel" aria-labelledby="flow-settings">
      <h2 id="flow-settings">{t('settings.heading')}</h2>
      {query.isPending ? (
        <Loading />
      ) : query.data === undefined ? (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      ) : (
        <SettingsForm key={query.data.etag} flowId={flow.id} stored={query.data} />
      )}
    </section>
  );
}

function SettingsForm({
  flowId,
  stored,
}: {
  flowId: string;
  stored: { settings: Schemas['FlowSettings']; etag: string };
}) {
  const t = useT();
  const { client } = useServices();
  const queryClient = useQueryClient();
  const s = stored.settings;
  const [overlap, setOverlap] = useState<Overlap>(s.overlapPolicy ?? 'queue');
  const [priority, setPriority] = useState<Priority>(s.defaultPriority ?? 'normal');
  const [limit, setLimit] = useState(s.maxConcurrentRuns == null ? '' : String(s.maxConcurrentRuns));
  const [wait, setWait] = useState(
    s.maxQueueWaitMs == null ? '' : String(Math.round(s.maxQueueWaitMs / 60_000)),
  );
  const save = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.PUT('/flows/{flowId}/settings', {
          params: { path: { flowId }, header: { 'If-Match': stored.etag } },
          body: {
            overlapPolicy: overlap,
            defaultPriority: priority,
            maxConcurrentRuns: optional(limit),
            maxQueueWaitMs: optional(wait, 60_000),
          },
        }),
      ),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: queryKeys.flowSettings(flowId) }),
  });
  return (
    <Form
      className="form-grid"
      aria-labelledby="flow-settings"
      onSubmit={(e) => {
        e.preventDefault();
        if (!save.isPending) save.mutate();
      }}
    >
      <SelectField
        label={t('settings.overlap')}
        options={OVERLAPS.map((o) => ({ id: o, label: t(`overlap.${o}`) }))}
        value={overlap}
        onChange={setOverlap}
      />
      <TextInput label={t('settings.limit')} value={limit} onChange={setLimit} inputMode="numeric" />
      <TextInput label={t('settings.wait')} value={wait} onChange={setWait} inputMode="numeric" />
      <SelectField
        label={t('settings.priority')}
        options={PRIORITIES.map((p) => ({ id: p, label: t(`priority.${p}`) }))}
        value={priority}
        onChange={setPriority}
      />
      <FormError error={save.error} />
      <div className="actions">
        <Button type="submit" isDisabled={save.isPending}>
          {t('settings.save')}
        </Button>
      </div>
    </Form>
  );
}

function InputsOutputs({ model }: { model: FlowModel }) {
  const t = useT();
  return (
    <>
      <section aria-labelledby="flow-params">
        <h2 id="flow-params">{t('io.inputs')}</h2>
        <SimpleTable
          label={t('io.inputs')}
          columns={[
            t('calendar.name'),
            t('io.type'),
            t('io.required'),
            t('io.default'),
            t('flows.column.description'),
          ]}
          items={model.params.map((p) => ({ ...p, id: p.name }))}
          empty={t('flow.none')}
          cells={(p) => [
            <code key="n">{p.name}</code>,
            <span key="t" className="tag">
              {p.type}
            </span>,
            p.required ? t('health.yes') : t('health.no'),
            p.fallback,
            p.description,
          ]}
        />
      </section>
      <section aria-labelledby="flow-outputs">
        <h2 id="flow-outputs">{t('io.outputs')}</h2>
        <SimpleTable
          label={t('io.outputs')}
          columns={[t('calendar.name'), t('io.source')]}
          items={model.outputs.map(([name, source]) => ({ id: name, source }))}
          empty={t('flow.none')}
          cells={(o) => [<code key="n">{o.id}</code>, <code key="s">{o.source}</code>]}
        />
      </section>
    </>
  );
}

function Variables({ flow, model }: { flow: Flow; model: FlowModel }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  // state.manage is the administrator's, on the whole environment (RF-028).
  const sees = session.roles.some(
    (r) => r.role === 'administrator' && r.environment === flow.environment && r.folderId == null,
  );
  const stored = useQuery({
    ...stateVariablesQuery(client, flow.environment, flow.id),
    enabled: sees && model.variables.length > 0,
  });
  const current = (name: string) => {
    const found = stored.data?.items.find((v) => v.name === name && v.scope === 'flow');
    return found ? JSON.stringify(found.value) : undefined;
  };
  const steps = allSteps([...model.steps, ...model.finallySteps]).map((s) => s.step);
  const credentials = new Map<string, string[]>();
  for (const s of steps)
    for (const [, name] of s.credentials) credentials.set(name, [...(credentials.get(name) ?? []), s.id]);
  return (
    <>
      <section aria-labelledby="flow-state">
        <h2 id="flow-state">{t('variables.state')}</h2>
        {!sees ? <p className="muted">{t('variables.restricted')}</p> : null}
        <FormError error={stored.error} />
        <SimpleTable
          label={t('variables.state')}
          columns={[t('calendar.name'), t('io.type'), t('io.default'), t('variables.current')]}
          items={model.variables.map((v) => ({ ...v, id: v.name, current: current(v.name) }))}
          empty={t('flow.none')}
          cells={(v) => [
            <code key="n">{v.id}</code>,
            <span key="t" className="tag">
              {v.type}
            </span>,
            v.fallback,
            v.current ?? <span aria-hidden="true">—</span>,
          ]}
        />
      </section>
      <section aria-labelledby="flow-credentials">
        <h2 id="flow-credentials">{t('studio.credentials')}</h2>
        <p className="muted">{t('studio.secretNote')}</p>
        <SimpleTable
          label={t('studio.credentials')}
          columns={[t('calendar.name'), t('variables.usedBy')]}
          items={[...credentials].map(([id, used]) => ({ id, used }))}
          empty={t('flow.none')}
          cells={(c) => [<code key="n">{c.id}</code>, c.used.join(', ')]}
        />
      </section>
    </>
  );
}

function Versions({ flow }: { flow: Flow }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const { mixed } = useEnvironment();
  const queryClient = useQueryClient();
  const pages = usePages();
  const versions = useQuery(flowVersionsQuery(client, flow.id, pages.cursor));
  const [compare, setCompare] = useState<{ id: string; number: number } | undefined>(undefined);
  const scope = { environment: flow.environment, folderId: flow.folderId };
  const active = flow.activeVersion;
  const refresh = () => queryClient.invalidateQueries({ queryKey: queryKeys.flow(flow.id) });

  const activate = useMutation({
    mutationFn: async (versionId: string) =>
      unwrap(
        await client.PUT('/flows/{flowId}/active-version', {
          params: { path: { flowId: flow.id }, header: { 'If-Match': ifMatch(flow.version) } },
          body: { versionId },
        }),
      ),
    onSuccess: refresh,
  });
  const revert = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.POST('/flows/{flowId}/revert', {
          params: { path: { flowId: flow.id }, header: { 'If-Match': ifMatch(flow.version) } },
        }),
      ),
    onSuccess: refresh,
  });
  const promote = useMutation({
    mutationFn: async () => unwrap(await client.POST('/promotions', { body: { flowId: flow.id } })),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: queryKeys.promotionsAll }),
  });

  if (versions.isPending) return <Loading />;
  if (versions.data === undefined)
    return <ErrorView error={versions.error} onRetry={() => void versions.refetch()} />;
  const canActivate = flow.environment === 'development' && can(session, 'ide.use', scope);
  const canRevert = flow.environment === 'production' && can(session, 'promotion.approve', scope);
  const canPromote =
    mixed && flow.environment === 'development' && active && can(session, 'promotion.request', scope);
  return (
    <div className="columns">
      <div>
        <FormError error={activate.error ?? revert.error ?? promote.error} />
        {promote.isSuccess ? (
          <p className="notice" role="status">
            {t('versions.promoted')} <Link href={paths.promotions()}>{t('versions.openPromotions')}</Link>
          </p>
        ) : null}
        <ul className="versions" aria-label={t('flow.section.versions')}>
          {versions.data.items.map((v) => (
            <li key={v.id}>
              <span className="tag">{t('flows.activeVersion', { number: v.number })}</span>
              <span>
                <strong>{v.createdBy ?? t('health.unknown')}</strong>
                <small>
                  <DateTime value={v.createdAt} />
                </small>
              </span>
              {v.id === active?.id ? <span className="tag">{t('versions.active')}</span> : null}
              <span className="row-actions">
                {active && v.id !== active.id ? (
                  <Button
                    className="small-button"
                    aria-label={t('versions.compareLabel', { number: v.number })}
                    onPress={() => setCompare(v)}
                  >
                    {t('versions.compare')}
                  </Button>
                ) : null}
                {canActivate && v.id !== active?.id ? (
                  <Button
                    className="small-button"
                    isDisabled={activate.isPending}
                    aria-label={t('versions.activateLabel', { number: v.number })}
                    onPress={() => activate.mutate(v.id)}
                  >
                    {t('versions.activate')}
                  </Button>
                ) : null}
              </span>
            </li>
          ))}
        </ul>
        <Pager
          nextCursor={versions.data.page.nextCursor}
          isFirst={pages.isFirst}
          onNext={pages.next}
          onFirst={pages.first}
        />
        <div className="actions">
          {canRevert ? (
            <Button isDisabled={revert.isPending} onPress={() => revert.mutate()}>
              {t('versions.revert')}
            </Button>
          ) : null}
          {canPromote ? (
            <Button isDisabled={promote.isPending} onPress={() => promote.mutate()}>
              {t('versions.promote')}
            </Button>
          ) : null}
        </div>
      </div>
      <section className="panel" aria-labelledby="version-compare">
        <h2 id="version-compare">{t('versions.comparison')}</h2>
        {compare && active ? (
          <Comparison from={compare} to={active} />
        ) : (
          <p className="muted">{t('versions.compareHint')}</p>
        )}
      </section>
    </div>
  );
}

function Comparison({
  from,
  to,
}: {
  from: { id: string; number: number };
  to: { id: string; number: number };
}) {
  const t = useT();
  const { client } = useServices();
  const before = useQuery(flowContentQuery(client, from.id));
  const after = useQuery(flowContentQuery(client, to.id));
  if (before.isPending || after.isPending) return <Loading />;
  if (before.data === undefined || after.data === undefined)
    return <ErrorView error={before.error ?? after.error} />;
  const lines = diffLines(before.data, after.data);
  return (
    <>
      <p>{t('versions.between', { from: from.number, to: to.number })}</p>
      {lines === undefined ? (
        <p className="muted">{t('versions.tooLarge')}</p>
      ) : lines.every((l) => l.kind === 'same') ? (
        <p className="muted">{t('versions.identical')}</p>
      ) : (
        <pre className="code diff" tabIndex={0}>
          {lines.map((l, i) => (
            <span key={i} data-kind={l.kind}>
              {l.kind === 'removed' ? '- ' : l.kind === 'added' ? '+ ' : '  '}
              {l.text}
              {'\n'}
            </span>
          ))}
        </pre>
      )}
    </>
  );
}

function Schedules({ flow }: { flow: Flow }) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const { environment } = useEnvironment();
  const pages = usePages();
  const query = useQuery(schedulesQuery(client, environment, flow.id, pages.cursor));
  if (query.isPending) return <Loading />;
  if (query.data === undefined) return <ErrorView error={query.error} onRetry={() => void query.refetch()} />;
  return (
    <>
      {can(session, 'schedule.manage', { environment: flow.environment, folderId: flow.folderId }) ? (
        <p className="actions">
          <Link className="button-link" href={paths.scheduleNew({ flowId: flow.id })}>
            {t('schedules.new')}
          </Link>
        </p>
      ) : null}
      <SimpleTable
        label={t('schedules.tableLabel')}
        columns={[
          t('schedules.column.name'),
          t('schedules.column.status'),
          t('schedules.column.recurrence'),
          t('schedules.column.nextFireLocal'),
        ]}
        items={query.data.items}
        empty={t('schedules.empty')}
        cells={(s) => [
          <Link key="n" href={paths.schedule(s.id)}>
            {s.name}
          </Link>,
          <StateBadge key="s" kind="schedule" state={s.status} />,
          <RecurrenceLabel key="r" rule={s.recurrence} />,
          <ZonedTime key="z" value={s.nextFireLocal} />,
        ]}
      />
      <Pager
        nextCursor={query.data.page.nextCursor}
        isFirst={pages.isFirst}
        onNext={pages.next}
        onFirst={pages.first}
      />
    </>
  );
}

function Runs({ flow }: { flow: Flow }) {
  const t = useT();
  return (
    <>
      <p>
        <Link href={paths.runs({ flow: flow.id, flowKey: flow.key })}>{t('flow.allRuns')}</Link>
      </p>
      <RecentRuns flow={flow} />
    </>
  );
}
