import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useState } from 'react';
import { Button, Cell, Column, Form, Row, Table, TableBody, TableHeader } from 'react-aria-components';
import { unwrap, type Schemas } from '../api/client';
import { flowQuery, notificationsQuery, queryKeys, usersQuery } from '../api/queries';
import { useServices, useSession } from '../app/context';
import { can } from '../app/permissions';
import { ErrorView, FormError, Loading } from '../components/common';
import { SelectField, TextInput } from '../components/forms';
import { useT } from '../i18n/I18n';

type Rule = Schemas['FlowNotifications']['rules'][number];
type NotificationEvent = Schemas['NotificationEvent'];
const EVENTS: readonly NotificationEvent[] = ['run_failed', 'run_expired', 'schedule_missed'];

/** GET and PUT /flows/{id}/notifications: who gets a mail about a flow (RF-015, DEC-43). */
export function FlowNotifications({ flowId }: { flowId: string }) {
  const { client } = useServices();
  const flow = useQuery(flowQuery(client, flowId));
  const rules = useQuery(notificationsQuery(client, flowId));
  if (rules.isPending) return <Loading />;
  if (rules.data === undefined) return <ErrorView error={rules.error} onRetry={() => void rules.refetch()} />;
  return (
    <RulesEditor
      key={JSON.stringify(rules.data.rules)}
      flowId={flowId}
      flow={flow.data}
      stored={rules.data.rules}
    />
  );
}

function RulesEditor({
  flowId,
  flow,
  stored,
}: {
  flowId: string;
  flow: Schemas['Flow'] | undefined;
  stored: Rule[];
}) {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const queryClient = useQueryClient();
  const [rules, setRules] = useState<Rule[]>(stored);
  const [event, setEvent] = useState<NotificationEvent>('run_failed');
  const [userId, setUserId] = useState('');
  const canManage =
    flow !== undefined &&
    can(session, 'flow.settings.manage', { environment: flow.environment, folderId: flow.folderId });
  const canListUsers =
    canManage && can(session, 'users.manage', { environment: undefined, folderId: 'environment' });
  const users = useQuery({ ...usersQuery(client), enabled: canListUsers });
  const changed = JSON.stringify(rules) !== JSON.stringify(stored);

  const save = useMutation({
    mutationFn: async () =>
      unwrap(
        await client.PUT('/flows/{flowId}/notifications', {
          params: { path: { flowId } },
          body: { rules: rules.map((r) => ({ event: r.event, userId: r.userId })) },
        }),
      ),
    onSuccess: (next) => queryClient.setQueryData(queryKeys.notifications(flowId), next),
  });

  const userOptions = (users.data?.items ?? []).map((u) => ({
    id: u.id,
    label: t('notifications.userOption', { name: u.displayName, username: u.username }),
  }));

  function add() {
    const id = userId.trim();
    if (id === '' || rules.some((r) => r.event === event && r.userId === id)) return;
    const user = users.data?.items.find((u) => u.id === id);
    // The address is never shown (DEC-43): the API says whether there is one when the rules are saved.
    setRules((r) => [
      ...r,
      {
        event,
        userId: id,
        username: user?.username ?? null,
        displayName: user?.displayName ?? null,
        hasEmail: user ? Boolean(user.email) : false,
      },
    ]);
  }

  return (
    <>
      {flow ? <h2>{t('notifications.heading', { key: flow.key })}</h2> : null}
      <div className={canManage ? 'columns' : undefined}>
        <div className="table-card">
          <Table aria-label={t('notifications.tableLabel')} className="table panel-table">
            <TableHeader>
              <Column isRowHeader>{t('notifications.column.user')}</Column>
              <Column>{t('notifications.column.event')}</Column>
              <Column>{t('notifications.column.email')}</Column>
              <Column>{t('notifications.column.actions')}</Column>
            </TableHeader>
            <TableBody
              items={rules.map((r) => ({ ...r, id: `${r.event}:${r.userId}` }))}
              renderEmptyState={() => t('notifications.empty')}
            >
              {(rule) => (
                <Row id={rule.id}>
                  <Cell textValue={rule.displayName ?? rule.username ?? rule.userId}>
                    {rule.displayName ?? rule.username ?? rule.userId}
                  </Cell>
                  <Cell>{t(`notificationEvent.${rule.event}`)}</Cell>
                  <Cell>{rule.hasEmail ? t('notifications.hasEmail') : t('notifications.noEmail')}</Cell>
                  <Cell>
                    {canManage ? (
                      <Button
                        onPress={() =>
                          setRules((r) =>
                            r.filter((x) => !(x.event === rule.event && x.userId === rule.userId)),
                          )
                        }
                      >
                        {t('notifications.remove')}
                      </Button>
                    ) : null}
                  </Cell>
                </Row>
              )}
            </TableBody>
          </Table>
        </div>
        {canManage ? (
          <section className="panel" aria-labelledby="notifications-add">
            <h2 id="notifications-add">{t('notifications.add')}</h2>
            <Form
              className="form-grid"
              aria-labelledby="notifications-add"
              onSubmit={(e) => {
                e.preventDefault();
                add();
              }}
            >
              <SelectField
                label={t('notifications.column.event')}
                options={EVENTS.map((e) => ({ id: e, label: t(`notificationEvent.${e}`) }))}
                value={event}
                onChange={setEvent}
              />
              {canListUsers && userOptions.length > 0 ? (
                <SelectField
                  label={t('notifications.user')}
                  options={userOptions}
                  value={userId || undefined}
                  onChange={setUserId}
                />
              ) : (
                <TextInput
                  label={t('notifications.userId')}
                  description={t('notifications.userIdHelp')}
                  value={userId}
                  onChange={setUserId}
                  isRequired
                />
              )}
              <div className="actions">
                <Button type="submit">{t('notifications.addRule')}</Button>
              </div>
            </Form>
            <FormError error={save.error} />
            <div className="actions">
              <Button
                className="primary"
                isDisabled={!changed || save.isPending}
                onPress={() => save.mutate()}
              >
                {t('notifications.save')}
              </Button>
            </div>
          </section>
        ) : null}
      </div>
    </>
  );
}
