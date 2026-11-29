// What the session's roles allow, used only to show or hide actions (RF-016). The API stays the authority: a
// hidden action forced by hand is refused there (CA-016.2), and every answer of the API is shown as it comes.
// The table is the role matrix of RF-019 with the permissions added by the API (api-specification, 3.1 and 3.2).
import type { Schemas } from '../api/client';
import type { EnvironmentName } from '../api/queries';

export type Role = Schemas['Session']['roles'][number]['role'];

export type Permission =
  | 'history.view'
  | 'data.view'
  | 'run.trigger'
  | 'run.control'
  | 'schedule.manage'
  | 'calendar.manage'
  | 'flow.settings.manage'
  | 'metrics.read'
  | 'users.manage'
  | 'ide.use'
  | 'promotion.request'
  | 'promotion.approve';

const ROLE_PERMISSIONS: Record<Role, readonly Permission[]> = {
  administrator: ['history.view', 'calendar.manage', 'flow.settings.manage', 'metrics.read', 'users.manage'],
  developer: ['history.view', 'data.view', 'run.trigger', 'run.control', 'ide.use', 'promotion.request'],
  approver: ['history.view', 'data.view', 'promotion.approve'],
  operator: [
    'history.view',
    'data.view',
    'run.trigger',
    'run.control',
    'schedule.manage',
    'flow.settings.manage',
    'metrics.read',
  ],
  reader: ['history.view'],
  auditor: ['history.view'],
};

export interface Scope {
  /** Left out: any environment. */
  environment: EnvironmentName | undefined;
  /**
   * A folder of the environment: a grant on the whole environment or on that folder counts. Left out, a grant
   * anywhere in the environment counts; `'environment'` asks for a grant on the whole environment.
   */
  folderId?: string | 'environment' | undefined;
}

export function can(session: Schemas['Session'], permission: Permission, scope: Scope): boolean {
  return session.roles.some((grant) => {
    if (scope.environment !== undefined && grant.environment !== scope.environment) return false;
    if (!ROLE_PERMISSIONS[grant.role].includes(permission)) return false;
    const folder = scope.folderId;
    if (folder === undefined) return true;
    if (folder === 'environment') return grant.folderId == null;
    return grant.folderId == null || grant.folderId === folder;
  });
}

/** Calendars are read with `calendar.manage` or `schedule.manage` (api-specification 3.2). */
export function canReadCalendars(
  session: Schemas['Session'],
  environment: EnvironmentName | undefined,
): boolean {
  return (
    can(session, 'calendar.manage', { environment, folderId: 'environment' }) ||
    can(session, 'schedule.manage', { environment })
  );
}
