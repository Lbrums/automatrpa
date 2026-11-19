import { Button } from 'react-aria-components';
import { ApiError } from '../api/client';
import type { StreamMode } from '../events/eventStream';
import { isMessageId, type MessageId } from '../i18n/messages';
import { useFormatDateTime, useT } from '../i18n/I18n';

export function DateTime({ value }: { value: string | null | undefined }) {
  const formatDateTime = useFormatDateTime();
  if (!value) return <span aria-hidden="true">—</span>;
  return <time dateTime={value}>{formatDateTime(value)}</time>;
}

export function StateBadge({ kind, state }: { kind: 'run' | 'step' | 'attempt'; state: string }) {
  const t = useT();
  const id = `${kind}State.${state}`;
  // A state this build does not know (a newer core) is shown by its machine name.
  const label = isMessageId(id) ? t(id) : state;
  return (
    <span className="badge" data-state={state}>
      {label}
    </span>
  );
}

/** Says how the screen is being updated (ADR-009, degraded mode). A live region, announced politely. */
export function LiveStatus({ mode }: { mode: StreamMode }) {
  const t = useT();
  const id: MessageId = `live.${mode}`;
  return (
    <p className="live-status" data-mode={mode} role="status">
      {t(id)}
    </p>
  );
}

export function Loading() {
  const t = useT();
  return (
    <p className="loading" role="status">
      {t('app.loading')}
    </p>
  );
}

/** Message for an API error, from the platform catalog by its stable code, never from the server text. */
export function useErrorMessage(): (error: unknown) => string {
  const t = useT();
  return (error: unknown) => {
    if (error instanceof ApiError) {
      const id = `error.${error.code ?? ''}`;
      if (error.code && isMessageId(id)) return t(id, { correlationId: error.correlationId ?? '' });
      if (error.status === 403) return t('error.permission.denied');
      if (error.status === 404) return t('error.resource.not_found');
      if (error.status === 410) return t('error.run.data_purged');
      if (error.status === 429) return t('error.rate.limited');
      if (error.status === 503) return t('error.service.unavailable');
      return error.correlationId
        ? t('error.generic', { correlationId: error.correlationId })
        : t('error.genericNoId');
    }
    if (error instanceof TypeError) return t('error.network');
    return t('error.genericNoId');
  };
}

export function ErrorView({ error, onRetry }: { error: unknown; onRetry?: () => void }) {
  const t = useT();
  const message = useErrorMessage()(error);
  return (
    <div className="error-view" role="alert">
      <h2>{t('error.heading')}</h2>
      <p>{message}</p>
      {onRetry ? <Button onPress={onRetry}>{t('error.retry')}</Button> : null}
    </div>
  );
}

/**
 * A refetch failed but the last data read is still on screen (an outage of the core, for example). Not
 * blocking: the screen keeps updating as soon as a background refetch succeeds again.
 */
export function StaleNotice({ error }: { error: unknown }) {
  const t = useT();
  const message = useErrorMessage();
  if (error === null || error === undefined) return null;
  return (
    <p className="notice stale" role="status">
      {t('data.stale')} {message(error)}
    </p>
  );
}

/** Cursor pagination without totals (api-specification 2.9). */
export function Pager({
  nextCursor,
  isFirst,
  onNext,
  onFirst,
}: {
  nextCursor: string | null | undefined;
  isFirst: boolean;
  onNext: (cursor: string) => void;
  onFirst: () => void;
}) {
  const t = useT();
  if (isFirst && !nextCursor) return null;
  return (
    <div className="pager">
      {!isFirst ? <Button onPress={onFirst}>{t('page.first')}</Button> : null}
      {nextCursor ? <Button onPress={() => onNext(nextCursor)}>{t('page.next')}</Button> : null}
    </div>
  );
}
