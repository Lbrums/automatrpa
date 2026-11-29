import { QueryClient, QueryClientProvider, useQuery, useQueryClient } from '@tanstack/react-query';
import { useCallback, useEffect, useMemo, useState, type ReactNode } from 'react';
import {
  Button,
  Label,
  Link,
  ListBox,
  ListBoxItem,
  Popover,
  RouterProvider,
  Select,
  SelectValue,
} from 'react-aria-components';
import {
  ApiError,
  unwrap,
  type ActivityStore,
  type ApiClient,
  type CsrfStore,
  type Schemas,
} from '../api/client';
import { installationQuery, queryKeys, sessionQuery, type EnvironmentName } from '../api/queries';
import { Loading, ErrorView } from '../components/common';
import type { EventSourceFactory } from '../events/eventSource';
import { I18nProvider, useT } from '../i18n/I18n';
import { AccountPage } from '../pages/AccountPage';
import { AttemptLogsPage } from '../pages/AttemptLogsPage';
import { FlowsPage } from '../pages/FlowsPage';
import { LoginPage } from '../pages/LoginPage';
import { RunDetailPage } from '../pages/RunDetailPage';
import { RunsPage } from '../pages/RunsPage';
import { CalendarDetailPage } from '../pages/CalendarDetailPage';
import { CalendarsPage } from '../pages/CalendarsPage';
import { FlowNotificationsPage } from '../pages/FlowNotificationsPage';
import { HealthPage } from '../pages/HealthPage';
import { PromotionsPage } from '../pages/PromotionsPage';
import { FlowIdePage, NewFlowIdePage, NewStepTypeIdePage } from '../pages/IdePages';
import { ScheduleDetailPage } from '../pages/ScheduleDetailPage';
import { ScheduleFormPage } from '../pages/ScheduleFormPage';
import { SchedulesPage } from '../pages/SchedulesPage';
import { can, canReadCalendars } from './permissions';
import {
  EnvironmentContext,
  ServicesContext,
  SessionContext,
  useEnvironment,
  useServices,
  useSession,
  type AppServices,
  type LoginReason,
} from './context';
import { matchRoute, navigate, paths, useLocation } from './router';
import { SessionTimeout } from './SessionTimeout';

export function createQueryClient(): QueryClient {
  return new QueryClient({
    defaultOptions: {
      queries: {
        // Client errors are answers, not glitches: only server and network failures are retried.
        retry: (count, error) =>
          count < 2 &&
          (!(error instanceof ApiError) || error.status >= 500) &&
          !(error instanceof SyntaxError),
        refetchOnWindowFocus: false,
        // Automatic refetches would go out unmarked and renew the session (ADR-009): the event layer reloads
        // the screen after a gap instead (reset, degraded polling).
        refetchOnReconnect: false,
      },
    },
  });
}

export interface AppProps {
  client: ApiClient;
  csrf: CsrfStore;
  /** Set by main.tsx: the time of the last request that renewed the session (DEC-158). */
  activity?: ActivityStore;
  queryClient: QueryClient;
  /** Set by main.tsx; the API client calls it on any 401. */
  bindUnauthorized?: (handler: () => void) => void;
  createEventSource?: EventSourceFactory;
}

export function App(props: AppProps) {
  return (
    <I18nProvider>
      <QueryClientProvider client={props.queryClient}>
        <RouterProvider navigate={navigate}>
          <Services {...props}>
            <Shell />
          </Services>
        </RouterProvider>
      </QueryClientProvider>
    </I18nProvider>
  );
}

