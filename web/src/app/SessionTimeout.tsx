// WCAG 2.2, 2.2.1 Timing adjustable (RNF-013, DEC-158): the browser session ends after an idle time (RF-019,
// a security limit). Before it does, the person is warned and can extend it with one action, at least 20
// seconds ahead: the warning opens two minutes before the end (or at half of a shorter idle time). Extending
// is a request that is not a background one, which renews the session on the core (ADR-009).
import { useQueryClient } from '@tanstack/react-query';
import { useEffect, useState } from 'react';
import { Button, Dialog, Heading, Modal, ModalOverlay } from 'react-aria-components';
import { queryKeys } from '../api/queries';
import { useT } from '../i18n/I18n';
import { useServices, useSession } from './context';

const WARNING_MS = 2 * 60 * 1000;

export function SessionTimeout() {
  const t = useT();
  const session = useSession();
  const { activity, expireSession } = useServices();
  const queryClient = useQueryClient();
  const idle = session.idleTimeoutMs;
  const [remaining, setRemaining] = useState<number | undefined>(undefined);

  useEffect(() => {
    if (activity === undefined || idle === undefined) return undefined;
    const warning = Math.min(WARNING_MS, idle / 2);
    const tick = () => {
      const left = activity.last() + idle - Date.now();
      if (left <= 0) {
        setRemaining(undefined);
        expireSession();
      } else {
        setRemaining(left <= warning ? left : undefined);
      }
    };
    tick();
    const timer = window.setInterval(tick, 1000);
    return () => window.clearInterval(timer);
  }, [activity, idle, expireSession]);

  if (remaining === undefined) return null;
  return (
    <ModalOverlay className="modal-overlay" isOpen isKeyboardDismissDisabled>
      <Modal className="modal">
        <Dialog role="alertdialog">
          <Heading slot="title">{t('session.timeoutHeading')}</Heading>
          <p>{t('session.timeoutBody', { seconds: Math.ceil(remaining / 1000) })}</p>
          <div className="toolbar">
            <Button
              className="primary"
              autoFocus
              onPress={() => {
                setRemaining(undefined);
                void queryClient.refetchQueries({ queryKey: queryKeys.session });
              }}
            >
              {t('session.stay')}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
