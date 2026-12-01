// Local line icons: nothing is loaded from another origin and nothing needs an inline style (ADR-008). They are
// decoration next to a text label, so they are hidden from assistive technology.
const PATHS = {
  flows: 'M6 3a3 3 0 1 0 0 6 3 3 0 0 0 0-6ZM18 15a3 3 0 1 0 0 6 3 3 0 0 0 0-6ZM6 9v5a4 4 0 0 0 4 4h5',
  runs: 'M7 4.5v15l12-7.5Z',
  schedules: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18ZM12 7v5l3.5 2',
  calendars: 'M5 5h14a1 1 0 0 1 1 1v13a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1ZM4 10h16M8 3v4M16 3v4',
  ide: 'm8 8-4 4 4 4M16 8l4 4-4 4M13.5 5l-3 14',
  promotions: 'M12 20V5M6 11l6-6 6 6',
  health: 'M3 12h4l3-7 4 14 3-7h4',
  user: 'M12 4a4 4 0 1 0 0 8 4 4 0 0 0 0-8ZM4 21a8 8 0 0 1 16 0',
  collapse: 'M4 5h16v14H4ZM9 5v14M16 9l-3 3 3 3',
  expand: 'M4 5h16v14H4ZM9 5v14M13 9l3 3-3 3',
  logout: 'M9 4H5v16h4M15 8l4 4-4 4M19 12H9',
  logs: 'M4 4h16v16H4ZM8 9l3 3-3 3M13 15h3',
  image: 'M4 5h16v14H4ZM4 17l6-6 4 4 3-3 3 3',
  file: 'M6 3h8l4 4v14H6ZM14 3v4h4',
  download: 'M12 4v11M7 11l5 5 5-5M5 20h14',
  lock: 'M6 11h12v9H6ZM9 11V8a3 3 0 0 1 6 0v3',
  alert: 'M12 4 21 19H3ZM12 10v4M12 16.5v.1',
  chevron: 'm9 6 6 6-6 6',
  stateOk: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18ZM8 12.5l2.5 2.5 5-5.5',
  stateBad: 'M12 2.5 21.5 12 12 21.5 2.5 12ZM9 9l6 6M15 9l-6 6',
  stateQueued: 'M12 3v2M18.4 5.6 17 7M21 12h-2M18.4 18.4 17 17M12 21v-2M5.6 18.4 7 17M3 12h2M5.6 5.6 7 7',
  stateRunning: 'M21 12a9 9 0 1 1-9-9',
  stateCancelled: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18ZM6 18 18 6',
  stateExpired: 'M6 3h12M6 21h12M8 3c0 6 8 6 8 0M8 21c0-6 8-6 8 0',
  stateInfo: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18ZM12 11v5M12 8v.1',
} as const;

export type IconName = keyof typeof PATHS;

export function Icon({ name }: { name: IconName }) {
  return (
    <svg
      className="icon"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.8"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={PATHS[name]} />
    </svg>
  );
}
