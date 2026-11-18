// The subset of the browser EventSource the event layer uses, so tests can drive it without a network.
export interface EventSourceLike {
  readonly readyState: number;
  onopen: ((this: EventSourceLike, ev: Event) => unknown) | null;
  onerror: ((this: EventSourceLike, ev: Event) => unknown) | null;
  addEventListener(type: string, listener: (ev: MessageEvent<string>) => void): void;
  close(): void;
}

export type EventSourceFactory = (url: string) => EventSourceLike;

export const EVENT_SOURCE_CLOSED = 2;

/** Same origin only, with the session cookie (ADR-008, ADR-009). */
export const browserEventSource: EventSourceFactory = (url) =>
  new EventSource(url, { withCredentials: false }) as unknown as EventSourceLike;

/** Failures within this window count towards the degraded mode. */
export class FailureWindow {
  private readonly times: number[] = [];
  constructor(
    private readonly threshold: number,
    private readonly windowMs: number,
    private readonly now: () => number = Date.now,
  ) {}
  /** Records one failure; true when the threshold is reached. */
  record(): boolean {
    const t = this.now();
    this.times.push(t);
    while (this.times.length > 0 && t - (this.times[0] ?? t) > this.windowMs) this.times.shift();
    return this.times.length >= this.threshold;
  }
  clear(): void {
    this.times.length = 0;
  }
}
