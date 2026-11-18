import type { EventSourceFactory, EventSourceLike } from '../src/events/eventSource';

/** A scriptable EventSource: tests open it, fail it and push named events with ids. */
export class FakeEventSource implements EventSourceLike {
  static readonly CONNECTING = 0;
  static readonly OPEN = 1;
  static readonly CLOSED = 2;

  readyState = FakeEventSource.CONNECTING;
  onopen: EventSourceLike['onopen'] = null;
  onerror: EventSourceLike['onerror'] = null;
  closed = false;
  private readonly listeners = new Map<string, ((ev: MessageEvent<string>) => void)[]>();
  private lastEventId = '';

  constructor(readonly url: string) {}

  addEventListener(type: string, listener: (ev: MessageEvent<string>) => void): void {
    const list = this.listeners.get(type) ?? [];
    list.push(listener);
    this.listeners.set(type, list);
  }

  close(): void {
    this.closed = true;
    this.readyState = FakeEventSource.CLOSED;
  }

  open(): void {
    this.readyState = FakeEventSource.OPEN;
    this.onopen?.call(this, new Event('open'));
  }

  /** A network error; `closed` means the browser gave up (an HTTP error status, for example). */
  fail(closed = false): void {
    this.readyState = closed ? FakeEventSource.CLOSED : FakeEventSource.CONNECTING;
    this.onerror?.call(this, new Event('error'));
  }

  /** Like the browser: an event without an id keeps the last id. */
  emit(type: string, data: unknown, id?: string): void {
    if (id !== undefined) this.lastEventId = id;
    const ev = new MessageEvent<string>(type, {
      data: typeof data === 'string' ? data : JSON.stringify(data),
      lastEventId: this.lastEventId,
    });
    for (const listener of this.listeners.get(type) ?? []) listener(ev);
  }
}

export class FakeEventSources {
  readonly all: FakeEventSource[] = [];
  readonly factory: EventSourceFactory = (url) => {
    const source = new FakeEventSource(url);
    this.all.push(source);
    return source;
  };
  get last(): FakeEventSource {
    const source = this.all.at(-1);
    if (!source) throw new Error('no EventSource was opened');
    return source;
  }
  /** The query string of the last connection. */
  lastParams(): URLSearchParams {
    return new URL(this.last.url, 'http://localhost').searchParams;
  }
}
