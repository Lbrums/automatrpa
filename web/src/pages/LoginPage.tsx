import { useState, type FormEvent } from 'react';
import { Button, Form, Input, Label, Text, TextField } from 'react-aria-components';
import { ApiError, unwrap } from '../api/client';
import { Logo } from '../components/Brand';
import { useServices } from '../app/context';
import { useErrorMessage } from '../components/common';
import { useT } from '../i18n/I18n';

/** POST /session opens the cookie session (RF-019, api-specification 2.3). */
export function LoginPage() {
  const t = useT();
  const errorMessage = useErrorMessage();
  const { client, openSession, loginReason } = useServices();
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [otp, setOtp] = useState('');
  const [needsOtp, setNeedsOtp] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const [submitting, setSubmitting] = useState(false);

  async function onSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitting) return;
    setSubmitting(true);
    setError(undefined);
    try {
      const session = unwrap(
        await client.POST('/session', {
          body: { username, password, ...(needsOtp && otp !== '' ? { otp } : {}) },
        }),
      );
      setPassword('');
      setOtp('');
      openSession(session);
    } catch (err) {
      // The second factor keeps the password typed so far; any other refusal clears it.
      if (err instanceof ApiError && err.code === 'auth.second_factor_required') setNeedsOtp(true);
      else setPassword('');
      setError(err);
    } finally {
      setSubmitting(false);
    }
  }

  const notice =
    loginReason === 'expired'
      ? t('login.sessionExpired')
      : loginReason === 'loggedOut'
        ? t('login.loggedOut')
        : null;

  return (
    <main id="main" className="login">
      <div className="login-intro">
        <Logo size={56} />
        <h1>{t('app.title')}</h1>
        <p>{t('login.tagline')}</p>
      </div>
      <Form className="login-form" onSubmit={(e) => void onSubmit(e)} aria-labelledby="login-heading">
        <h2 id="login-heading" data-page-title>
          {t('login.heading')}
        </h2>
        {notice ? (
          <p className="notice" role="status">
            {notice}
          </p>
        ) : null}
        {error !== undefined ? (
          <p className="form-error" role="alert">
            {errorMessage(error)}
          </p>
        ) : null}
        <TextField name="username" isRequired autoComplete="username" value={username} onChange={setUsername}>
          <Label>{t('login.username')}</Label>
          <Input />
        </TextField>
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
        {needsOtp ? (
          <TextField
            name="otp"
            isRequired
            autoComplete="one-time-code"
            inputMode="numeric"
            value={otp}
            onChange={setOtp}
          >
            <Label>{t('login.otp')}</Label>
            <Input />
            <Text slot="description">{t('login.otpDescription')}</Text>
          </TextField>
        ) : null}
        <Button type="submit" isDisabled={submitting} className="primary">
          {submitting ? t('login.submitting') : t('login.submit')}
        </Button>
      </Form>
    </main>
  );
}
