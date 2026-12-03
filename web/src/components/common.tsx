import { useState, type ReactNode } from 'react';
import { Button, Dialog, DialogTrigger, Heading, Modal, ModalOverlay } from 'react-aria-components';
import { ApiError } from '../api/client';
import type { StreamMode } from '../events/eventStream';
import { isMessageId, type MessageId } from '../i18n/messages';
import { useFormatDateTime, useT } from '../i18n/I18n';
import { Icon, type IconName } from './Icon';

export function DateTime({ value }: { value: string | null | undefined }) {
  const formatDateTime = useFormatDateTime();
  const t = useT();
  // A missing time is a dash on screen and "não informado" to a screen reader, never an empty value (RNF-013).
  if (!value)
    return (
      <span>
        <span aria-hidden="true">—</span>
        <span className="visually-hidden">{t('common.notInformed')}</span>
      </span>
    );
  return <time dateTime={value}>{formatDateTime(value)}</time>;
}

/** Each state has its own shape, so that it does not depend on color (WCAG 1.4.1). */
const STATE_ICONS: Partial<Record<string, IconName>> = {
  succeeded: 'stateOk',
  up: 'stateOk',
  active: 'stateOk',
  approved: 'stateOk',
  failed: 'stateBad',
  refused: 'stateBad',
  down: 'stateBad',
  queued: 'stateQueued',
  pending: 'stateQueued',
  waiting_retry: 'stateQueued',
  dispatched: 'stateQueued',
  running: 'stateRunning',
  cancelled: 'stateCancelled',
  skipped: 'stateCancelled',
  rejected: 'stateCancelled',
  expired: 'stateExpired',
  paused: 'alert',
  degraded: 'alert',
  unknown: 'alert',
  warning: 'alert',
};

export function StateBadge({
  kind,
  state,
}: {
  kind: 'run' | 'step' | 'attempt' | 'schedule' | 'health';
  state: string;
}) {
  const t = useT();
  const id = `${kind}State.${state}`;
  // A state this build does not know (a newer core) is shown by its machine name.
  const label = isMessageId(id) ? t(id) : state;
  return (
    <span className="badge" data-state={state}>
      <Icon name={STATE_ICONS[state] ?? 'stateInfo'} />
      <span>{label}</span>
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
      if (error.status === 409) return t('error.conflict');
      if (error.status === 412) return t('error.concurrency.stale');
      if (error.status === 422) return t('error.validation.failed');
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

/** A label and its value in a description list. */
export function Field({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="field">
      <dt>{label}</dt>
      <dd>{children}</dd>
    </div>
  );
}

/**
 * The refusal of a change: the catalog message of its code and, for a 422, the diagnostics of the API as text.
 * The interface never checks a document itself (ADR-008): what is wrong is what the API answered.
 */
export function FormError({ error }: { error: unknown }) {
  const t = useT();
  const message = useErrorMessage();
  if (error === null || error === undefined) return null;
  const diagnostics = error instanceof ApiError ? error.errors : [];
  return (
    <div className="form-error" role="alert">
      <p>{message(error)}</p>
      {diagnostics.length > 0 ? (
        <ul aria-label={t('form.diagnostics')}>
          {diagnostics.map((d, i) => (
            <li key={`${d.code}-${d.path ?? ''}-${i}`}>
              {d.path ? <code>{d.path}</code> : null} {d.message} <span className="muted">({d.code})</span>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}

/** A button that asks before an action that cannot be undone. */
export function ConfirmButton({
  label,
  heading,
  body,
  confirm,
  onConfirm,
  isDisabled,
}: {
  label: string;
  heading: string;
  body: string;
  confirm: string;
  onConfirm: () => void;
  isDisabled?: boolean;
}) {
  const t = useT();
  const [open, setOpen] = useState(false);
  return (
    <DialogTrigger isOpen={open} onOpenChange={setOpen}>
      <Button isDisabled={isDisabled ?? false}>{label}</Button>
      <ModalOverlay className="modal-overlay" isDismissable>
        <Modal className="modal">
          <Dialog role="alertdialog">
            <Heading slot="title">{heading}</Heading>
            <p>{body}</p>
            <div className="toolbar">
              <Button onPress={() => setOpen(false)}>{t('form.cancel')}</Button>
              <Button
                className="primary"
                onPress={() => {
                  setOpen(false);
                  onConfirm();
                }}
              >
                {confirm}
              </Button>
            </div>
          </Dialog>
        </Modal>
      </ModalOverlay>
    </DialogTrigger>
  );
}

/** A form in a window: `children` receives how to close it. */
export function FormDialog({
  trigger,
  heading,
  primary,
  children,
}: {
  trigger: string;
  heading: string;
  primary?: boolean;
  children: (close: () => void) => ReactNode;
}) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const close = () => setOpen(false);
  return (
    <DialogTrigger isOpen={open} onOpenChange={setOpen}>
      <Button {...(primary ? { className: 'primary' } : {})}>{trigger}</Button>
      <ModalOverlay className="modal-overlay" isDismissable>
        <Modal className="modal">
          <Dialog>
            <div className="modal-head">
              <Heading slot="title">{heading}</Heading>
              <Button onPress={close}>{t('form.close')}</Button>
            </div>
            {children(close)}
          </Dialog>
        </Modal>
      </ModalOverlay>
    </DialogTrigger>
  );
}

/** A local time computed by the core in a named zone (RNF-007), shown as the core wrote it. */
export function ZonedTime({ value }: { value: string | null | undefined }) {
  if (!value) return <span aria-hidden="true">—</span>;
  return <span className="zoned">{value}</span>;
}

/** Cursor pagination over a stack of cursors, for screens that keep their page in memory. */
export function usePages(): {
  cursor: string | undefined;
  isFirst: boolean;
  next: (cursor: string) => void;
  first: () => void;
} {
  const [cursors, setCursors] = useState<string[]>([]);
  return {
    cursor: cursors.at(-1),
    isFirst: cursors.length === 0,
    next: (cursor) => setCursors((c) => [...c, cursor]),
    first: () => setCursors([]),
  };
}
