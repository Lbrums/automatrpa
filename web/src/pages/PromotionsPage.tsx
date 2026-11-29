import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useState } from 'react';
import { Button, Cell, Column, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { ifMatch, unwrap, type Schemas } from '../api/client';
import { promotionsQuery, queryKeys, type PromotionStatus } from '../api/queries';
import { useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { ConfirmButton, DateTime, ErrorView, FormError, Loading, StaleNotice } from '../components/common';
import { SelectField } from '../components/forms';
import { useT } from '../i18n/I18n';

const ALL = 'all';
const STATUSES = [
  'pending',
  'approved',
  'rejected',
  'withdrawn',
] as const satisfies readonly PromotionStatus[];

/**
 * GET /promotions: the promotion requests of mixed mode, to production (RF-027, DEC-139). An Approver approves or
 * rejects a pending request, its requester withdraws it. While self-approval is on, the screen warns and
 * recommends turning it off through the local CLI (DEC-53, P-04). The API decides every action; the buttons only
 * follow the roles of the session.
 */
export function PromotionsPage() {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const queryClient = useQueryClient();
  const [status, setStatus] = useState<PromotionStatus | typeof ALL>('pending');
  const query = useQuery(promotionsQuery(client, status === ALL ? undefined : status));
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);
  const approver = can(session, 'promotion.approve', { environment: 'production' });

  async function decide(request: Schemas['PromotionRequest'], action: 'approve' | 'reject' | 'withdraw') {
    if (busy) return;
    setBusy(true);
    setError(undefined);
    try {
      const options = {
        params: { path: { promotionId: request.id }, header: { 'If-Match': ifMatch(request.version) } },
      };
      if (action === 'approve') unwrap(await client.POST('/promotions/{promotionId}/approve', options));
      else if (action === 'reject') unwrap(await client.POST('/promotions/{promotionId}/reject', options));
      else unwrap(await client.POST('/promotions/{promotionId}/withdraw', options));
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
      await queryClient.invalidateQueries({ queryKey: queryKeys.promotionsAll });
      await queryClient.invalidateQueries({ queryKey: queryKeys.flowsAll });
    }
  }

  const selfApproval = query.data?.items.some((p) => p.selfApprovalAllowed) ?? false;

  return (
    <>
      <h1>{t('promotions.heading')}</h1>
      {selfApproval ? (
        <div className="notice warning" role="note" aria-label={t('promotions.selfApprovalLabel')}>
          <p>{t('promotions.selfApprovalWarning')}</p>
          <p>
            <code>{t('promotions.selfApprovalCommand')}</code>
          </p>
        </div>
      ) : null}
      <div className="toolbar">
        <SelectField
          label={t('promotions.filter.status')}
          options={[
            { id: ALL, label: t('promotions.filter.all') },
            ...STATUSES.map((s) => ({ id: s, label: t(`promotionState.${s}`) })),
          ]}
          value={status}
          onChange={setStatus}
        />
      </div>
      <FormError error={error} />
      {query.isPending ? (
        <Loading />
      ) : query.data === undefined ? (
        <ErrorView error={query.error} onRetry={() => void query.refetch()} />
      ) : (
        <>
          <StaleNotice error={query.isError ? query.error : null} />
          <Table aria-label={t('promotions.tableLabel')} className="table">
            <TableHeader>
              <Column isRowHeader>{t('promotions.column.flow')}</Column>
              <Column>{t('promotions.column.version')}</Column>
              <Column>{t('promotions.column.requestedBy')}</Column>
              <Column>{t('promotions.column.requestedAt')}</Column>
              <Column>{t('promotions.column.status')}</Column>
              <Column>{t('promotions.column.actions')}</Column>
            </TableHeader>
            <TableBody items={query.data.items} renderEmptyState={() => t('promotions.empty')}>
              {(request) => {
                const mine = request.requestedBy === session.user.id;
                const pending = request.status === 'pending';
                const key = request.flowKey ?? '';
                return (
                  <Row id={request.id}>
                    <Cell textValue={key}>{key}</Cell>
                    <Cell>
                      {request.versionNumber != null
                        ? t('flows.activeVersion', { number: request.versionNumber })
                        : ''}
                    </Cell>
                    <Cell>{mine ? t('promotions.you') : <code>{request.requestedBy ?? ''}</code>}</Cell>
                    <Cell>
                      <DateTime value={request.requestedAt} />
                    </Cell>
                    <Cell>
                      <span className="badge" data-state={request.status}>
                        {t(`promotionState.${request.status}`)}
                      </span>
                      {request.selfApproved ? (
                        <span className="badge" data-state="warning">
                          {t('promotions.selfApproved')}
                        </span>
                      ) : null}
                    </Cell>
                    <Cell>
                      <span className="actions">
                        {pending && approver ? (
                          <>
                            <ConfirmButton
                              label={t('promotions.approve')}
                              heading={t('promotions.approveHeading', { key })}
                              body={
                                mine
                                  ? t('promotions.approveSelfBody', { key })
                                  : t('promotions.approveBody', { key })
                              }
                              confirm={t('promotions.approve')}
                              isDisabled={busy}
                              onConfirm={() => void decide(request, 'approve')}
                            />
                            <Button isDisabled={busy} onPress={() => void decide(request, 'reject')}>
                              {t('promotions.reject')}
                            </Button>
                          </>
                        ) : null}
                        {pending && mine ? (
                          <Button isDisabled={busy} onPress={() => void decide(request, 'withdraw')}>
                            {t('promotions.withdraw')}
                          </Button>
                        ) : null}
                      </span>
                    </Cell>
                  </Row>
                );
              }}
            </TableBody>
          </Table>
        </>
      )}
    </>
  );
}
