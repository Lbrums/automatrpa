// A horizontal time bar. The geometry goes in SVG attributes, since the reference CSP allows no style
// attribute (ADR-008). It repeats what the text beside it says, so it is hidden from assistive technology.
export interface Segment {
  /** Percent of the width, 0 to 100. */
  start: number;
  length: number;
  tone: 'wait' | 'ok' | 'bad' | 'run' | 'idle';
}

export function TimeBar({ segments }: { segments: readonly Segment[] }) {
  return (
    <svg className="time-bar" aria-hidden="true" focusable="false" width="100%" height="6">
      <rect className="time-track" width="100%" height="6" rx="3" />
      {segments.map((s) => {
        // A very short interval still shows.
        const length = Math.max(s.length, 1.5);
        const start = Math.min(s.start, 100 - length);
        return (
          <rect
            key={`${s.tone}-${s.start}`}
            className={`time-${s.tone}`}
            x={`${start}%`}
            width={`${length}%`}
            height="6"
            rx="3"
          />
        );
      })}
    </svg>
  );
}
