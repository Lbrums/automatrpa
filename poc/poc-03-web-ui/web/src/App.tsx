import { lazy, Suspense } from 'react';
import { FormattedMessage, useIntl } from 'react-intl';
import { Link, RouterProvider } from 'react-aria-components';
import { Navigate, Route, Routes, useHref, useLocation, useNavigate } from 'react-router';
import { RunsPage } from './pages/RunsPage';
import { RunPage } from './pages/RunPage';
import { userTimeZone } from './i18n';

// The IDE (and CodeMirror) is a separate chunk, loaded only when the IDE is opened.
const IdePage = lazy(() => import('./pages/IdePage'));

export function App() {
  const intl = useIntl();
  const { pathname } = useLocation();
  const navigate = useNavigate();
  const current = (p: string) => (pathname.startsWith(p) ? 'page' : undefined);
  return (
    <RouterProvider navigate={navigate} useHref={useHref}>
      <a className="skip" href="#main">
        <FormattedMessage id="app.skip" />
      </a>
      <header className="top">
        <span className="brand">
          <FormattedMessage id="app.title" />
        </span>
        <nav aria-label={intl.formatMessage({ id: 'app.nav' })}>
          <span className="area">
            <FormattedMessage id="app.area.operation" />
          </span>
          <Link href="/runs" aria-current={current('/runs')}>
            <FormattedMessage id="app.nav.runs" />
          </Link>
          <span className="area">
            <FormattedMessage id="app.area.development" />
          </span>
          <Link href="/ide" aria-current={current('/ide')}>
            <FormattedMessage id="app.nav.ide" />
          </Link>
        </nav>
        <span className="tz">
          <FormattedMessage id="app.timezone" values={{ zone: userTimeZone }} />
        </span>
      </header>
      <main id="main" tabIndex={-1}>
        <Suspense fallback={<p><FormattedMessage id="app.loading" /></p>}>
          <Routes>
            <Route path="/runs" element={<RunsPage />} />
            <Route path="/runs/:id" element={<RunPage />} />
            <Route path="/ide" element={<IdePage />} />
            <Route path="*" element={<Navigate to="/runs" replace />} />
          </Routes>
        </Suspense>
      </main>
    </RouterProvider>
  );
}
