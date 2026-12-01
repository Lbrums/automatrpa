import { useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import {
  Button,
  Cell,
  Column,
  Row,
  Tab,
  Table,
  TableBody,
  TableHeader,
  TabList,
  TabPanel,
  Tabs,
} from 'react-aria-components';
import type { Schemas } from '../api/client';
import { healthQuery, metricsQuery } from '../api/queries';
import { useEnvironment, useServices } from '../app/context';
import { DateTime, ErrorView, Field, Loading, StateBadge } from '../components/common';
import { Icon } from '../components/Icon';
import { PageBar } from '../components/PageBar';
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
      <PageBar current={t('health.heading')} />
      <div className="head">
        <h1>{t('health.heading')}</h1>
        <div className="actions">
          <Button onPress={() => void health.refetch()} isDisabled={health.isFetching}>
            {t('health.refresh')}
          </Button>
        </div>
      </div>
      <Tabs className="tabs">
        <TabList aria-label={t('health.tabs')}>
          <Tab id="operation">{t('health.tab.operation')}</Tab>
          <Tab id="metrics">{t('metrics.heading')}</Tab>
        </TabList>
        <TabPanel id="operation">
          {health.isPending ? (
            <Loading />
          ) : health.data === undefined ? (
            <ErrorView error={health.error} onRetry={() => void health.refetch()} />
          ) : (
            <Operation health={health.data} />
          )}
        </TabPanel>
        <TabPanel id="metrics">
          <p className="muted">{t('metrics.help')}</p>
          {showMetrics ? (
            <Metrics />
          ) : (
            <Button onPress={() => setShowMetrics(true)}>{t('metrics.show')}</Button>
          )}
        </TabPanel>
      </Tabs>
    </>
  );
}

/** What asks for attention, read from the health answer; the browser measures nothing. */
function useAttention(health: Schemas['Health']): { id: string; text: string; bad: boolean }[] {
  const t = useT();
  const items: { id: string; text: string; bad: boolean }[] = [];
  if (health.database.status === 'down')
    items.push({ id: 'database', text: t('health.attention.database'), bad: true });
  for (const e of health.environments) {
    const environment = t(`environment.${e.environment}`);
    if (e.agents.lost)
      items.push({
        id: `lost-${e.environment}`,
        text: t('health.attention.lost', { count: e.agents.lost, environment }),
        bad: true,
      });
    if (e.agents.disconnected)
      items.push({
        id: `disconnected-${e.environment}`,
        text: t('health.attention.disconnected', { count: e.agents.disconnected, environment }),
        bad: false,
      });
  }
  if (health.notifications.mailConfigured === false)
    items.push({ id: 'mail', text: t('health.attention.mail'), bad: false });
  if (health.notifications.failed)
    items.push({
      id: 'failed',
      text: t('health.attention.failed', { count: health.notifications.failed }),
      bad: false,
    });
  return items;
}

function Operation({ health }: { health: Schemas['Health'] }) {
  const t = useT();
  const attention = useAttention(health);
  return (
    <>
      <div className="verdict" data-status={health.status}>
        <StateBadge kind="health" state={health.status} />
        <p>
          <strong>{t(`health.verdict.${health.status}`)}</strong>
        </p>
        <dl>
          <Field label={t('health.version')}>{health.version}</Field>
          <Field label={t('health.checkedAt')}>
            <DateTime value={health.checkedAt} />
          </Field>
        </dl>
      </div>
      {attention.length > 0 ? (
        <section aria-labelledby="health-attention">
          <h2 id="health-attention">{t('health.attention.heading')}</h2>
          {attention.map((a) => (
            <div key={a.id} className={a.bad ? 'callout bad' : 'callout'}>
              <Icon name="alert" />
              <div>
                <p>{a.text}</p>
              </div>
            </div>
          ))}
        </section>
      ) : null}
      <section aria-labelledby="health-environments">
        <h2 id="health-environments">{t('health.environments')}</h2>
        <div className="table-card">
          <Table aria-label={t('health.environmentsLabel')} className="table panel-table">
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
              items={health.environments.map((e) => ({ ...e, id: e.environment }))}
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
        </div>
      </section>
      <div className="pair">
        <section className="panel" aria-labelledby="health-services">
          <h2 id="health-services">{t('health.services')}</h2>
          <dl className="properties">
            <Field label={t('health.core')}>
              <StateBadge kind="health" state={health.core.status ?? 'unknown'} />
            </Field>
            <Field label={t('health.database')}>
              <StateBadge kind="health" state={health.database.status ?? 'unknown'} />
            </Field>
            <Field label={t('health.notifications')}>
              <StateBadge kind="health" state={health.notifications.status ?? 'unknown'} />
            </Field>
          </dl>
        </section>
        <section className="panel" aria-labelledby="health-mail">
          <h2 id="health-mail">{t('health.mail')}</h2>
          <dl className="properties">
            <Field label={t('health.mailConfigured')}>
              {health.notifications.mailConfigured === undefined
                ? t('health.unknown')
                : health.notifications.mailConfigured
                  ? t('health.yes')
                  : t('health.no')}
            </Field>
            <Field label={t('health.pending')}>{health.notifications.pending ?? t('health.unknown')}</Field>
            <Field label={t('health.failed')}>{health.notifications.failed ?? t('health.unknown')}</Field>
            <Field label={t('health.oldestPending')}>
              <DateTime value={health.notifications.oldestPendingAt} />
            </Field>
          </dl>
        </section>
      </div>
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
      <div className="table-card">
        <Table aria-label={t('metrics.tableLabel')} className="table panel-table metrics">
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
      </div>
      {samples.length >= MAX_SAMPLES ? (
        <p className="muted">{t('metrics.truncated', { max: MAX_SAMPLES })}</p>
      ) : null}
    </>
  );
}
