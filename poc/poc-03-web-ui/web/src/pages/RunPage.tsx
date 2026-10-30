import { useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useVirtualizer } from '@tanstack/react-virtual';
import { FormattedMessage, useIntl } from 'react-intl';
import { Link } from 'react-aria-components';
import { useParams } from 'react-router';
import { api, unwrap, type LogLine } from '../api/client';
import { Loading, LoadError } from './common';

export function RunPage() {
  const { id = '' } = useParams();
  const intl = useIntl();
  const [imageFailed, setImageFailed] = useState(false);
  const logs = useQuery({
    queryKey: ['logs', id],
    queryFn: async () => unwrap(await api.GET('/api/v0/runs/{id}/logs', { params: { path: { id }, query: { count: 10_000 } } })),
  });
  return (
    <section aria-labelledby="run-title">
      <Link href="/runs">
        <FormattedMessage id="run.back" />
      </Link>
      <h1 id="run-title">
        <FormattedMessage id="run.title" values={{ id: <span data-content="user">{id}</span> }} />
      </h1>
      <h2>
        <FormattedMessage id="run.screenshot" />
      </h2>
      {/* Served only after the API checked the bytes are a PNG, with nosniff (CA-025.5, T-09). */}
      {imageFailed ? (
        <p role="alert" className="error">
          <FormattedMessage id="run.screenshot.invalid" />
        </p>
      ) : (
        <img
          className="shot"
          src={`/api/v0/runs/${encodeURIComponent(id)}/screenshot`}
          alt={intl.formatMessage({ id: 'run.screenshot.alt' }, { id })}
          width={320}
          height={200}
          onError={() => setImageFailed(true)}
        />
      )}
      <h2>
        <FormattedMessage id="run.logs" />{' '}
        {logs.data && (
          <small>
            <FormattedMessage id="run.logs.count" values={{ count: logs.data.length }} />
          </small>
        )}
      </h2>
      {logs.isPending ? <Loading /> : logs.isError ? <LoadError error={logs.error} /> : <LogView id={id} lines={logs.data} />}
    </section>
  );
}

// Large logs are virtualized: only the visible lines are in the DOM. Log text is untrusted and rendered as text.
function LogView({ id, lines }: { id: string; lines: LogLine[] }) {
  const intl = useIntl();
  const parent = useRef<HTMLDivElement>(null);
  const v = useVirtualizer({ count: lines.length, getScrollElement: () => parent.current, estimateSize: () => 20, overscan: 20 });
  return (
    <div
      ref={parent}
      className="log"
      role="region"
      // A scrollable region must be reachable by keyboard (WCAG 2.1.1, axe scrollable-region-focusable).
      // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex
      tabIndex={0}
      aria-label={intl.formatMessage({ id: 'run.logs.list' }, { id })}
    >
      <div className="log-inner" style={{ height: v.getTotalSize() }}>
        {v.getVirtualItems().map((item) => {
          const l = lines[item.index]!;
          return (
            <div
              key={l.seq}
              className={`log-line ${l.stream}`}
              style={{ transform: `translateY(${item.start}px)` }}
              data-content="user"
            >
              <span className="seq">{l.seq}</span> {l.text}
            </div>
          );
        })}
      </div>
    </div>
  );
}
