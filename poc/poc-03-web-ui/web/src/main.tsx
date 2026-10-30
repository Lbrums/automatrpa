import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { IntlProvider } from 'react-intl';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BrowserRouter } from 'react-router';
import { App } from './App';
import { api } from './api/client';
import { loadMessages, userTimeZone } from './i18n';
import './styles.css';

// PoC only: the real UI signs in through the identity provider (RF-019); here a fake session is opened.
await api.POST('/api/v0/session');

const requested = new URLSearchParams(location.search).get('locale') ?? '';
const { locale, messages } = loadMessages(requested);
const queries = new QueryClient({ defaultOptions: { queries: { retry: 1, staleTime: 30_000 } } });

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <IntlProvider locale={locale} messages={messages} timeZone={userTimeZone} onError={(e) => console.error(e)}>
      <QueryClientProvider client={queries}>
        <BrowserRouter>
          <App />
        </BrowserRouter>
      </QueryClientProvider>
    </IntlProvider>
  </StrictMode>,
);