function Services({
  client,
  csrf,
  activity,
  bindUnauthorized,
  createEventSource,
  children,
}: AppProps & { children: ReactNode }) {
  const queryClient = useQueryClient();
  const [loginReason, setLoginReason] = useState<LoginReason>(undefined);

  const endSession = useCallback(
    (reason: LoginReason) => {
      csrf.set(undefined);
      setLoginReason(reason);
      // Nothing of the old session stays in memory.
      queryClient.removeQueries({ predicate: (q) => q.queryKey[0] !== queryKeys.session[0] });
      queryClient.setQueryData(queryKeys.session, null);
    },
    [csrf, queryClient],
  );

  const expireSession = useCallback(() => {
    if (queryClient.getQueryData(queryKeys.session)) endSession('expired');
  }, [endSession, queryClient]);

  useEffect(() => bindUnauthorized?.(expireSession), [bindUnauthorized, expireSession]);

  const services = useMemo<AppServices>(
    () => ({
      client,
      csrf,
      activity,
      createEventSource,
      expireSession,
      loginReason,
      openSession: (session: Schemas['Session']) => {
        csrf.set(session.csrfToken);
        setLoginReason(undefined);
        queryClient.setQueryData(queryKeys.session, session);
      },
      logout: async () => {
        try {
          unwrap(await client.DELETE('/session'));
        } catch {
          // The session may already be gone; the screen goes back to the login either way.
        }
        endSession('loggedOut');
      },
    }),
    [client, csrf, activity, createEventSource, endSession, expireSession, loginReason, queryClient],
  );

  return <ServicesContext.Provider value={services}>{children}</ServicesContext.Provider>;
}

function Shell() {
  const { client, csrf } = useServices();
  const session = useQuery(sessionQuery(client));
  const t = useT();

  // WCAG 2.2, 2.4.2: each screen has its own title, the text of its heading (the h1 of the main content, or
  // the element marked data-page-title outside it), which the screen renders once its data arrives.
  useEffect(() => {
    const update = () => {
      const heading = (
        document.querySelector('[data-page-title]') ?? document.querySelector('main h1')
      )?.textContent?.trim();
      const title = heading ? t('app.pageTitle', { page: heading }) : t('app.title');
      if (document.title !== title) document.title = title;
    };
    update();
    const observer = new MutationObserver(update);
    observer.observe(document.body, { childList: true, subtree: true, characterData: true });
    return () => observer.disconnect();
  }, [t]);

  // Keep the CSRF token of the session the screen shows (GET /session, api-security.md). The login sets it
  // directly (openSession); this covers a session found already open when the page loads.
  const csrfToken = session.data?.csrfToken;
  useEffect(() => {
    if (csrfToken !== undefined) csrf.set(csrfToken);
  }, [csrf, csrfToken]);

  if (session.isPending) return <Loading />;
  if (session.isError) return <ErrorView error={session.error} onRetry={() => void session.refetch()} />;
  if (session.data === null) return <LoginPage />;
  return (
    <SessionContext.Provider value={session.data}>
      <EnvironmentScope>
        <Layout>
          <Screen />
        </Layout>
      </EnvironmentScope>
    </SessionContext.Provider>
  );
}

function EnvironmentScope({ children }: { children: ReactNode }) {
  const { client } = useServices();
  const installation = useQuery(installationQuery(client));
  const [chosen, setChosen] = useState<EnvironmentName | undefined>(undefined);
  const value = useMemo(() => {
    const environments = installation.data?.environments ?? [];
    const mixed = installation.data?.mode === 'mixed';
    const environment = mixed ? (chosen ?? environments[0]) : undefined;
    const current = environment ?? environments[0];
    return { environment, current, environments, mixed, setEnvironment: setChosen };
  }, [installation.data, chosen]);
  if (installation.isPending) return <Loading />;
  if (installation.isError)
    return <ErrorView error={installation.error} onRetry={() => void installation.refetch()} />;
  return <EnvironmentContext.Provider value={value}>{children}</EnvironmentContext.Provider>;
}

function EnvironmentPicker() {
  const t = useT();
  const { environment, environments, mixed, setEnvironment } = useEnvironment();
  if (!mixed) return null;
  return (
    <Select
      className="env-select"
      selectedKey={environment ?? null}
      onSelectionChange={(key) => {
        const next = environments.find((e) => e === key);
        if (next) setEnvironment(next);
      }}
    >
      <Label>{t('nav.environment')}</Label>
      <Button>
        <SelectValue />
      </Button>
      <Popover>
        <ListBox>
          {environments.map((e) => (
            <ListBoxItem key={e} id={e}>
              {t(`environment.${e}`)}
            </ListBoxItem>
          ))}
        </ListBox>
      </Popover>
    </Select>
  );
}

