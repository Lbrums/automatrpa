import { useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import { Button, Cell, Column, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { healthQuery, metricsQuery } from '../api/queries';
import { useEnvironment, useServices } from '../app/context';
import { DateTime, ErrorView, Field, Loading, StateBadge } from '../components/common';
import { useT } from '../i18n/I18n';

/** At most this many samples are listed; the full text stays at GET /metrics for a scraper. */
const MAX_SAMPLES = 300;

export interface MetricSample {
  id: string;
  name: string;
  labels: string;
  value: string;
}

/** The samples of a Prometheus text exposition (format 0.0.4): comments and malformed lines are skipped. */
export function parseMetrics(text: string): MetricSample[] {
  const samples: MetricSample[] = [];
  for (const line of text.split('\n')) {
    if (samples.length >= MAX_SAMPLES) break;
    const m = /^([a-zA-Z_:][a-zA-Z0-9_:]*)(\{.*\})?\s+(\S+)(?:\s+\S+)?\s*$/.exec(line);
    if (!m?.[1] || !m[3]) continue;
    samples.push({ id: `${samples.length}`, name: m[1], labels: m[2] ?? '', value: m[3] });
  }
  return samples;
}

/** GET /health (RNF-006) and a summary of GET /metrics (RF-015), for metrics.read. */
export function HealthPage() {
  const t = useT();
  const { client } = useServices();
  const health = useQuery(healthQuery(client));
  const [showMetrics, setShowMetrics] = useState(false);

  return (
    <>
      <h1>{t('health.heading')}</h1>
      <div className="actions">
        <Button onPress={() => void health.refetch()} isDisabled={health.isFetching}>
          {t('health.refresh')}
        </Button>
      </div>
      {health.isPending ? (
        <Loading />
      ) : health.data === undefined ? (
        <ErrorView error={health.error} onRetry={() => void health.refetch()} />
      ) : (
        <>
          <dl className="fields">
            <Field label={t('health.status')}>
              <StateBadge kind="health" state={health.data.status} />
            </Field>
            <Field label={t('health.core')}>
              <StateBadge kind="health" state={health.data.core.status ?? 'unknown'} />
            </Field>
            <Field label={t('health.database')}>
              <StateBadge kind="health" state={health.data.database.status ?? 'unknown'} />
            </Field>
            <Field label={t('health.notifications')}>
              <StateBadge kind="health" state={health.data.notifications.status ?? 'unknown'} />
            </Field>
            <Field label={t('health.version')}>{health.data.version}</Field>
            <Field label={t('health.checkedAt')}>
              <DateTime value={health.data.checkedAt} />
            </Field>
          </dl>
          <section aria-labelledby="health-notifications">
            <h2 id="health-notifications">{t('health.notifications')}</h2>
            <dl className="fields">
              <Field label={t('health.mailConfigured')}>
                {health.data.notifications.mailConfigured === undefined
                  ? t('health.unknown')
                  : health.data.notifications.mailConfigured
                    ? t('health.yes')
                    : t('health.no')}
              </Field>
              <Field label={t('health.pending')}>
                {health.data.notifications.pending ?? t('health.unknown')}
              </Field>
              <Field label={t('health.failed')}>
                {health.data.notifications.failed ?? t('health.unknown')}
              </Field>
              <Field label={t('health.oldestPending')}>
                <DateTime value={health.data.notifications.oldestPendingAt} />
              </Field>
            </dl>
          </section>
          <section aria-labelledby="health-environments">
            <h2 id="health-environments">{t('health.environments')}</h2>
            <Table aria-label={t('health.environmentsLabel')} className="table">
              <TableHeader>
                <Column isRowHeader>{t('health.column.environment')}</Column>
                <Column>{t('health.column.status')}</Column>
                <Column>{t('health.column.connected')}</Column>
                <Column>{t('health.column.draining')}</Column>
                <Column>{t('health.column.disconnected')}</Column>
                <Column>{t('health.column.lost')}</Column>
                <Column>{t('health.column.slots')}</Column>
              </TableHeader>
              <TableBody
                items={health.data.environments.map((e) => ({ ...e, id: e.environment }))}
                renderEmptyState={() => t('health.noEnvironments')}
              >
                {(e) => (
                  <Row id={e.id}>
                    <Cell>{t(`environment.${e.environment}`)}</Cell>
                    <Cell>
                      <StateBadge kind="health" state={e.status} />
                    </Cell>
                    <Cell>{e.agents.connected ?? 0}</Cell>
                    <Cell>{e.agents.draining ?? 0}</Cell>
                    <Cell>{e.agents.disconnected ?? 0}</Cell>
                    <Cell>{e.agents.lost ?? 0}</Cell>
                    <Cell>{e.agents.slots ?? 0}</Cell>
                  </Row>
                )}
              </TableBody>
            </Table>
          </section>
        </>
      )}
      <section aria-labelledby="metrics-heading">
        <h2 id="metrics-heading">{t('metrics.heading')}</h2>
        <p className="muted">{t('metrics.help')}</p>
        {showMetrics ? (
          <Metrics />
        ) : (
          <Button onPress={() => setShowMetrics(true)}>{t('metrics.show')}</Button>
        )}
      </section>
    </>
  );
}

function Metrics() {
  const t = useT();
  const { client } = useServices();
  const { environment } = useEnvironment();
  const metrics = useQuery(metricsQuery(client, environment));
  if (metrics.isPending) return <Loading />;
  if (metrics.data === undefined)
    return <ErrorView error={metrics.error} onRetry={() => void metrics.refetch()} />;
  const samples = parseMetrics(metrics.data);
  return (
    <>
      <div className="actions">
        <Button onPress={() => void metrics.refetch()} isDisabled={metrics.isFetching}>
          {t('metrics.refresh')}
        </Button>
      </div>
      <Table aria-label={t('metrics.tableLabel')} className="table metrics">
        <TableHeader>
          <Column isRowHeader>{t('metrics.column.name')}</Column>
          <Column>{t('metrics.column.labels')}</Column>
          <Column>{t('metrics.column.value')}</Column>
        </TableHeader>
        <TableBody items={samples} renderEmptyState={() => t('metrics.empty')}>
          {(s) => (
            <Row id={s.id}>
              <Cell>{s.name}</Cell>
              <Cell>{s.labels}</Cell>
              <Cell>{s.value}</Cell>
            </Row>
          )}
        </TableBody>
      </Table>
      {samples.length >= MAX_SAMPLES ? (
        <p className="muted">{t('metrics.truncated', { max: MAX_SAMPLES })}</p>
      ) : null}
    </>
  );
}
