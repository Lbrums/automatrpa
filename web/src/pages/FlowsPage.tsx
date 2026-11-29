import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useState } from 'react';
import {
  Button,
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
import { unwrap } from '../api/client';
import { flowsQuery, queryKeys } from '../api/queries';
import { useEnvironment, useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { navigate, paths } from '../app/router';
import { ErrorView, FormError, Loading, Pager, StaleNotice } from '../components/common';
import { useT } from '../i18n/I18n';

/** GET /flows: the flows visible to the user (RF-016). In mixed mode a developer asks to promote the active
 * version of a development flow to production (POST /promotions, RF-027); a failed check lists its problems. */
export function FlowsPage() {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const { environment, mixed } = useEnvironment();
  const queryClient = useQueryClient();
  const [q, setQ] = useState('');
  const [promoteError, setPromoteError] = useState<unknown>(undefined);
  const [promoting, setPromoting] = useState(false);

  async function promote(flowId: string) {
    if (promoting) return;
    setPromoting(true);
    setPromoteError(undefined);
    try {
      unwrap(await client.POST('/promotions', { body: { flowId } }));
      await queryClient.invalidateQueries({ queryKey: queryKeys.promotionsAll });
      navigate(paths.promotions());
    } catch (err) {
      setPromoteError(err);
    } finally {
      setPromoting(false);
    }
  }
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
      <FormError error={promoteError} />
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
              <Column>{t('flows.column.more')}</Column>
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
                  <Cell>
                    <span className="actions">
                      <Link
                        href={paths.schedules({ flowId: flow.id })}
                        aria-label={t('flows.schedules', { key: flow.key })}
                      >
                        {t('flows.schedulesShort')}
                      </Link>
                      {can(session, 'flow.settings.manage', {
                        environment: flow.environment,
                        folderId: flow.folderId,
                      }) ? (
                        <Link
                          href={paths.flowNotifications(flow.id)}
                          aria-label={t('flows.notifications', { key: flow.key })}
                        >
                          {t('flows.notificationsShort')}
                        </Link>
                      ) : null}
                      {flow.environment === 'development' &&
                      !flow.archivedAt &&
                      can(session, 'ide.use', { environment: flow.environment, folderId: flow.folderId }) ? (
                        <Link
                          href={paths.ideFlow(flow.id)}
                          aria-label={t('flows.editLabel', { key: flow.key })}
                        >
                          {t('flows.edit')}
                        </Link>
                      ) : null}
                      {mixed &&
                      flow.environment === 'development' &&
                      flow.activeVersion &&
                      !flow.archivedAt &&
                      can(session, 'promotion.request', {
                        environment: flow.environment,
                        folderId: flow.folderId,
                      }) ? (
                        <Button
                          isDisabled={promoting}
                          onPress={() => void promote(flow.id)}
                          aria-label={t('flows.promoteLabel', { key: flow.key })}
                        >
                          {t('flows.promote')}
                        </Button>
                      ) : null}
                    </span>
                  </Cell>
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
