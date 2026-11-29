import { useQueryClient } from '@tanstack/react-query';
import { useState, type FormEvent } from 'react';
import { Button, Form, Input, Label, Text, TextField } from 'react-aria-components';
import { unwrap } from '../api/client';
import { queryKeys } from '../api/queries';
import { useServices, useSession } from '../app/context';
import { FormError } from '../components/common';
import { useT } from '../i18n/I18n';

/** The caller's own account: the optional second factor of a local person (RF-019, DEC-144). The secret is shown
 * once, as text: the page draws no image of it, and the authenticator takes it typed or from its URI. */
export function AccountPage() {
  const t = useT();
  const { client } = useServices();
  const session = useSession();
  const queryClient = useQueryClient();
  const state = session.secondFactor ?? null;
  const [password, setPassword] = useState('');
  const [otp, setOtp] = useState('');
  const [secret, setSecret] = useState<{ secret: string; uri: string } | null>(null);
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);

  async function run(action: () => Promise<void>) {
    if (busy) return;
    setBusy(true);
    setError(undefined);
    try {
      await action();
      await queryClient.invalidateQueries({ queryKey: queryKeys.session });
    } catch (err) {
      setError(err);
    } finally {
      setPassword('');
      setOtp('');
      setBusy(false);
    }
  }

  function start(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void run(async () => {
      setSecret(unwrap(await client.POST('/session/second-factor', { body: { password } })));
    });
  }

  function confirm(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void run(async () => {
      unwrap(await client.POST('/session/second-factor/confirm', { body: { otp } }));
      setSecret(null);
    });
  }

  function disable(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void run(async () => {
      unwrap(
        await client.POST('/session/second-factor/disable', {
          body: { password, ...(otp !== '' ? { otp } : {}) },
        }),
      );
      setSecret(null);
    });
  }

  const passwordField = (
    <TextField
      name="password"
      type="password"
      isRequired
      autoComplete="current-password"
      value={password}
      onChange={setPassword}
    >
      <Label>{t('login.password')}</Label>
      <Input />
    </TextField>
  );
  const otpField = (required: boolean) => (
    <TextField
      name="otp"
      isRequired={required}
      autoComplete="one-time-code"
      inputMode="numeric"
      maxLength={6}
      value={otp}
      onChange={setOtp}
    >
      <Label>{t('login.otp')}</Label>
      <Input />
      <Text slot="description">{t('login.otpDescription')}</Text>
    </TextField>
  );

  return (
    <>
      <h1>{t('account.heading')}</h1>
      <section aria-labelledby="second-factor">
        <h2 id="second-factor">{t('account.secondFactor')}</h2>
        {state === null ? (
          <p>{t('account.secondFactorDirectory')}</p>
        ) : (
          <>
            <p role="status">{t(`account.secondFactorState.${state}`)}</p>
            {secret !== null ? (
              <div className="notice">
                <p>{t('account.secondFactorSecret')}</p>
                <p>
                  <code>{secret.secret}</code>
                </p>
                <p className="muted">
                  <code>{secret.uri}</code>
                </p>
              </div>
            ) : null}
            <FormError error={error} />
            {state === 'none' ? (
              <Form className="form-grid" onSubmit={start} aria-labelledby="second-factor">
                {passwordField}
                <div className="actions">
                  <Button type="submit" className="primary" isDisabled={busy}>
                    {t('account.secondFactorStart')}
                  </Button>
                </div>
              </Form>
            ) : null}
            {state === 'pending' ? (
              <Form className="form-grid" onSubmit={confirm} aria-labelledby="second-factor">
                {otpField(true)}
                <div className="actions">
                  <Button type="submit" className="primary" isDisabled={busy}>
                    {t('account.secondFactorConfirm')}
                  </Button>
                </div>
              </Form>
            ) : null}
            {state !== 'none' ? (
              <Form className="form-grid" onSubmit={disable} aria-labelledby="second-factor">
                {passwordField}
                {state === 'active' ? otpField(true) : null}
                <div className="actions">
                  <Button type="submit" isDisabled={busy}>
                    {t('account.secondFactorDisable')}
                  </Button>
                </div>
              </Form>
            ) : null}
          </>
        )}
      </section>
    </>
  );
}
