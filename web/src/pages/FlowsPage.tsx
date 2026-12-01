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
  ToggleButton,
} from 'react-aria-components';
import { unwrap, type Schemas } from '../api/client';
import { flowsQuery, foldersQuery, queryKeys } from '../api/queries';
import { useEnvironment, useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { navigate, paths } from '../app/router';
import { ErrorView, FormError, Loading, Pager, StaleNotice } from '../components/common';
import { Icon } from '../components/Icon';
import { PageBar } from '../components/PageBar';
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
  const [chosenFolder, setFolder] = useState<string | undefined>(undefined);
  const folders = useQuery(foldersQuery(client, environment));
  // A folder of the environment left behind does not filter the new one.
  const folder = folders.data?.items.find((f) => f.id === chosenFolder)?.id;
  const query = useQuery(flowsQuery(client, { environment, folder, q: search || undefined, cursor }));
  const folderName = (id: string) => folders.data?.items.find((f) => f.id === id)?.name;

  return (
    <>
      <PageBar current={t('flows.heading')} />
      <h1>{t('flows.heading')}</h1>
      <p className="lede">{t('flows.lede')}</p>
      <div className="split">
        <div className="rail" role="group" aria-label={t('flows.folders')}>
          <p aria-hidden="true">{t('flows.folders')}</p>
          {[undefined, ...(folders.data?.items ?? [])].map((f) => (
            <ToggleButton
              key={f?.id ?? 'all'}
              className="rail-item"
              isSelected={folder === f?.id}
              onChange={() => {
                setCursors([]);
                setFolder(f?.id);
              }}
            >
              {f ? f.name : t('flows.allFolders')}
            </ToggleButton>
          ))}
        </div>
        <div className="split-main">
          <div className="toolbar filters">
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
              <div className="table-card">
                <Table aria-label={t('flows.tableLabel')} className="table panel-table stacked">
                  <TableHeader>
                    <Column>{t('flows.column.status')}</Column>
                    <Column isRowHeader>{t('flows.column.key')}</Column>
                    <Column>{t('flows.column.activeVersion')}</Column>
                    <Column>{t('flows.column.environment')}</Column>
                    <Column>{t('flows.column.more')}</Column>
                  </TableHeader>
                  <TableBody
                    items={query.data.items}
                    dependencies={[folders.data, promoting]}
                    renderEmptyState={() => (
                      <div className="empty">
                        <Icon name="flows" />
                        <strong>{t('flows.empty')}</strong>
                      </div>
                    )}
                  >
                    {(flow) => (
                      <Row id={flow.id}>
                        <Cell>
                          <FlowState flow={flow} />
                        </Cell>
                        <Cell textValue={flow.key}>
                          <Link
                            className="flow-key"
                            href={paths.flow(flow.id)}
                            aria-label={t('flows.open', { key: flow.key })}
                          >
                            {flow.key}
                          </Link>
                          {flow.description ? <small>{flow.description}</small> : null}
                        </Cell>
                        <Cell>
                          {flow.activeVersion ? (
                            <span className="tag">
                              {t('flows.activeVersion', { number: flow.activeVersion.number })}
                            </span>
                          ) : (
                            <span className="muted">{t('flows.noActiveVersion')}</span>
                          )}
                        </Cell>
                        <Cell>
                          {t(`environment.${flow.environment}`)}
                          <small>{folderName(flow.folderId)}</small>
                        </Cell>
                        <Cell>
                          <span className="row-actions">
                            <Link
                              className="button-link small"
                              href={paths.runs({ flow: flow.id, flowKey: flow.key })}
                              aria-label={t('flows.viewRuns', { key: flow.key })}
                            >
                              {t('runs.heading')}
                            </Link>
                            <Link
                              className="button-link small"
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
                                className="button-link small"
                                href={paths.flowNotifications(flow.id)}
                                aria-label={t('flows.notifications', { key: flow.key })}
                              >
                                {t('flows.notificationsShort')}
                              </Link>
                            ) : null}
                            {flow.environment === 'development' &&
                            !flow.archivedAt &&
                            can(session, 'ide.use', {
                              environment: flow.environment,
                              folderId: flow.folderId,
                            }) ? (
                              <Link
                                className="button-link small"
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
                                className="small-button"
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
              </div>
              <Pager
                nextCursor={query.data.page.nextCursor}
                isFirst={cursors.length === 0}
                onNext={(next) => setCursors((c) => [...c, next])}
                onFirst={() => setCursors([])}
              />
            </>
          )}
        </div>
      </div>
    </>
  );
}

/** Archived, with an active version or without one: what the API says about a flow. */
export function FlowState({ flow }: { flow: Schemas['Flow'] }) {
  const t = useT();
  const [state, icon, label] = flow.archivedAt
    ? (['cancelled', 'stateCancelled', t('flows.archived')] as const)
    : flow.activeVersion
      ? (['active', 'stateOk', t('flows.active')] as const)
      : (['queued', 'stateQueued', t('flows.noVersionState')] as const);
  return (
    <span className="badge" data-state={state}>
      <Icon name={icon} />
      <span>{label}</span>
    </span>
  );
}
