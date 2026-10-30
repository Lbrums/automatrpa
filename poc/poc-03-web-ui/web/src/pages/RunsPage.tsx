import { useQuery } from '@tanstack/react-query';
import { FormattedDate, FormattedMessage, useIntl } from 'react-intl';
import { Cell, Column, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { api, unwrap } from '../api/client';
import { Loading, LoadError } from './common';

export function RunsPage() {
  const intl = useIntl();
  const runs = useQuery({ queryKey: ['runs'], queryFn: async () => unwrap(await api.GET('/api/v0/runs')) });
  return (
    <section aria-labelledby="runs-title">
      <h1 id="runs-title">
        <FormattedMessage id="runs.title" />
      </h1>
      {runs.isPending ? (
        <Loading />
      ) : runs.isError ? (
        <LoadError error={runs.error} />
      ) : (
        <Table aria-label={intl.formatMessage({ id: 'runs.table' })} className="grid">
          <TableHeader>
            <Column isRowHeader>
              <FormattedMessage id="runs.col.id" />
            </Column>
            <Column>
              <FormattedMessage id="runs.col.flow" />
            </Column>
            <Column>
              <FormattedMessage id="runs.col.state" />
            </Column>
            <Column>
              <FormattedMessage id="runs.col.trigger" />
            </Column>
            <Column>
              <FormattedMessage id="runs.col.started" />
            </Column>
            <Column>
              <FormattedMessage id="runs.col.message" />
            </Column>
          </TableHeader>
          <TableBody items={runs.data}>
            {(r) => (
              <Row id={r.id} href={`/runs/${r.id}`}>
                <Cell>
                  <span data-content="user">{r.id}</span>
                </Cell>
                <Cell>
                  <span data-content="user">{r.flow}</span>
                </Cell>
                <Cell>
                  <span className={`state state-${r.state}`}>
                    <FormattedMessage id="runs.state" values={{ state: r.state }} />
                  </span>
                </Cell>
                <Cell>
                  <FormattedMessage id="runs.trigger" values={{ trigger: r.trigger }} />
                </Cell>
                <Cell>
                  <FormattedDate value={r.started_at} dateStyle="short" timeStyle="medium" />
                </Cell>
                <Cell>
                  {/* Text from step code: rendered as text only (T-09). */}
                  <span data-content="user">{r.message ?? ''}</span>
                </Cell>
              </Row>
            )}
          </TableBody>
        </Table>
      )}
    </section>
  );
}
