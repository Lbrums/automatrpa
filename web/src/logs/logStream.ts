// Live log of an attempt over GET /attempts/{id}/logs/stream (ADR-009). The log stream is resumed by
// position, not by the event buffer: every (re)connection asks for the lines after the last `seq` the screen
// holds, and a line already held is dropped. If the stream fails repeatedly the client polls
// GET /attempts/{id}/logs every 3 s instead, and tries the stream again from time to time.
import { streamUrl, type Schemas } from '../api/client';
import {
  browserEventSource,
  FailureWindow,
  type EventSourceFactory,
  type EventSourceLike,
} from '../events/eventSource';
import type { StreamMode } from '../events/eventStream';

export type LogLine = Schemas['LogLine'];

const MAX_DATA_LENGTH = 64 * 1024;
const LEVELS = new Set(['debug', 'info', 'warning', 'error']);
const SOURCES = new Set(['step', 'stdout', 'stderr', 'agent', 'core']);

/** A value checked against the LogLine contract, or undefined. */
export function validLogLine(value: unknown): LogLine | undefined {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return undefined;
  const line = value as Record<string, unknown>;
  if (!Number.isSafeInteger(line.seq) || (line.seq as number) < 1) return undefined;
  if (typeof line.at !== 'string' || typeof line.message !== 'string') return undefined;
  if (typeof line.level !== 'string' || !LEVELS.has(line.level)) return undefined;
  if (typeof line.source !== 'string' || !SOURCES.has(line.source)) return undefined;
  if (line.message.length > MAX_DATA_LENGTH) return undefined;
  return line as unknown as LogLine;
}

export function parseLogLine(data: string): LogLine | undefined {
  if (data.length > MAX_DATA_LENGTH) return undefined;
  try {
    return validLogLine(JSON.parse(data));
  } catch {
    return undefined;
  }
}

export interface LogStreamOptions {
  attemptId: string;
  /** `seq` of the last line the screen holds. */
  after: number;
  onLines: (lines: LogLine[]) => void;
  onEnd: () => void;
  onSessionExpired: () => void;
  /** Degraded mode: one page of lines after `after`. */
  fetchAfter: (after: number) => Promise<{ items: LogLine[]; position: number }>;
  onModeChange?: (mode: StreamMode) => void;
  createEventSource?: EventSourceFactory;
  failuresBeforePolling?: number;
  failureWindowMs?: number;
  pollIntervalMs?: number;
  reconnectDelayMs?: number;
  streamRetryMs?: number;
}

export class LogStreamClient {
  private readonly factory: EventSourceFactory;
  private readonly failures: FailureWindow;
  private source: EventSourceLike | undefined;
  private lastSeq: number;
  private mode: StreamMode = 'closed';
  private stopped = true;
  private timers = new Set<ReturnType<typeof setTimeout>>();
  private pollTimer: ReturnType<typeof setInterval> | undefined;
  private polling = false;

  constructor(private readonly options: LogStreamOptions) {
    this.factory = options.createEventSource ?? browserEventSource;
    this.failures = new FailureWindow(options.failuresBeforePolling ?? 3, options.failureWindowMs ?? 30_000);
    this.lastSeq = options.after;
  }

  get position(): number {
    return this.lastSeq;
  }

  start(): void {
    if (!this.stopped) return;
    this.stopped = false;
    this.setMode('connecting');
    this.open();
  }

  stop(): void {
    this.stopped = true;
    this.closeSource();
    for (const t of this.timers) clearTimeout(t);
    this.timers.clear();
    this.stopPolling();
    this.setMode('closed');
  }

  url(): string {
    return streamUrl(
      '/attempts/{attemptId}/logs/stream',
      { attemptId: this.options.attemptId },
      { after: this.lastSeq },
    );
  }

  private open(): void {
    this.closeSource();
    const source = this.factory(this.url());
    this.source = source;
    source.onopen = () => {
      if (this.source !== source || this.stopped) return;
      this.stopPolling();
      this.failures.clear();
      this.setMode('live');
    };
    source.onerror = () => {
      if (this.source !== source || this.stopped) return;
      // Always reconnect ourselves, so the new connection asks for the lines after the last one held.
      this.closeSource();
      const degrade = this.failures.record();
      if (degrade && this.mode !== 'polling') this.startPolling();
      if (this.mode !== 'polling') this.setMode('connecting');
      this.later(
        () => this.open(),
        this.mode === 'polling'
          ? (this.options.streamRetryMs ?? 15_000)
          : (this.options.reconnectDelayMs ?? 1_000),
      );
    };
    source.addEventListener('log', (ev) => {
      if (this.source !== source || this.stopped) return;
      const line = parseLogLine(ev.data);
      if (line) this.accept([line]);
    });
    source.addEventListener('end', () => {
      if (this.source !== source || this.stopped) return;
      this.stop();
      this.options.onEnd();
    });
    source.addEventListener('session-expired', () => {
      if (this.source !== source || this.stopped) return;
      this.stop();
      this.options.onSessionExpired();
    });
  }

  private accept(lines: readonly LogLine[]): void {
    const fresh: LogLine[] = [];
    for (const line of lines) {
      if (line.seq > this.lastSeq) {
        fresh.push(line);
        this.lastSeq = line.seq;
      }
    }
    if (fresh.length > 0) this.options.onLines(fresh);
  }

  private startPolling(): void {
    this.setMode('polling');
    const tick = async () => {
      if (this.stopped || this.polling) return;
      this.polling = true;
      try {
        const page = await this.options.fetchAfter(this.lastSeq);
        if (!this.stopped)
          this.accept(page.items.filter((l) => parseLogLine(JSON.stringify(l)) !== undefined));
      } catch {
        // The next tick tries again; a 401 ends the session through the API client.
      } finally {
        this.polling = false;
      }
    };
    void tick();
    this.pollTimer = setInterval(() => void tick(), this.options.pollIntervalMs ?? 3_000);
  }

  private stopPolling(): void {
    if (this.pollTimer !== undefined) clearInterval(this.pollTimer);
    this.pollTimer = undefined;
  }

  private later(fn: () => void, ms: number): void {
    const t = setTimeout(() => {
      this.timers.delete(t);
      if (!this.stopped) fn();
    }, ms);
    this.timers.add(t);
  }

  private closeSource(): void {
    if (this.source) {
      this.source.onopen = null;
      this.source.onerror = null;
      this.source.close();
    }
    this.source = undefined;
  }

  private setMode(mode: StreamMode): void {
    if (this.mode === mode) return;
    this.mode = mode;
    this.options.onModeChange?.(mode);
  }
}
