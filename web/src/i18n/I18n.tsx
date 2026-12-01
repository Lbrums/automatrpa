import { useCallback, type ReactNode } from 'react';
import { I18nProvider as AriaI18nProvider } from 'react-aria-components';
import { IntlProvider, useIntl } from 'react-intl';
import { catalogs, DEFAULT_LOCALE, type MessageId } from './messages';

type Values = Record<string, string | number | Date | null | undefined>;

export function I18nProvider({
  children,
  locale = DEFAULT_LOCALE,
}: {
  children: ReactNode;
  locale?: string;
}) {
  const messages = catalogs[locale] ?? catalogs[DEFAULT_LOCALE];
  return (
    <IntlProvider
      locale={locale}
      defaultLocale={DEFAULT_LOCALE}
      messages={messages}
      onError={reportIntlError}
    >
      <AriaI18nProvider locale={locale}>{children}</AriaI18nProvider>
    </IntlProvider>
  );
}

function reportIntlError(err: unknown): void {
  // A missing message is a build defect, never shown to the user as raw text.
  if (import.meta.env.DEV) console.error(err);
}

/** Translates a catalog id. Values are inserted as text by ICU MessageFormat, never as markup. */
export function useT(): (id: MessageId, values?: Values) => string {
  const intl = useIntl();
  return useCallback((id, values) => intl.formatMessage({ id }, values), [intl]);
}

/** Date and time in the user's time zone, with the zone shown (RNF-007). */
export function useFormatDateTime(): (iso: string) => string {
  const intl = useIntl();
  return useCallback(
    (iso) =>
      intl.formatDate(iso, {
        year: 'numeric',
        month: '2-digit',
        day: '2-digit',
        hour: '2-digit',
        minute: '2-digit',
        second: '2-digit',
        timeZoneName: 'short',
      }),
    [intl],
  );
}

/** Time of day in the user's time zone, with the zone shown (RNF-007). */
export function useFormatTime(): (iso: string) => string {
  const intl = useIntl();
  return useCallback(
    (iso) =>
      intl.formatDate(iso, { hour: '2-digit', minute: '2-digit', second: '2-digit', timeZoneName: 'short' }),
    [intl],
  );
}

/** The calendar day of an instant in the user's time zone. */
export function useFormatDay(): (iso: string) => string {
  const intl = useIntl();
  return useCallback(
    (iso) => intl.formatDate(iso, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' }),
    [intl],
  );
}
