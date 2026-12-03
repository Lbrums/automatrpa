import type { ReactNode } from 'react';
import { Link } from 'react-aria-components';
import { useEnvironment } from '../app/context';
import { useT } from '../i18n/I18n';

/** The bar of a screen: where the person is and, at the end, how the screen is being updated. */
export function PageBar({
  current,
  parent,
  children,
}: {
  current: string;
  parent?: { href: string; label: string; name: string };
  children?: ReactNode;
}) {
  const t = useT();
  const { current: environment } = useEnvironment();
  return (
    <div className="page-bar">
      <nav aria-label={t('crumbs.label')}>
        <ol className="crumbs">
          {environment ? <li className="crumb-environment">{t(`environment.${environment}`)}</li> : null}
          {parent ? (
            <li>
              <Link href={parent.href} aria-label={parent.name}>
                {parent.label}
              </Link>
            </li>
          ) : null}
          <li aria-current="page">{current}</li>
        </ol>
      </nav>
      {children}
    </div>
  );
}
