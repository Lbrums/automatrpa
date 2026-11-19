// Refetches caused by event notices, by a `reset` or by the degraded polling are "background" requests: they
// carry X-Arp-Background: 1 so that an open screen does not keep the session alive (ADR-009, Q-09.5).
// Requests the user causes (opening a screen, changing a filter, "try again") are not marked.
//
// The mark belongs to the whole background fetch, retries included: it is set before the refetch starts and
// cleared only when that refetch settles. Automatic refetches on window focus or reconnect are disabled in
// the query client (App.tsx), so no unmarked automatic request exists.
import { hashKey, type QueryClient, type QueryKey } from '@tanstack/react-query';

const marked = new Map<string, number>();

/** Called by a query function, on every try: true while a background refetch of this query is running. */
export function isBackgroundFetch(queryKey: QueryKey): boolean {
  return (marked.get(hashKey(queryKey)) ?? 0) > 0;
}

function mark(hash: string): void {
  marked.set(hash, (marked.get(hash) ?? 0) + 1);
}

function unmark(hash: string): void {
  const n = (marked.get(hash) ?? 0) - 1;
  if (n > 0) marked.set(hash, n);
  else marked.delete(hash);
}

/**
 * Refetches the active queries that match the given key prefixes, as background requests. `cancel` restarts
 * a fetch already running (a notice says the data changed after it started); the periodic polling passes
 * false and joins it instead, so that during an outage the retries of a fetch can finish and report the error
 * rather than being restarted at every tick.
 */
export async function refetchInBackground(
  queryClient: QueryClient,
  prefixes: readonly QueryKey[],
  { cancel = true }: { cancel?: boolean } = {},
): Promise<void> {
  const cache = queryClient.getQueryCache();
  const queries = new Map<string, QueryKey>();
  for (const prefix of prefixes) {
    for (const query of cache.findAll({ queryKey: prefix, type: 'active' })) {
      queries.set(query.queryHash, query.queryKey);
    }
  }
  await Promise.all(
    [...queries].map(async ([hash, queryKey]) => {
      mark(hash);
      try {
        await queryClient.refetchQueries(
          { queryKey, exact: true, type: 'active' },
          { throwOnError: false, cancelRefetch: cancel },
        );
      } finally {
        unmark(hash);
      }
    }),
  );
}
