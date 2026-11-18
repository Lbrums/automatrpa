// Real-time notices over GET /api/v1/events (ADR-009, CA-015.1). The rest of the interface sees notices,
// resets and the update mode, never the transport (ADR-008).
//
// - The stream starts from the `position` of the snapshot the screen read (`?lastEventId=`, because the
//   browser cannot send Last-Event-ID on the first connection).
// - Ids are `<epoch>-<sequence>`. A notice already seen in the same epoch is dropped; the cache also applies a
//   notice only when its `version` is newer.
// - `reset` means the sequence broke (core restart, buffer exhausted, slow client): reload the screen.
// - `session-expired` closes the stream for good.
// - When the stream fails repeatedly (a proxy that buffers it, for example) the layer polls every 3 s, shows
//   the reduced mode and keeps trying the stream again.
import { streamUrl, type Schemas } from '../api/client';
import {
  browserEventSource,
  EVENT_SOURCE_CLOSED,
  FailureWindow,
  type EventSourceFactory,
  type EventSourceLike,
} from './eventSource';

export type EventNotice = Schemas['EventNotice'];
export type StreamMode = 'connecting' | 'live' | 'polling' | 'closed';

export const NOTICE_TYPES = [
  'run.state',
  'step.state',
  'attempt.state',
  'queue.changed',
  'agent.state',
] as const;

const EVENT_ID = /^(\d{1,15})-(\d{1,15})$/;
const MAX_DATA_LENGTH = 16 * 1024;

export interface EventStreamOptions {
  /** Query filters of GET /events (environment, folder, flow, run). */
  filters: Record<string, string | undefined>;
  /** `position` of the snapshot the screen shows. */
  position?: string | undefined;
  onNotice: (notice: EventNotice) => void;
  onReset: () => void;
  onSessionExpired: () => void;
  /** Refetch of the screen while degraded. */
  poll: () => void;
  onModeChange?: (mode: StreamMode) => void;
  createEventSource?: EventSourceFactory;
  /** Failures inside `failureWindowMs` that switch to polling. */
  failuresBeforePolling?: number;
  failureWindowMs?: number;
  pollIntervalMs?: number;
  /** Delay before reopening a stream the browser gave up on. */
  reconnectDelayMs?: number;
  /** While polling, how often the stream is tried again. */
  streamRetryMs?: number;
}

export interface ParsedEventId {
  epoch: number;
  sequence: number;
}

export function parseEventId(id: string): ParsedEventId | undefined {
  const m = EVENT_ID.exec(id);
  if (!m) return undefined;
  return { epoch: Number(m[1]), sequence: Number(m[2]) };
}

/** Parses the single-line JSON of a notice; anything malformed is ignored, never thrown at the screen. */
export function parseNotice(type: string, data: string): EventNotice | undefined {
  if (data.length > MAX_DATA_LENGTH) return undefined;
  let value: unknown;
  try {
    value = JSON.parse(data);
  } catch {
    return undefined;
  }
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return undefined;
  const notice = value as Record<string, unknown>;
  if (notice.type !== type || typeof notice.at !== 'string') return undefined;
  if (notice.version !== undefined && !Number.isSafeInteger(notice.version)) return undefined;
  return notice as unknown as EventNotice;
}

export class EventStreamClient {
  private readonly options: Required<
    Omit<EventStreamOptions, 'position' | 'onModeChange' | 'createEventSource'>
  > &
    Pick<EventStreamOptions, 'onModeChange'>;
  private readonly factory: EventSourceFactory;
  private readonly failures: FailureWindow;
  private source: EventSourceLike | undefined;
  private lastId: string | undefined;
  private last: ParsedEventId | undefined;
  private mode: StreamMode = 'closed';
  private stopped = true;
  private reconnectTimer: ReturnType<typeof setTimeout> | undefined;
  private pollTimer: ReturnType<typeof setInterval> | undefined;
  private retryTimer: ReturnType<typeof setTimeout> | undefined;

  constructor(options: EventStreamOptions) {
    this.options = {
      filters: options.filters,
      onNotice: options.onNotice,
      onReset: options.onReset,
      onSessionExpired: options.onSessionExpired,
      poll: options.poll,
      onModeChange: options.onModeChange,
      failuresBeforePolling: options.failuresBeforePolling ?? 3,
      failureWindowMs: options.failureWindowMs ?? 30_000,
      pollIntervalMs: options.pollIntervalMs ?? 3_000,
      reconnectDelayMs: options.reconnectDelayMs ?? 1_000,
      streamRetryMs: options.streamRetryMs ?? 15_000,
    };
    this.factory = options.createEventSource ?? browserEventSource;
    this.failures = new FailureWindow(this.options.failuresBeforePolling, this.options.failureWindowMs);
    this.remember(options.position);
  }

