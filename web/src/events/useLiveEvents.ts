import { useQueryClient, type QueryKey } from '@tanstack/react-query';
import { useEffect, useRef, useState } from 'react';
import { refetchInBackground } from '../api/background';
import { useServices } from '../app/context';
import { EventStreamClient, type StreamMode } from './eventStream';
import { RefetchScheduler, staleKeysFor } from './liveCache';

export interface LiveEventsOptions {
  /** Filters of GET /events; the stream restarts when they change. */
  filters: Record<string, string | undefined>;
  /** `position` of the snapshot; the stream waits until the snapshot is loaded. */
  position: string | undefined;
  ready: boolean;
  /** The queries of the screen: reloaded on `reset` and by the degraded polling. */
  screenKeys: readonly QueryKey[];
  /**
   * Queries read in parallel with the snapshot whose `position` starts the stream: reloaded each time the
   * stream (re)opens, so a change committed between that read and the position is not missed.
   */
  refreshOnOpen?: readonly QueryKey[];
}

/**
 * Keeps the screen current from GET /events (ADR-009) and returns the update mode to show. `ready` must mean
 * "the snapshot has data", not "the last fetch succeeded": a failed background refetch keeps the cached data
 * on screen and the stream (or the degraded polling) running, so the screen recovers after an outage.
 */
export function useLiveEvents({
  filters,
  position,
  ready,
  screenKeys,
  refreshOnOpen = [],
}: LiveEventsOptions): StreamMode {
  const queryClient = useQueryClient();
  const { createEventSource, expireSession } = useServices();
  const [mode, setMode] = useState<StreamMode>('connecting');
  const latest = useRef({ position, screenKeys, refreshOnOpen, expireSession });
  useEffect(() => {
    latest.current = { position, screenKeys, refreshOnOpen, expireSession };
  });
  const filterKey = JSON.stringify(filters);

  useEffect(() => {
    if (!ready) return undefined;
    const scheduler = new RefetchScheduler(queryClient);
    const reloadScreen = () => void refetchInBackground(queryClient, latest.current.screenKeys);
    const pollScreen = () =>
      void refetchInBackground(queryClient, latest.current.screenKeys, { cancel: false });
    const client = new EventStreamClient({
      filters: JSON.parse(filterKey) as Record<string, string | undefined>,
      position: latest.current.position,
      onNotice: (notice) => scheduler.add(staleKeysFor(queryClient, notice)),
      onReset: reloadScreen,
      onSessionExpired: () => latest.current.expireSession(),
      poll: pollScreen,
      onModeChange: (next) => {
        setMode(next);
        const reopenKeys = latest.current.refreshOnOpen;
        if (next === 'live' && reopenKeys.length > 0) void refetchInBackground(queryClient, reopenKeys);
      },
      ...(createEventSource ? { createEventSource } : {}),
    });
    client.start();
    return () => {
      client.stop();
      scheduler.dispose();
    };
  }, [ready, filterKey, queryClient, createEventSource]);

  return mode;
}
