import { useT } from '../i18n/I18n';
import { WEEK, type Weekday } from '../pages/week';

/** The business days of a week at a glance. The days are also said in text, so assistive technology skips it. */
export function WeekDots({ days }: { days: readonly Weekday[] }) {
  const t = useT();
  return (
    <span className="week-dots" aria-hidden="true">
      {WEEK.map((d) => (
        <span key={d} data-on={days.includes(d) || undefined}>
          {t(`day.${d}`).slice(0, 1)}
        </span>
      ))}
    </span>
  );
}