function Layout({ children }: { children: ReactNode }) {
  const t = useT();
  const session = useSession();
  const { logout } = useServices();
  const { current, mixed } = useEnvironment();
  const { pathname } = useLocation();
  // Entries the roles cannot use are not offered; the API refuses them anyway (CA-016.2).
  const showCalendars = canReadCalendars(session, current);
  const showHealth = can(session, 'metrics.read', { environment: undefined });
  // The IDE works only in the development environment (RF-025, CA-025.3).
  const showIde = can(session, 'ide.use', { environment: 'development' });
  // Internal promotion exists only in mixed mode (RF-026, RF-027): developers ask, approvers decide.
  const showPromotions =
    mixed &&
    (can(session, 'promotion.request', { environment: 'development' }) ||
      can(session, 'promotion.approve', { environment: 'production' }));
  const currentPage = (prefix: string) => (pathname.startsWith(prefix) ? 'page' : undefined);
  return (
    <>
      <a className="skip-link" href="#main">
        {t('app.skipToContent')}
      </a>
      <header className="app-header">
        <span className="brand">{t('app.title')}</span>
        <nav aria-label={t('nav.label')}>
          <ul>
            <li>
              <Link href={paths.flows()} aria-current={currentPage('/flows')}>
                {t('nav.flows')}
              </Link>
            </li>
            <li>
              <Link
                href={paths.runs()}
                aria-current={currentPage('/runs') ?? (pathname === '/' ? 'page' : undefined)}
              >
                {t('nav.runs')}
              </Link>
            </li>
            <li>
              <Link href={paths.schedules()} aria-current={currentPage('/schedules')}>
                {t('nav.schedules')}
              </Link>
            </li>
            {showCalendars ? (
              <li>
                <Link href={paths.calendars()} aria-current={currentPage('/calendars')}>
                  {t('nav.calendars')}
                </Link>
              </li>
            ) : null}
            {showIde ? (
              <li>
                <Link href={paths.ideNewFlow()} aria-current={currentPage('/ide')}>
                  {t('nav.ide')}
                </Link>
              </li>
            ) : null}
            {showPromotions ? (
              <li>
                <Link href={paths.promotions()} aria-current={currentPage('/promotions')}>
                  {t('nav.promotions')}
                </Link>
              </li>
            ) : null}
            {showHealth ? (
              <li>
                <Link href={paths.health()} aria-current={currentPage('/health')}>
                  {t('nav.health')}
                </Link>
              </li>
            ) : null}
          </ul>
        </nav>
        <EnvironmentPicker />
        <Link href={paths.account()} className="user" aria-current={currentPage('/account')}>
          {t('nav.user', { name: session.user.displayName })}
        </Link>
        <Button onPress={() => void logout()}>{t('nav.logout')}</Button>
      </header>
      <main id="main" tabIndex={-1}>
        {children}
      </main>
      <SessionTimeout />
    </>
  );
}

function Screen() {
  const t = useT();
  const { pathname } = useLocation();
  const route = matchRoute(pathname);
  switch (route.name) {
    case 'runs':
      return <RunsPage />;
    case 'flows':
      return <FlowsPage />;
    case 'run':
      return <RunDetailPage key={route.runId} runId={route.runId} />;
    case 'logs':
      return <AttemptLogsPage key={route.attemptId} runId={route.runId} attemptId={route.attemptId} />;
    case 'schedules':
      return <SchedulesPage />;
    case 'scheduleNew':
      return <ScheduleFormPage />;
    case 'schedule':
      return <ScheduleDetailPage key={route.scheduleId} scheduleId={route.scheduleId} />;
    case 'scheduleEdit':
      return <ScheduleFormPage key={route.scheduleId} scheduleId={route.scheduleId} />;
    case 'calendars':
      return <CalendarsPage />;
    case 'calendar':
      return <CalendarDetailPage key={route.calendarId} calendarId={route.calendarId} />;
    case 'health':
      return <HealthPage />;
    case 'account':
      return <AccountPage />;
    case 'promotions':
      return <PromotionsPage />;
    case 'flowNotifications':
      return <FlowNotificationsPage key={route.flowId} flowId={route.flowId} />;
    case 'ideFlow':
      return <FlowIdePage key={route.flowId} flowId={route.flowId} />;
    case 'ideNewFlow':
      return <NewFlowIdePage />;
    case 'ideNewStepType':
      return <NewStepTypeIdePage />;
    case 'notFound':
      return (
        <>
          <h1>{t('notFound.heading')}</h1>
          <Link href={paths.runs()}>{t('notFound.home')}</Link>
        </>
      );
  }
}
