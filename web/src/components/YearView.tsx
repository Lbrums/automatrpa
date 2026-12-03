import { useState } from 'react';
import { Button } from 'react-aria-components';
import type { Schemas } from '../api/client';
import { useT } from '../i18n/I18n';
import { WEEK, type Weekday } from '../pages/week';

const MONTHS = Array.from({ length: 12 }, (_, i) => i);
const MONTH_NAME = new Intl.DateTimeFormat('pt-BR', { month: 'long', timeZone: 'UTC' });

/**
 * A year of a calendar drawn from its business days and holidays. The same facts are in the text and in the
 * table of holidays, so the drawing is hidden from assistive technology.
 */
export function YearView({
  businessDays,
  holidays,
}: {
  businessDays: readonly Weekday[];
  holidays: readonly Schemas['Holiday'][];
}) {
  const t = useT();
  const [year, setYear] = useState(() => new Date().getFullYear());
  const named = new Map(holidays.map((h) => [h.date, h.name]));

  return (
    <section className="year" aria-labelledby="year-heading">
      <div className="head">
        <h2 id="year-heading">{t('year.heading', { year: String(year) })}</h2>
        <div className="actions">
          <Button onPress={() => setYear((y) => y - 1)}>{t('year.previous')}</Button>
          <Button onPress={() => setYear((y) => y + 1)}>{t('year.next')}</Button>
        </div>
      </div>
      <div className="months" aria-hidden="true">
        {MONTHS.map((m) => {
          // Monday first: how many cells stay empty before the 1st.
          const lead = (new Date(Date.UTC(year, m, 1)).getUTCDay() + 6) % 7;
          const length = new Date(Date.UTC(year, m + 1, 0)).getUTCDate();
          return (
            <div className="month" key={m}>
              <strong>{MONTH_NAME.format(new Date(Date.UTC(year, m, 1)))}</strong>
              <div className="days">
                {Array.from({ length: lead }, (_, i) => (
                  <span key={`lead-${i}`} />
                ))}
                {Array.from({ length }, (_, i) => {
                  const date = [year, m + 1, i + 1].map((n) => String(n).padStart(2, '0')).join('-');
                  const weekday = WEEK[(lead + i) % 7] ?? 'monday';
                  const holiday = named.get(date);
                  const work = businessDays.includes(weekday) ? 'on' : 'off';
                  return (
                    <span
                      key={date}
                      data-day={holiday === undefined ? work : 'holiday'}
                      {...(holiday === undefined ? {} : { title: holiday })}
                    >
                      {i + 1}
                    </span>
                  );
                })}
              </div>
            </div>
          );
        })}
      </div>
      <p className="year-key">
        <span data-day="on">{t('year.business')}</span>
        <span data-day="off">{t('year.off')}</span>
        <span data-day="holiday">{t('year.holiday')}</span>
      </p>
    </section>
  );
}
