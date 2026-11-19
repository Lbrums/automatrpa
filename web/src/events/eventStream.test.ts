// Event-stream client (ADR-009; RF-015, CA-015.1): resume by id, reset, session expiry and the degraded
// polling every 3 s.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FakeEventSources } from '../../tests/fakeEventSource';
import {
  EventStreamClient,
  parseEventId,
  parseNotice,
  type EventNotice,
  type StreamMode,
} from './eventStream';

const RUN = '0190a000-0000-7000-8000-000000000001';

function notice(version: number, to = 'running'): EventNotice {
  return { type: 'run.state', id: RUN, from: 'queued', to, at: '2026-11-12T10:00:00Z', version };
}

function setup(position: string | null = '7-41') {
  const sources = new FakeEventSources();
  const notices: EventNotice[] = [];
  const modes: StreamMode[] = [];
  const onReset = vi.fn();
  const onSessionExpired = vi.fn();
  const poll = vi.fn();
  const client = new EventStreamClient({
    filters: { environment: 'production', run: undefined },
    position: position ?? undefined,
    onNotice: (n) => notices.push(n),
    onReset,
    onSessionExpired,
    poll,
    onModeChange: (m) => modes.push(m),
    createEventSource: sources.factory,
  });
  return { sources, notices, modes, onReset, onSessionExpired, poll, client };
}

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

describe('event ids and notices', () => {
  it('parses <epoch>-<sequence> ids and rejects anything else', () => {
    expect(parseEventId('3-17')).toEqual({ epoch: 3, sequence: 17 });
    expect(parseEventId('3-')).toBeUndefined();
    expect(parseEventId('abc')).toBeUndefined();
    expect(parseEventId('1-2-3')).toBeUndefined();
  });

  it('ignores malformed notice data instead of throwing', () => {
    expect(parseNotice('run.state', '{not json')).toBeUndefined();
    expect(parseNotice('run.state', '[]')).toBeUndefined();
    expect(parseNotice('run.state', JSON.stringify({ type: 'step.state', at: 'x' }))).toBeUndefined();
    expect(parseNotice('run.state', JSON.stringify({ type: 'run.state' }))).toBeUndefined();
    expect(
      parseNotice('run.state', JSON.stringify({ type: 'run.state', at: 'x', version: 1.5 })),
    ).toBeUndefined();
    expect(parseNotice('run.state', JSON.stringify(notice(3)))).toEqual(notice(3));
  });
});

