import { tokenHasRole } from './can-admin';

function jwt(payload: object): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  return `${b64({ alg: 'none' })}.${b64(payload)}.sig`;
}

describe('tokenHasRole', () => {
  it('reads the default roles claim as an array or a string', () => {
    expect(tokenHasRole(jwt({ roles: ['viewer', 'admin'] }), 'roles', ['admin'])).toBeTrue();
    expect(tokenHasRole(jwt({ roles: 'operator' }), 'roles', ['admin', 'operator'])).toBeTrue();
    expect(tokenHasRole(jwt({ roles: ['viewer'] }), 'roles', ['admin'])).toBeFalse();
  });

  it('reads the configured claim and nothing else', () => {
    expect(tokenHasRole(jwt({ groups: ['admin'] }), 'groups', ['admin'])).toBeTrue();
    expect(tokenHasRole(jwt({ groups: 'Admin' }), 'groups', ['admin'])).toBeTrue();
    expect(tokenHasRole(jwt({ roles: ['admin'] }), 'groups', ['admin'])).toBeFalse();
    expect(tokenHasRole(jwt({ groups: ['admin'], roles: [] }), 'roles', ['admin'])).toBeFalse();
  });

  it('is false for a token it cannot read', () => {
    expect(tokenHasRole('', 'roles', ['admin'])).toBeFalse();
    expect(tokenHasRole('a.b.c', 'roles', ['admin'])).toBeFalse();
  });
});
