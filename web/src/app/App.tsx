import { QueryClient, QueryClientProvider, useQuery, useQueryClient } from '@tanstack/react-query';
import { lazy, Suspense, useCallback, useEffect, useMemo, useState, type ReactNode } from 'react';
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
  Tooltip,
  TooltipTrigger,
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
import { Brand } from '../components/Brand';
import { Loading, ErrorView } from '../components/common';
import { Icon, type IconName } from '../components/Icon';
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
import { useSidebar } from './useSidebar';

// The flow screens read the flow file in the browser: loaded only when one is opened.
const FlowDetailPage = lazy(() => import('../pages/FlowDetailPage'));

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

/** Names an icon-only control of the collapsed menu on hover and on keyboard focus. */
function MenuTip({ label, show, children }: { label: string; show: boolean; children: ReactNode }) {
  return (
    <TooltipTrigger isDisabled={!show} delay={250} closeDelay={0}>
      {children}
      <Tooltip placement="right" offset={10} className="nav-tooltip">
        {label}
      </Tooltip>
    </TooltipTrigger>
  );
}

function EnvironmentPicker({ collapsed }: { collapsed: boolean }) {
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
        {collapsed && environment ? (
          <span className="env-short" aria-hidden="true">
            {t(`environment.${environment}`).slice(0, 3)}
          </span>
        ) : null}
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
  const { collapsed, toggle } = useSidebar();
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
  const entry = (href: string, icon: IconName, label: string, current: 'page' | undefined) => (
    <li>
      <MenuTip label={label} show={collapsed}>
        <Link href={href} aria-current={current}>
          <Icon name={icon} />
          <span>{label}</span>
        </Link>
      </MenuTip>
    </li>
  );
  const group = (id: 'operation' | 'planning' | 'platform', entries: ReactNode) => (
    <div className="nav-group">
      <p id={`nav-${id}`}>{t(`nav.group.${id}`)}</p>
      <ul aria-labelledby={`nav-${id}`}>{entries}</ul>
    </div>
  );
  return (
    <div className="app-shell" data-collapsed={collapsed || undefined}>
      <a className="skip-link" href="#main">
        {t('app.skipToContent')}
      </a>
      <header className="app-sidebar">
        <Brand />
        <EnvironmentPicker collapsed={collapsed} />
        <nav aria-label={t('nav.label')}>
          {group(
            'operation',
            <>
              {entry(
                paths.runs(),
                'runs',
                t('nav.runs'),
                currentPage('/runs') ?? (pathname === '/' ? 'page' : undefined),
              )}
              {entry(paths.flows(), 'flows', t('nav.flows'), currentPage('/flows'))}
              {showIde ? entry(paths.ideNewFlow(), 'ide', t('nav.ide'), currentPage('/ide')) : null}
              {showPromotions
                ? entry(paths.promotions(), 'promotions', t('nav.promotions'), currentPage('/promotions'))
                : null}
            </>,
          )}
          {group(
            'planning',
            <>
              {entry(paths.schedules(), 'schedules', t('nav.schedules'), currentPage('/schedules'))}
              {showCalendars
                ? entry(paths.calendars(), 'calendars', t('nav.calendars'), currentPage('/calendars'))
                : null}
            </>,
          )}
          {showHealth
            ? group('platform', entry(paths.health(), 'health', t('nav.health'), currentPage('/health')))
            : null}
        </nav>
        <MenuTip label={t('nav.expand')} show={collapsed}>
          <Button className="nav-toggle" aria-expanded={!collapsed} onPress={toggle}>
            <Icon name={collapsed ? 'expand' : 'collapse'} />
            <span>{collapsed ? t('nav.expand') : t('nav.collapse')}</span>
          </Button>
        </MenuTip>
        <div className="account">
          <MenuTip label={t('nav.account')} show={collapsed}>
            <Link href={paths.account()} className="user" aria-current={currentPage('/account')}>
              <Icon name="user" />
              <span>
                <strong>{session.user.displayName}</strong>
                <small>{t('nav.account')}</small>
              </span>
            </Link>
          </MenuTip>
          <MenuTip label={t('nav.logout')} show={collapsed}>
            <Button className="icon-button" aria-label={t('nav.logout')} onPress={() => void logout()}>
              <Icon name="logout" />
            </Button>
          </MenuTip>
        </div>
      </header>
      <div className="app-body">
        <main id="main" tabIndex={-1}>
          {children}
        </main>
      </div>
      <SessionTimeout />
    </div>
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
    case 'flow':
      return (
        <Suspense fallback={<Loading />}>
          <FlowDetailPage key={route.flowId} flowId={route.flowId} section={route.section} />
        </Suspense>
      );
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
