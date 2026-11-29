import { createContext, useContext } from 'react';
import type { ActivityStore, ApiClient, CsrfStore, Schemas } from '../api/client';
import type { EnvironmentName } from '../api/queries';
import type { EventSourceFactory } from '../events/eventSource';

export type LoginReason = 'expired' | 'loggedOut' | undefined;

export interface AppServices {
  client: ApiClient;
  csrf: CsrfStore;
  /** The time of the last request that renewed the session, when the interface tracks it (DEC-158). */
  activity?: ActivityStore | undefined;
  createEventSource?: EventSourceFactory | undefined;
  /** The session ended on the server (401, session-expired): back to the login screen. */
  expireSession: () => void;
  /** A session was opened by the login form. */
  openSession: (session: Schemas['Session']) => void;
  logout: () => Promise<void>;
  loginReason: LoginReason;
}

export const ServicesContext = createContext<AppServices | null>(null);

export function useServices(): AppServices {
  const services = useContext(ServicesContext);
  if (!services) throw new Error('useServices outside of ServicesContext');
  return services;
}

export interface EnvironmentState {
  /** The environment parameter to send: only in mixed mode (api-specification 2.2). */
  environment: EnvironmentName | undefined;
  /** The environment the screens are about: the chosen one in mixed mode, the only one otherwise. */
  current: EnvironmentName | undefined;
  environments: readonly EnvironmentName[];
  mixed: boolean;
  setEnvironment: (environment: EnvironmentName) => void;
}

export const EnvironmentContext = createContext<EnvironmentState>({
  environment: undefined,
  current: undefined,
  environments: [],
  mixed: false,
  setEnvironment: () => undefined,
});

export function useEnvironment(): EnvironmentState {
  return useContext(EnvironmentContext);
}

export const SessionContext = createContext<Schemas['Session'] | null>(null);

export function useSession(): Schemas['Session'] {
  const session = useContext(SessionContext);
  if (!session) throw new Error('useSession outside of SessionContext');
  return session;
}
