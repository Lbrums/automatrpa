import { useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import {
  Cell,
  Column,
  Input,
  Label,
  Link,
  Row,
  SearchField,
  Table,
  TableBody,
  TableHeader,
} from 'react-aria-components';
import { flowsQuery } from '../api/queries';
import { useEnvironment, useServices } from '../app/context';
import { paths } from '../app/router';
import { ErrorView, Loading, Pager, StaleNotice } from '../components/common';
import { useT } from '../i18n/I18n';

/** GET /flows: the flows visible to the user (RF-016). */
export function FlowsPage() {
  const t = useT();
  const { client } = useServices();
  const { environment } = useEnvironment();
  const [q, setQ] = useState('');
  const [search, setSearch] = useState('');
  const [cursors, setCursors] = useState<string[]>([]);
  const cursor = cursors.at(-1);
  const query = useQuery(flowsQuery(client, { environment, q: search || undefined, cursor }));

  return (
    <>
      <h1>{t('flows.heading')}</h1>
      <div className="toolbar">
        <SearchField
          value={q}
          onChange={setQ}
          onSubmit={(value) => {
            setCursors([]);
            setSearch(value.trim());
          }}
          onClear={() => {
            setCursors([]);
            setSearch('');
          }}
        >
          <Label>{t('flows.search')}</Label>
          <Input maxLength={64} />
        </SearchField>
      </div>
      {query.isPending ? (
        <Loading />
      ) : query.data === undefined ? (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      ) : (
        <>
          <StaleNotice error={query.isError ? query.error : null} />
          <Table aria-label={t('flows.tableLabel')} className="table">
            <TableHeader>
              <Column isRowHeader>{t('flows.column.key')}</Column>
              <Column>{t('flows.column.description')}</Column>
              <Column>{t('flows.column.activeVersion')}</Column>
              <Column>{t('flows.column.environment')}</Column>
              <Column>{t('flows.column.status')}</Column>
            </TableHeader>
            <TableBody items={query.data.items} renderEmptyState={() => t('flows.empty')}>
              {(flow) => (
                <Row id={flow.id}>
                  <Cell textValue={flow.key}>
                    <Link
                      href={paths.runs({ flow: flow.id, flowKey: flow.key })}
                      aria-label={t('flows.viewRuns', { key: flow.key })}
                    >
                      {flow.key}
                    </Link>
                  </Cell>
                  <Cell>{flow.description ?? ''}</Cell>
                  <Cell>
                    {flow.activeVersion
                      ? t('flows.activeVersion', { number: flow.activeVersion.number })
                      : t('flows.noActiveVersion')}
                  </Cell>
                  <Cell>{t(`environment.${flow.environment}`)}</Cell>
                  <Cell>{flow.archivedAt ? t('flows.archived') : t('flows.active')}</Cell>
                </Row>
              )}
            </TableBody>
          </Table>
          <Pager
            nextCursor={query.data.page.nextCursor}
            isFirst={cursors.length === 0}
            onNext={(next) => setCursors((c) => [...c, next])}
            onFirst={() => setCursors([])}
          />
        </>
      )}
    </>
  );
}