  /** Id of the last event received (or the starting position): where a new connection resumes. */
  get lastEventId(): string | undefined {
    return this.lastId;
  }

  get currentMode(): StreamMode {
    return this.mode;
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
    this.clearTimers();
    this.setMode('closed');
  }

  /** URL of the next connection: the filters plus the position to resume from. */
  url(): string {
    return streamUrl('/events', {}, { ...this.options.filters, lastEventId: this.lastId });
  }

  private open(): void {
    this.closeSource();
    const source = this.factory(this.url());
    this.source = source;
    source.onopen = () => {
      if (this.source !== source || this.stopped) return;
      this.stopPolling();
      this.setMode('live');
    };
    source.onerror = () => {
      if (this.source !== source || this.stopped) return;
      this.onFailure(source);
    };
    for (const type of NOTICE_TYPES) {
      source.addEventListener(type, (ev) => {
        if (this.source === source && !this.stopped) this.onNoticeEvent(type, ev);
      });
    }
    source.addEventListener('reset', (ev) => {
      if (this.source !== source || this.stopped) return;
      this.remember(ev.lastEventId);
      this.options.onReset();
    });
    source.addEventListener('session-expired', () => {
      if (this.source !== source || this.stopped) return;
      this.stop();
      this.options.onSessionExpired();
    });
  }

  private onNoticeEvent(type: string, ev: MessageEvent<string>): void {
    const id = parseEventId(ev.lastEventId);
    if (id && this.last && id.epoch === this.last.epoch && id.sequence <= this.last.sequence) return;
    this.remember(ev.lastEventId);
    const notice = parseNotice(type, ev.data);
    if (notice) this.options.onNotice(notice);
  }

  private remember(id: string | undefined): void {
    if (id === undefined) return;
    const parsed = parseEventId(id);
    if (!parsed) return;
    this.lastId = id;
    this.last = parsed;
  }

  private onFailure(source: EventSourceLike): void {
    const degrade = this.failures.record();
    if (this.mode === 'polling') {
      // A retry of the stream failed while polling: keep polling and try again later.
      this.closeSource();
      this.scheduleStreamRetry();
      return;
    }
    if (degrade) {
      this.enterPolling();
      return;
    }
    this.setMode('connecting');
    if (source.readyState === EVENT_SOURCE_CLOSED) {
      // The browser gave up (an HTTP error, for example): reopen from the last id ourselves.
      this.closeSource();
      this.reconnectTimer = setTimeout(() => {
        this.reconnectTimer = undefined;
        if (!this.stopped) this.open();
      }, this.options.reconnectDelayMs);
    }
    // Otherwise the browser reconnects by itself and sends Last-Event-ID.
  }

  private enterPolling(): void {
    this.closeSource();
    this.setMode('polling');
    this.options.poll();
    this.pollTimer = setInterval(() => {
      if (!this.stopped) this.options.poll();
    }, this.options.pollIntervalMs);
    this.scheduleStreamRetry();
  }

  private scheduleStreamRetry(): void {
    if (this.retryTimer !== undefined) return;
    this.retryTimer = setTimeout(() => {
      this.retryTimer = undefined;
      if (!this.stopped) this.open();
    }, this.options.streamRetryMs);
  }

  private stopPolling(): void {
    if (this.pollTimer !== undefined) clearInterval(this.pollTimer);
    this.pollTimer = undefined;
    if (this.retryTimer !== undefined) clearTimeout(this.retryTimer);
    this.retryTimer = undefined;
    this.failures.clear();
  }

  private closeSource(): void {
    if (this.source) {
      this.source.onopen = null;
      this.source.onerror = null;
      this.source.close();
    }
    this.source = undefined;
  }

  private clearTimers(): void {
    if (this.reconnectTimer !== undefined) clearTimeout(this.reconnectTimer);
    this.reconnectTimer = undefined;
    this.stopPolling();
  }

  private setMode(mode: StreamMode): void {
    if (this.mode === mode) return;
    this.mode = mode;
    this.options.onModeChange?.(mode);
  }
}
