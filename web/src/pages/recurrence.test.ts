import { describe, expect, it } from 'vitest';
import { parseMetrics } from './HealthPage';
import {
  EMPTY_RECURRENCE,
  fromRecurrence,
  recurrenceKind,
  toRecurrence,
  type RecurrenceForm,
} from './recurrence';

const form = (changes: Partial<RecurrenceForm>): RecurrenceForm => ({ ...EMPTY_RECURRENCE, ...changes });

describe('recurrence form', () => {
  it('builds each kind of rule of the recurrence schema v1', () => {
    expect(toRecurrence(form({ kind: 'daily', times: '08:00, 12:30' }))).toEqual({
      daily: { at: ['08:00', '12:30'] },
    });
    expect(
      toRecurrence(
        form({ kind: 'daily', timing: 'every', everyMinutes: '15', everyFrom: '08:00', everyTo: '18:00' }),
      ),
    ).toEqual({ daily: { every: { minutes: 15, from: '08:00', to: '18:00' } } });
    expect(toRecurrence(form({ kind: 'weekly', weekdays: ['mon', 'fri'], businessDaysOnly: true }))).toEqual({
      weekly: { weekdays: ['mon', 'fri'], at: ['08:00'] },
      businessDaysOnly: true,
    });
    expect(toRecurrence(form({ kind: 'monthly', monthMode: 'businessDays', monthDays: '1, -1' }))).toEqual({
      monthly: { businessDays: [1, -1], at: ['08:00'] },
    });
    expect(toRecurrence(form({ kind: 'once', once: '2026-12-01T09:00', businessDaysOnly: true }))).toEqual({
      once: '2026-12-01T09:00',
    });
    expect(toRecurrence(form({ kind: 'cron', cron: ' 0 8 * * 1-5 ' }))).toEqual({ cron: '0 8 * * 1-5' });
    expect(toRecurrence(form({ kind: 'json', json: '{"cron":"0 8 * * *"}' }))).toEqual({ cron: '0 8 * * *' });
  });

  it('never judges what was typed: the API refuses it with its own diagnostics', () => {
    expect(toRecurrence(form({ kind: 'monthly', monthDays: 'primeiro, 2' }))).toEqual({
      monthly: { days: ['primeiro', 2], at: ['08:00'] },
    });
    expect(toRecurrence(form({ kind: 'daily', timing: 'every', everyMinutes: 'dez' }))).toMatchObject({
      daily: { every: { minutes: 'dez' } },
    });
    expect(toRecurrence(form({ kind: 'json', json: '{ não é json' }))).toBe('{ não é json');
  });

  it('opens a stored rule in the fields that cover it, and any other in the JSON editor', () => {
    const weekly = { weekly: { weekdays: ['tue'], every: { minutes: 30, from: '09:00', to: '11:00' } } };
    const f = fromRecurrence(weekly);
    expect(f).toMatchObject({ kind: 'weekly', weekdays: ['tue'], timing: 'every', everyMinutes: '30' });
    expect(toRecurrence(f)).toEqual(weekly);
    const monthly = { monthly: { days: [1, 15], at: ['07:00'] }, businessDaysOnly: true };
    expect(toRecurrence(fromRecurrence(monthly))).toEqual(monthly);
    expect(fromRecurrence({ once: '2026-12-01T09:00' })).toMatchObject({ kind: 'once' });
    expect(fromRecurrence({ cron: '0 8 * * *', businessDaysOnly: true })).toMatchObject({
      kind: 'cron',
      businessDaysOnly: true,
    });
    const odd = { daily: { at: ['08:00'], extra: 1 } };
    expect(fromRecurrence(odd)).toMatchObject({ kind: 'json' });
    expect(JSON.parse(fromRecurrence(odd).json)).toEqual(odd);
    expect(fromRecurrence('texto')).toMatchObject({ kind: 'json' });
  });

  it('names the kind of a stored rule', () => {
    expect(recurrenceKind({ daily: {} })).toBe('daily');
    expect(recurrenceKind({ cron: '* * * * *' })).toBe('cron');
    expect(recurrenceKind({ other: 1 })).toBeUndefined();
    expect(recurrenceKind(null)).toBeUndefined();
  });
});

describe('metrics summary', () => {
  it('reads the samples of the Prometheus text format and skips comments and garbage', () => {
    const samples = parseMetrics(
      [
        '# HELP automatrpa_runs Runs.',
        '# TYPE automatrpa_runs gauge',
        'automatrpa_runs{environment="production",state="failed"} 2',
        'automatrpa_queue_runs 0 1700000000000',
        '<script>x</script>',
        '',
      ].join('\n'),
    );
    expect(samples).toEqual([
      { id: '0', name: 'automatrpa_runs', labels: '{environment="production",state="failed"}', value: '2' },
      { id: '1', name: 'automatrpa_queue_runs', labels: '', value: '0' },
    ]);
  });

  it('keeps at most 300 samples', () => {
    const text = Array.from({ length: 400 }, (_, i) => `m_${i} ${i}`).join('\n');
    expect(parseMetrics(text)).toHaveLength(300);
  });
});
