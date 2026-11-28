// The schedule form's model of a recurrence rule (schemas/recurrence/v1.schema.json, RF-007) and its conversion
// to and from the rule the API takes. The conversion only reshapes what was typed: it never decides that a value
// is wrong. Whatever the user typed goes to the API, which answers 422 with its diagnostics (ADR-008, ADR-011).

export const RECURRENCE_KINDS = ['daily', 'weekly', 'monthly', 'once', 'cron', 'json'] as const;
export type RecurrenceKind = (typeof RECURRENCE_KINDS)[number];

export const WEEKDAYS = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'] as const;
export type RecurrenceWeekday = (typeof WEEKDAYS)[number];

export interface RecurrenceForm {
  kind: RecurrenceKind;
  /** Fixed times (`at`) or every N minutes in a window (`every`). */
  timing: 'at' | 'every';
  /** Times HH:MM separated by commas or spaces. */
  times: string;
  everyMinutes: string;
  everyFrom: string;
  everyTo: string;
  weekdays: string[];
  monthMode: 'days' | 'businessDays';
  /** Days of the month separated by commas or spaces: 1 to 31, or -1 (the last). */
  monthDays: string;
  /** Local date and time YYYY-MM-DDTHH:MM. */
  once: string;
  cron: string;
  businessDaysOnly: boolean;
  /** The rule as JSON, for any rule the form fields do not cover. */
  json: string;
}

export const EMPTY_RECURRENCE: RecurrenceForm = {
  kind: 'daily',
  timing: 'at',
  times: '08:00',
  everyMinutes: '60',
  everyFrom: '08:00',
  everyTo: '18:00',
  weekdays: ['mon', 'tue', 'wed', 'thu', 'fri'],
  monthMode: 'days',
  monthDays: '1',
  once: '',
  cron: '',
  businessDaysOnly: false,
  json: '{\n  "daily": { "at": ["08:00"] }\n}',
};

function tokens(text: string): string[] {
  return text
    .split(/[\s,;]+/)
    .map((s) => s.trim())
    .filter((s) => s !== '');
}

/** A whole number as a number; anything else as typed, for the API to refuse. */
function integer(text: string): number | string {
  const trimmed = text.trim();
  return /^-?\d{1,9}$/.test(trimmed) ? Number(trimmed) : trimmed;
}

function timing(form: RecurrenceForm): Record<string, unknown> {
  if (form.timing === 'every') {
    return {
      every: { minutes: integer(form.everyMinutes), from: form.everyFrom.trim(), to: form.everyTo.trim() },
    };
  }
  return { at: tokens(form.times) };
}

/**
 * The rule to send. A JSON text that does not parse is sent as the text itself, so the refusal and its message
 * come from the API like any other.
 */
export function toRecurrence(form: RecurrenceForm): unknown {
  const businessDaysOnly = form.businessDaysOnly ? { businessDaysOnly: true } : {};
  switch (form.kind) {
    case 'daily':
      return { daily: timing(form), ...businessDaysOnly };
    case 'weekly':
      return { weekly: { weekdays: form.weekdays, ...timing(form) }, ...businessDaysOnly };
    case 'monthly':
      return {
        monthly: { [form.monthMode]: tokens(form.monthDays).map(integer), ...timing(form) },
        ...businessDaysOnly,
      };
    case 'once':
      return { once: form.once.trim() };
    case 'cron':
      return { cron: form.cron.trim(), ...businessDaysOnly };
    case 'json':
      try {
        return JSON.parse(form.json) as unknown;
      } catch {
        return form.json;
      }
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function strings(value: unknown): string[] | undefined {
  return Array.isArray(value) && value.every((v) => typeof v === 'string') ? value : undefined;
}

function readTiming(
  rule: Record<string, unknown>,
  allowed: readonly string[],
): Partial<RecurrenceForm> | undefined {
  if (Object.keys(rule).some((k) => !allowed.includes(k) && k !== 'at' && k !== 'every')) return undefined;
  const at = rule.at === undefined ? undefined : strings(rule.at);
  if (rule.at !== undefined && at === undefined) return undefined;
  if (rule.every !== undefined) {
    const every = rule.every;
    if (rule.at !== undefined || !isRecord(every)) return undefined;
    const { minutes, from, to } = every;
    if (typeof minutes !== 'number' || typeof from !== 'string' || typeof to !== 'string') return undefined;
    return { timing: 'every', everyMinutes: String(minutes), everyFrom: from, everyTo: to };
  }
  return { timing: 'at', times: (at ?? []).join(', ') };
}

/** The form fields of a stored rule; a rule they do not cover opens in the JSON editor. */
export function fromRecurrence(rule: unknown): RecurrenceForm {
  const json = JSON.stringify(rule, null, 2);
  const fallback: RecurrenceForm = { ...EMPTY_RECURRENCE, kind: 'json', json };
  if (!isRecord(rule)) return fallback;
  const businessDaysOnly = rule.businessDaysOnly === true;
  const base = { ...EMPTY_RECURRENCE, json, businessDaysOnly };
  const keys = Object.keys(rule).filter((k) => k !== 'businessDaysOnly');
  if (keys.length !== 1) return fallback;
  if (typeof rule.once === 'string' && !('businessDaysOnly' in rule))
    return { ...base, kind: 'once', once: rule.once };
  if (typeof rule.cron === 'string') return { ...base, kind: 'cron', cron: rule.cron };
  if (isRecord(rule.daily)) {
    const t = readTiming(rule.daily, []);
    return t ? { ...base, ...t, kind: 'daily' } : fallback;
  }
  if (isRecord(rule.weekly)) {
    const weekdays = strings(rule.weekly.weekdays);
    const t = readTiming(rule.weekly, ['weekdays']);
    return t && weekdays ? { ...base, ...t, kind: 'weekly', weekdays } : fallback;
  }
  if (isRecord(rule.monthly)) {
    const mode = Array.isArray(rule.monthly.businessDays) ? 'businessDays' : 'days';
    const days = rule.monthly[mode];
    const t = readTiming(rule.monthly, [mode]);
    if (!t || !Array.isArray(days) || !days.every((d) => typeof d === 'number')) return fallback;
    return { ...base, ...t, kind: 'monthly', monthMode: mode, monthDays: days.join(', ') };
  }
  return fallback;
}

/** The kind of a stored rule, to name it in lists. */
export function recurrenceKind(rule: unknown): Exclude<RecurrenceKind, 'json'> | undefined {
  if (!isRecord(rule)) return undefined;
  return (['daily', 'weekly', 'monthly', 'once', 'cron'] as const).find((k) => k in rule);
}
