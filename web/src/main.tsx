import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { createApiClient, CsrfStore } from './api/client';
import { App, createQueryClient } from './app/App';
import './styles.css';

const csrf = new CsrfStore();
let onUnauthorized: () => void = () => undefined;
const client = createApiClient({ csrf, onUnauthorized: () => onUnauthorized() });
const queryClient = createQueryClient();

const root = document.getElementById('root');
if (root) {
  createRoot(root).render(
    <StrictMode>
      <App
        client={client}
        csrf={csrf}
        queryClient={queryClient}
        bindUnauthorized={(handler) => {
          onUnauthorized = handler;
        }}
      />
    </StrictMode>,
  );
}
