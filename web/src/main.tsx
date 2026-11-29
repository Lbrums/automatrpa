import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { ActivityStore, createApiClient, CsrfStore } from './api/client';
import { App, createQueryClient } from './app/App';
import './styles.css';

const csrf = new CsrfStore();
let onUnauthorized: () => void = () => undefined;
const activity = new ActivityStore();
const client = createApiClient({ csrf, activity, onUnauthorized: () => onUnauthorized() });
const queryClient = createQueryClient();

const root = document.getElementById('root');
if (root) {
  createRoot(root).render(
    <StrictMode>
      <App
        client={client}
        csrf={csrf}
        activity={activity}
        queryClient={queryClient}
        bindUnauthorized={(handler) => {
          onUnauthorized = handler;
        }}
      />
    </StrictMode>,
  );
}
