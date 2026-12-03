import type { Schemas } from '../api/client';

export type Weekday = Schemas['Weekday'];
/** Monday first. */
export const WEEK: readonly Weekday[] = [
  'monday',
  'tuesday',
  'wednesday',
  'thursday',
  'friday',
  'saturday',
  'sunday',
];
