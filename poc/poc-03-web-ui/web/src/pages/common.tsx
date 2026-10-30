import { FormattedMessage } from 'react-intl';
import { ApiError } from '../api/client';

export function Loading() {
  return (
    <p role="status">
      <FormattedMessage id="app.loading" />
    </p>
  );
}

export function LoadError({ error }: { error: unknown }) {
  const status = error instanceof ApiError ? error.status : 0;
  return (
    <p role="alert" className="error">
      <FormattedMessage id="app.error" values={{ status }} />
    </p>
  );
}
