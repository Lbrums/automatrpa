import { describe, expect, it } from 'vitest';
import type { Schemas } from '../api/client';
import { can, canReadCalendars } from './permissions';

const FOLDER_A = '0190a000-0000-7000-8000-00000000f0a1';
const FOLDER_B = '0190a000-0000-7000-8000-00000000f0b1';

function session(roles: Schemas['Session']['roles']): Schemas['Session'] {
  return {
    user: { id: '0190a000-0000-7000-8000-00000000c001', username: 'ana.teste', displayName: 'Ana Teste' },
    roles,
    csrfToken: 'csrf-fake',
    expiresAt: '2026-11-12T18:00:00Z',
  };
}

describe('permissions shown by the interface (RF-019 matrix, api-specification 3)', () => {
  it('an operator of one folder manages the schedules of that folder only', () => {
    const s = session([{ role: 'operator', environment: 'production', folderId: FOLDER_A }]);
    expect(can(s, 'schedule.manage', { environment: 'production', folderId: FOLDER_A })).toBe(true);
    expect(can(s, 'schedule.manage', { environment: 'production', folderId: FOLDER_B })).toBe(false);
    expect(can(s, 'schedule.manage', { environment: 'production' })).toBe(true);
    expect(can(s, 'schedule.manage', { environment: 'development' })).toBe(false);
    expect(can(s, 'calendar.manage', { environment: 'production', folderId: 'environment' })).toBe(false);
    // Calendars are read with schedule.manage.
    expect(canReadCalendars(s, 'production')).toBe(true);
  });

  it('calendars and users are managed only with a grant on the whole environment', () => {
    const folder = session([{ role: 'administrator', environment: 'production', folderId: FOLDER_A }]);
    expect(can(folder, 'calendar.manage', { environment: 'production', folderId: 'environment' })).toBe(
      false,
    );
    const whole = session([{ role: 'administrator', environment: 'production', folderId: null }]);
    expect(can(whole, 'calendar.manage', { environment: 'production', folderId: 'environment' })).toBe(true);
    expect(can(whole, 'schedule.manage', { environment: 'production' })).toBe(false);
    expect(can(whole, 'metrics.read', { environment: undefined })).toBe(true);
  });

  it('a reader or an auditor only views', () => {
    for (const role of ['reader', 'auditor'] as const) {
      const s = session([{ role, environment: 'production', folderId: null }]);
      expect(can(s, 'history.view', { environment: 'production' })).toBe(true);
      expect(can(s, 'schedule.manage', { environment: 'production' })).toBe(false);
      expect(can(s, 'metrics.read', { environment: undefined })).toBe(false);
      expect(canReadCalendars(s, 'production')).toBe(false);
    }
  });
});
