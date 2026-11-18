import { useEffect, useState } from 'react';
import type { Schemas } from '../api/client';
import { fetchLogPage } from '../api/queries';
import { useServices } from '../app/context';
import type { StreamMode } from '../events/eventStream';
import { LogStreamClient, type LogLine } from './logStream';

/** Lines kept on screen; older ones leave the list (the filters still find them through the API). */
export const MAX_LINES = 20_000;
/** Pages read before switching to the live stream. */
const MAX_INITIAL_PAGES = 50;

export interface LogFilter {
  level?: Schemas['LogLevel'] | undefined;
  q?: string | undefined;
}

export interface AttemptLogsState {
  lines: LogLine[];
  status: 'loading' | 'ready' | 'error';
  error: unknown;
  mode: StreamMode;
  /** The whole log is on screen: the attempt ended and every stored line was read. */
  ended: boolean;
  trimmed: boolean;
  /** More stored lines exist after the last one shown (a filtered view, or an unfollowed attempt). */
  hasMore: boolean;
  loadMore: () => void;
}

function append(current: LogLine[], more: readonly LogLine[]): { lines: LogLine[]; trimmed: boolean } {
  const lines = current.concat(more);
  if (lines.length <= MAX_LINES) return { lines, trimmed: false };
  return { lines: lines.slice(lines.length - MAX_LINES), trimmed: true };
}

/** What the screen knew of the attempt when it opened. */
export type AttemptAtStart = 'running' | 'ended' | 'unknown';

/**
 * Without a filter: reads the lines already stored (up to MAX_INITIAL_PAGES pages), then, for a running
 * attempt, follows the stream from that position; the stream sends every later line, so nothing is skipped.
 * An attempt that already ended is not followed: more stored lines are offered by "load more", and the log is
 * called complete only once the last page was read. An attempt of unknown state is never called complete.
 * With a filter (level, text): only the filtered pages of the API; the live follow is paused.
 *
 * The caller mounts one instance per attempt and filter (React `key`). One that ends while followed is closed
 * by the stream itself (`end`), after its last lines.
 */
export function useAttemptLogs(
  attemptId: string,
  filter: LogFilter,
  atStart: AttemptAtStart,
): AttemptLogsState {
  const { client, createEventSource, expireSession } = useServices();
  const [lines, setLines] = useState<LogLine[]>([]);
  const [status, setStatus] = useState<AttemptLogsState['status']>('loading');
  const [error, setError] = useState<unknown>(undefined);
  const [mode, setMode] = useState<StreamMode>('closed');
  const [streamEnded, setStreamEnded] = useState(false);
  const [trimmed, setTrimmed] = useState(false);
  const [hasMore, setHasMore] = useState(false);
  const [position, setPosition] = useState(0);
  const [loadMoreToken, setLoadMoreToken] = useState(0);
  const filtered = filter.level !== undefined || (filter.q ?? '') !== '';

  // Initial read (all stored lines), or the first filtered page.
  useEffect(() => {
    const abort = new AbortController();
    void (async () => {
      try {
        let after = 0;
        let collected: LogLine[] = [];
        let wasTrimmed = false;
        let more = false;
        for (let page = 0; page < (filtered ? 1 : MAX_INITIAL_PAGES); page++) {
          const result = await fetchLogPage(
            client,
            attemptId,
            { after, level: filter.level, q: filter.q },
            abort.signal,
          );
          const next = append(collected, result.items);
          collected = next.lines;
          wasTrimmed ||= next.trimmed;
          after = Math.max(after, result.position);
          more = result.full;
          if (!more) break;
        }
        if (abort.signal.aborted) return;
        setLines(collected);
        setTrimmed(wasTrimmed);
        setHasMore(more);
        setPosition(after);
        setStatus('ready');
      } catch (err) {
        if (abort.signal.aborted) return;
        setError(err);
        setStatus('error');
      }
    })();
    return () => abort.abort();
  }, [client, attemptId, filter.level, filter.q, filtered]);

  const following = status === 'ready' && !filtered && atStart === 'running';

  // More stored lines on demand (filtered view, or an attempt that is not followed).
  useEffect(() => {
    if (loadMoreToken === 0 || following) return undefined;
    const abort = new AbortController();
    void (async () => {
      try {
        const result = await fetchLogPage(
          client,
          attemptId,
          { after: position, level: filter.level, q: filter.q },
          abort.signal,
        );
        if (abort.signal.aborted) return;
        setLines((current) => {
          const next = append(current, result.items);
          if (next.trimmed) setTrimmed(true);
          return next.lines;
        });
        setPosition((p) => Math.max(p, result.position));
        setHasMore(result.full);
      } catch (err) {
        if (!abort.signal.aborted) setError(err);
      }
    })();
    return () => abort.abort();
    // The position is read when the user asks for more lines, not followed.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loadMoreToken]);

  // Live follow from the position of the snapshot.
  const startAt = following ? position : undefined;
  useEffect(() => {
    if (startAt === undefined) return undefined;
    const stream = new LogStreamClient({
      attemptId,
      after: startAt,
      onLines: (more) =>
        setLines((current) => {
          const next = append(current, more);
          if (next.trimmed) setTrimmed(true);
          return next.lines;
        }),
      onEnd: () => setStreamEnded(true),
      onSessionExpired: expireSession,
      fetchAfter: (after) => fetchLogPage(client, attemptId, { after }),
      onModeChange: setMode,
      ...(createEventSource ? { createEventSource } : {}),
    });
    stream.start();
    return () => stream.stop();
  }, [startAt, attemptId, client, createEventSource, expireSession]);

  return {
    lines,
    status,
    error,
    mode,
    ended: streamEnded || (status === 'ready' && !filtered && atStart === 'ended' && !hasMore),
    trimmed,
    hasMore: !following && hasMore,
    loadMore: () => setLoadMoreToken((n) => n + 1),
  };
}
