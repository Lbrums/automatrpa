// Presentation of the time a run or a step took, computed from the instants the API sends. Nothing here
// reads the clock: an interval that has not ended has no length.
import { useCallback } from 'react';
import { useT } from '../i18n/I18n';

/** Milliseconds between two instants, or undefined while one of them is missing. */
export function elapsed(from: string | null | undefined, to: string | null | undefined): number | undefined {
  if (!from || !to) return undefined;
  const ms = Date.parse(to) - Date.parse(from);
  return Number.isFinite(ms) && ms >= 0 ? ms : undefined;
}

export function useFormatDuration(): (ms: number) => string {
  const t = useT();
  return useCallback(
    (ms) => {
      if (ms < 1000) return t('duration.milliseconds', { ms: Math.round(ms) });
      const total = Math.round(ms / 1000);
      const hours = Math.floor(total / 3600);
      const minutes = Math.floor((total % 3600) / 60);
      const seconds = total % 60;
      if (hours > 0) return t('duration.hours', { hours, minutes });
      if (minutes > 0) return t('duration.minutes', { minutes, seconds });
      return t('duration.seconds', { seconds });
    },
    [t],
  );
}
