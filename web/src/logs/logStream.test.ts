// Live log of an attempt (ADR-009): resumed by position, duplicates dropped, `end`, degraded polling.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FakeEventSources } from '../../tests/fakeEventSource';
import type { StreamMode } from '../events/eventStream';
import { LogStreamClient, parseLogLine, type LogLine } from './logStream';

const ATTEMPT = '0190a000-0000-7000-8000-0000000000a1';

function line(seq: number, message = `line ${seq}`): LogLine {
  return { seq, at: '2026-11-12T10:00:00Z', level: 'info', source: 'stdout', message };
}

function setup(after = 10) {
  const sources = new FakeEventSources();
  const received: LogLine[] = [];
  const modes: StreamMode[] = [];
  const onEnd = vi.fn();
  const onSessionExpired = vi.fn();
  const fetchAfter = vi.fn(async (from: number) => ({ items: [line(from + 1)], position: from + 1 }));
  const client = new LogStreamClient({
    attemptId: ATTEMPT,
    after,
    onLines: (lines) => received.push(...lines),
    onEnd,
    onSessionExpired,
    fetchAfter,
    onModeChange: (m) => modes.push(m),
    createEventSource: sources.factory,
  });
  return { sources, received, modes, onEnd, onSessionExpired, fetchAfter, client };
}

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

describe('parseLogLine', () => {
  it('accepts a line of the contract and rejects anything else', () => {
    expect(parseLogLine(JSON.stringify(line(1)))).toEqual(line(1));
    expect(parseLogLine('nope')).toBeUndefined();
    expect(parseLogLine(JSON.stringify({ ...line(1), seq: 0 }))).toBeUndefined();
    expect(parseLogLine(JSON.stringify({ ...line(1), level: 'fatal' }))).toBeUndefined();
    expect(parseLogLine(JSON.stringify({ ...line(1), message: 3 }))).toBeUndefined();
    expect(parseLogLine('x'.repeat(70_000))).toBeUndefined();
  });
});

describe('LogStreamClient', () => {
  it('starts after the position of the snapshot', () => {
    const { sources, client } = setup(10);
    client.start();
    const url = new URL(sources.last.url, 'http://localhost');
    expect(url.pathname).toBe(`/api/v1/attempts/${ATTEMPT}/logs/stream`);
    expect(url.searchParams.get('after')).toBe('10');
  });

  it('appends new lines once, in order', () => {
    const { sources, client, received } = setup(10);
    client.start();
    sources.last.open();
    sources.last.emit('log', line(10), '10');
    sources.last.emit('log', line(11), '11');
    sources.last.emit('log', line(11), '11');
    sources.last.emit('log', line(12), '12');
    sources.last.emit('log', '{broken', '13');
    expect(received.map((l) => l.seq)).toEqual([11, 12]);
    expect(client.position).toBe(12);
  });

  it('reconnects after the last line held', () => {
    const { sources, client } = setup(10);
    client.start();
    sources.last.open();
    sources.last.emit('log', line(11), '11');
    sources.last.fail(false);
    expect(sources.last.closed).toBe(true);
    vi.advanceTimersByTime(1_000);
    expect(sources.all).toHaveLength(2);
    expect(sources.lastParams().get('after')).toBe('11');
  });

  it('ends when the attempt ends', () => {
    const { sources, client, onEnd, modes } = setup();
    client.start();
    sources.last.open();
    sources.last.emit('end', '{}');
    expect(onEnd).toHaveBeenCalledTimes(1);
    expect(sources.last.closed).toBe(true);
    expect(modes.at(-1)).toBe('closed');
    vi.advanceTimersByTime(60_000);
    expect(sources.all).toHaveLength(1);
  });

  it('stops on session-expired', () => {
    const { sources, client, onSessionExpired } = setup();
    client.start();
    sources.last.emit('session-expired', '{}');
    expect(onSessionExpired).toHaveBeenCalledTimes(1);
    expect(sources.last.closed).toBe(true);
  });

  it('polls GET /logs every 3 s after repeated failures, from the last line held', async () => {
    const { sources, client, fetchAfter, received, modes } = setup(10);
    client.start();
    for (let i = 0; i < 3; i++) {
      sources.last.fail(true);
      if (i < 2) vi.advanceTimersByTime(1_000);
    }
    expect(modes.at(-1)).toBe('polling');
    await vi.advanceTimersByTimeAsync(0);
    expect(fetchAfter).toHaveBeenLastCalledWith(10);
    await vi.advanceTimersByTimeAsync(3_000);
    expect(fetchAfter).toHaveBeenLastCalledWith(11);
    expect(received.map((l) => l.seq)).toEqual([11, 12]);
    // The stream comes back: polling stops and the stream resumes after the last line.
    await vi.advanceTimersByTimeAsync(12_000);
    const calls = fetchAfter.mock.calls.length;
    sources.last.open();
    expect(modes.at(-1)).toBe('live');
    // The retry asked for the lines after the last one held when it connected.
    const resumedAfter = Number(sources.lastParams().get('after'));
    expect(resumedAfter).toBeGreaterThan(10);
    expect(resumedAfter).toBeLessThanOrEqual(client.position);
    // Lines the polling already showed are not shown twice.
    sources.last.emit('log', line(resumedAfter + 1), String(resumedAfter + 1));
    expect(new Set(received.map((l) => l.seq)).size).toBe(received.length);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fetchAfter).toHaveBeenCalledTimes(calls);
  });
});
