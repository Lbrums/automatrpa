import { useId } from 'react';
import { useT } from '../i18n/I18n';

/** The mark of the public site, drawn inline: decoration next to the product name. */
export function Logo({ size }: { size: number }) {
  const gradient = useId();
  const paint = `url(#${gradient})`;
  return (
    <svg viewBox="0 0 32 32" width={size} height={size} aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={gradient} x1="0" y1="0" x2="1" y2="1">
          <stop offset="0" stopColor="#22d3ee" />
          <stop offset="1" stopColor="#8b5cf6" />
        </linearGradient>
      </defs>
      <rect x="1" y="1" width="30" height="30" rx="8" fill="#0b0e14" stroke={paint} strokeWidth="2" />
      <g fill="none" stroke={paint} strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round">
        <path d="M9 22 16 10l7 12" />
        <path d="M12 18h8" />
      </g>
      <circle cx="9" cy="22" r="2.4" fill="#22d3ee" />
      <circle cx="16" cy="10" r="2.4" fill="#5eead4" />
      <circle cx="23" cy="22" r="2.4" fill="#8b5cf6" />
    </svg>
  );
}

/** The product mark and name, the same as the public site. */
export function Brand() {
  const t = useT();
  return (
    <span className="brand">
      <Logo size={32} />
      <span className="brand-name">{t('app.title')}</span>
    </span>
  );
}
