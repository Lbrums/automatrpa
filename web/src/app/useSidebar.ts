// The width of the menu is a per-viewer convenience: it is remembered in the browser when it can be, and the
// screen works the same without it (private window, blocked site data).
import { useEffect, useState } from 'react';

const KEY = 'automatrpa.menuCollapsed';
/** The width from which the menu sits at the side; narrower screens show it across the top. */
const WIDE = '(min-width: 60.001rem)';

function stored(): boolean {
  try {
    return window.localStorage.getItem(KEY) === 'true';
  } catch {
    return false;
  }
}

export function useSidebar(): { collapsed: boolean; toggle: () => void } {
  const [chosen, setChosen] = useState(stored);
  const [wide, setWide] = useState(() => window.matchMedia?.(WIDE).matches ?? true);
  useEffect(() => {
    const media = window.matchMedia?.(WIDE);
    if (!media) return;
    const update = () => setWide(media.matches);
    media.addEventListener('change', update);
    return () => media.removeEventListener('change', update);
  }, []);
  return {
    collapsed: chosen && wide,
    toggle: () => {
      setChosen(!chosen);
      try {
        window.localStorage.setItem(KEY, String(!chosen));
      } catch {
        // Not remembered; nothing else depends on it.
      }
    },
  };
}
