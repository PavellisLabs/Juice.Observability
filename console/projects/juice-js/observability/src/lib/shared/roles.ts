import { ChangeDetectionStrategy, Component, Injectable, inject, input } from '@angular/core';
import { OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE } from '../core/options';

/** `operator` is an operator or an admin; `admin` is an admin. */
export type ConsoleRole = 'operator' | 'admin';

/**
 * What the signed-in user may do, for the pages to show a control disabled with the reason instead of hiding it or letting it fail with 403. The
 * answers come from the host's {@link OBSERVABILITY_CAN_OPERATE} and {@link OBSERVABILITY_CAN_ADMIN} and are read on every call, never kept: a
 * token refresh can drop a role. Display only: the API decides every request.
 */
@Injectable({ providedIn: 'root' })
export class ConsoleRoles {
  private readonly canOperate = inject(OBSERVABILITY_CAN_OPERATE);
  private readonly canAdmin = inject(OBSERVABILITY_CAN_ADMIN);

  has(role: ConsoleRole): boolean {
    return role === 'admin' ? this.canAdmin() : this.canOperate() || this.canAdmin();
  }

  reason(role: ConsoleRole): string {
    return role === 'admin' ? 'Needs the admin role.' : 'Needs the operator or admin role.';
  }
}

/**
 * Why a control is disabled: the role it needs, beside it. Renders nothing when the user has the role. Give the control `[attr.aria-describedby]` set
 * to this element's id. The rule: a control the user can't use is a disabled button (a link becomes a disabled button), neither hidden nor
 * enabled-then-403.
 */
@Component({
  selector: 'jc-needs-role',
  // Eager: the answer comes from the token, which no input or signal of this component announces.
  changeDetection: ChangeDetectionStrategy.Eager,
  // The id names the reason span only: the host must not repeat it (two elements with one id make aria-describedby ambiguous).
  // The `role` input must not stay behind as an HTML role="operator" attribute: an invalid ARIA role (axe aria-roles). Pro templates use the input too.
  host: { '[attr.id]': 'null', '[attr.role]': 'null' },
  template: `@if (!roles.has(role())) { <span class="jc-needs-role" [attr.id]="id()" data-testid="needs-role">{{ roles.reason(role()) }}</span> }`,
})
export class NeedsRole {
  protected readonly roles = inject(ConsoleRoles);
  readonly role = input.required<ConsoleRole>();
  readonly id = input.required<string>();
}
