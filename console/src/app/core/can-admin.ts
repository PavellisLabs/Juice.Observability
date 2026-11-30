import { inject } from '@angular/core';
import { OAuthService } from 'angular-oauth2-oidc';
import { settings } from './settings';

/**
 * Whether the access token's role claim (`auth.roleClaim` in `config.json`, default `roles`: the API's `Auth:RoleClaim`) holds one of the
 * roles, a string or an array, compared case-insensitively. Only hides controls: the API decides every request.
 */
export function tokenHasRole(token: string, roleClaim: string, wanted: readonly string[]): boolean {
  try {
    const payload = token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
    const roles = (JSON.parse(atob(payload.padEnd(Math.ceil(payload.length / 4) * 4, '='))) as Record<string, unknown>)[roleClaim];
    return (Array.isArray(roles) ? roles : [roles]).some(r => wanted.includes(String(r).toLowerCase()));
  } catch {
    return false;
  }
}

function hasRole(oauth: OAuthService, wanted: readonly string[]): boolean {
  return tokenHasRole(oauth.getAccessToken(), settings.auth.roleClaim || 'roles', wanted);
}

/** Whether the signed-in user's access token carries the `admin` role. */
export function canAdmin(): () => boolean {
  const oauth = inject(OAuthService);
  return () => hasRole(oauth, ['admin']);
}

/** Whether the token carries the `admin` or the `operator` role: who may run a rule preview. */
export function canOperate(): () => boolean {
  const oauth = inject(OAuthService);
  return () => hasRole(oauth, ['admin', 'operator']);
}
