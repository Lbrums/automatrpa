import ptBR from './pt-BR.json';

export type MessageId = keyof typeof ptBR;
export const defaultLocale = 'pt-BR';

// Pseudo-locale for tests (CA-016.3): every externalized text is wrapped, so any visible text without the
// markers was hard-coded. Literal ICU syntax ({...}) is kept intact.
function pseudo(messages: Record<string, string>): Record<string, string> {
  return Object.fromEntries(Object.entries(messages).map(([k, v]) => [k, `⟦${v}⟧`]));
}

export function loadMessages(locale: string): { locale: string; messages: Record<string, string> } {
  if (locale === 'qps-ploc') return { locale: 'pt-BR', messages: pseudo(ptBR) };
  return { locale: defaultLocale, messages: ptBR };
}

export const userTimeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