describe('EventStreamClient', () => {
  it('opens GET /api/v1/events from the snapshot position, with the filters', () => {
    const { sources, client } = setup('7-41');
    client.start();
    const url = new URL(sources.last.url, 'http://localhost');
    expect(url.pathname).toBe('/api/v1/events');
    expect(url.searchParams.get('lastEventId')).toBe('7-41');
    expect(url.searchParams.get('environment')).toBe('production');
    expect(url.searchParams.has('run')).toBe(false);
  });

  it('opens without lastEventId when the snapshot has no position', () => {
    const { sources, client } = setup(null);
    client.start();
    expect(sources.lastParams().has('lastEventId')).toBe(false);
  });

  it('delivers notices, tracks the last id and drops repeats of the same epoch', () => {
    const { sources, client, notices, modes } = setup('7-41');
    client.start();
    sources.last.open();
    expect(modes).toEqual(['connecting', 'live']);
    sources.last.emit('run.state', notice(2), '7-42');
    // Replayed after the snapshot: already seen.
    sources.last.emit('run.state', notice(2), '7-42');
    sources.last.emit('run.state', notice(1), '7-40');
    sources.last.emit('run.state', notice(3, 'succeeded'), '7-43');
    expect(notices.map((n) => n.version)).toEqual([2, 3]);
    expect(client.lastEventId).toBe('7-43');
  });

  it('accepts a new epoch after a core restart', () => {
    const { sources, client, notices } = setup('7-41');
    client.start();
    sources.last.emit('run.state', notice(2), '8-1');
    expect(notices).toHaveLength(1);
    expect(client.lastEventId).toBe('8-1');
  });

  it('reopens from the last id received when the browser gives up', () => {
    const { sources, client } = setup('7-41');
    client.start();
    sources.last.open();
    sources.last.emit('run.state', notice(2), '7-50');
    sources.last.fail(true);
    expect(sources.all).toHaveLength(1);
    vi.advanceTimersByTime(1_000);
    expect(sources.all).toHaveLength(2);
    expect(sources.all[0]?.closed).toBe(true);
    expect(sources.lastParams().get('lastEventId')).toBe('7-50');
  });

  it('leaves a transient error to the browser reconnection (Last-Event-ID header)', () => {
    const { sources, client, modes } = setup();
    client.start();
    sources.last.open();
    sources.last.fail(false);
    vi.advanceTimersByTime(5_000);
    expect(sources.all).toHaveLength(1);
    expect(modes.at(-1)).toBe('connecting');
    sources.last.open();
    expect(modes.at(-1)).toBe('live');
  });

  it('reloads the screen on reset and resumes after the reset id', () => {
    const { sources, client, onReset, notices } = setup('7-41');
    client.start();
    sources.last.open();
    sources.last.emit('reset', '{}', '9-0');
    expect(onReset).toHaveBeenCalledTimes(1);
    expect(client.lastEventId).toBe('9-0');
    sources.last.emit('run.state', notice(5), '9-1');
    expect(notices).toHaveLength(1);
  });

  it('stops for good on session-expired', () => {
    const { sources, client, onSessionExpired, modes } = setup();
    client.start();
    sources.last.open();
    sources.last.emit('session-expired', '{}', '7-42');
    expect(onSessionExpired).toHaveBeenCalledTimes(1);
    expect(sources.last.closed).toBe(true);
    expect(modes.at(-1)).toBe('closed');
    vi.advanceTimersByTime(60_000);
    expect(sources.all).toHaveLength(1);
  });

  it('falls back to polling every 3 s after repeated failures and returns to the stream', () => {
    const { sources, client, poll, modes } = setup('7-41');
    client.start();
    sources.last.fail(true);
    vi.advanceTimersByTime(1_000);
    sources.last.fail(true);
    vi.advanceTimersByTime(1_000);
    expect(poll).not.toHaveBeenCalled();
    sources.last.fail(true);
    expect(modes.at(-1)).toBe('polling');
    expect(poll).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(3_000);
    expect(poll).toHaveBeenCalledTimes(2);
    vi.advanceTimersByTime(9_000);
    expect(poll).toHaveBeenCalledTimes(5);

    // The stream is tried again while polling; a failed try keeps the polling going.
    const before = sources.all.length;
    vi.advanceTimersByTime(3_000);
    expect(sources.all.length).toBe(before + 1);
    expect(sources.lastParams().get('lastEventId')).toBe('7-41');
    sources.last.fail(true);
    expect(modes.at(-1)).toBe('polling');
    vi.advanceTimersByTime(15_000);
    sources.last.open();
    expect(modes.at(-1)).toBe('live');
    const polls = poll.mock.calls.length;
    vi.advanceTimersByTime(30_000);
    expect(poll).toHaveBeenCalledTimes(polls);
  });

  it('closes the stream and every timer on stop', () => {
    const { sources, client, poll } = setup();
    client.start();
    for (let i = 0; i < 3; i++) {
      sources.last.fail(true);
      vi.advanceTimersByTime(1_000);
    }
    client.stop();
    const opened = sources.all.length;
    const polls = poll.mock.calls.length;
    vi.advanceTimersByTime(120_000);
    expect(sources.all.length).toBe(opened);
    expect(poll).toHaveBeenCalledTimes(polls);
    expect(sources.last.closed).toBe(true);
  });

  it('ignores events of a stream it already replaced', () => {
    const { sources, client, notices } = setup();
    client.start();
    const first = sources.last;
    first.fail(true);
    vi.advanceTimersByTime(1_000);
    first.emit('run.state', notice(9), '7-99');
    expect(notices).toHaveLength(0);
  });
});
