import { tokenHasRole, tokenRoles } from './can-admin';

function jwt(payload: object): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  return `${b64({ alg: 'none' })}.${b64(payload)}.sig`;
}

describe('tokenHasRole', () => {
  it('reads the default roles claim as an array or a string', () => {
    expect(tokenHasRole(jwt({ roles: ['viewer', 'admin'] }), 'roles', ['admin'])).toBe(true);
    expect(tokenHasRole(jwt({ roles: 'operator' }), 'roles', ['admin', 'operator'])).toBe(true);
    expect(tokenHasRole(jwt({ roles: ['viewer'] }), 'roles', ['admin'])).toBe(false);
  });

  it('reads the configured claim and nothing else', () => {
    expect(tokenHasRole(jwt({ groups: ['admin'] }), 'groups', ['admin'])).toBe(true);
    expect(tokenHasRole(jwt({ groups: 'Admin' }), 'groups', ['admin'])).toBe(true);
    expect(tokenHasRole(jwt({ roles: ['admin'] }), 'groups', ['admin'])).toBe(false);
    expect(tokenHasRole(jwt({ groups: ['admin'], roles: [] }), 'roles', ['admin'])).toBe(false);
  });

  it('is false for a token it cannot read', () => {
    expect(tokenHasRole('', 'roles', ['admin'])).toBe(false);
    expect(tokenHasRole('a.b.c', 'roles', ['admin'])).toBe(false);
  });
});

describe('tokenRoles', () => {
  it('lists the roles of the configured claim, lower-cased, from an array or a string', () => {
    expect(tokenRoles(jwt({ roles: ['Viewer', 'admin'] }), 'roles')).toEqual(['viewer', 'admin']);
    expect(tokenRoles(jwt({ groups: 'Operator' }), 'groups')).toEqual(['operator']);
  });

  it('does not read the default claim when another is configured', () => {
    expect(tokenRoles(jwt({ roles: ['admin'] }), 'groups')).toEqual([]);
  });

  it('is null without a readable token, so the menu is shown before sign-in', () => {
    expect(tokenRoles('', 'roles')).toBeNull();
    expect(tokenRoles('a.b.c', 'roles')).toBeNull();
  });
});
