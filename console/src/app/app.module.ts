import { ChangeDetectionStrategy, Component, NgModule, inject } from '@angular/core';
import { provideHttpClient, withInterceptorsFromDi } from '@angular/common/http';
import { BrowserModule } from '@angular/platform-browser';
import { BrowserAnimationsModule } from '@angular/platform-browser/animations';
import { RouterOutlet } from '@angular/router';
import { MissingTranslationHandler, TranslatePipe, provideTranslateService } from '@ngx-translate/core';
import { OAuthModule, OAuthService } from 'angular-oauth2-oidc';
import { LayoutModule, UserProfileDialogModule } from '@juice-js/layout';
import { LocalizeModule } from '@juice-js/localize';
import { AuthModule } from '@juice-js/auth';
import { AppRoutingModule } from './app-routing.module';
import { OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, provideJuiceObservability, provideObservabilityModules } from '@juice-js/observability';
import { notificationsAdminMenus, provideNotificationsAdmin } from '@juice-js/notifications-admin';
import { CONSOLE_MODULES } from './console-modules';
import { authOptions, settings } from './core/settings';
import { ShowKeyHandler } from './core/show-key.handler';
import { signedIn } from './core/signed-in';
import { relabelAlertNotifications } from './core/menu-labels';
import { canAdmin, canOperate, notificationsRoles } from './core/can-admin';
import { inboxProviders } from './core/inbox';
import { NOTIFICATIONS_BASE_PATH, NOTIFICATIONS_PAGES } from './app-routing.module';

@Component({
  selector: 'app-root',
  template: '<router-outlet />',
  imports: [RouterOutlet],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AppComponent { }

/**
 * The Console: the juice-layout shell (toolbar, menu, theme, user profile) with sign-in through the deployment's
 * identity provider. No tenant segment in URLs: one deployment serves one tenant (requirements §2.1).
 */
@NgModule({
  imports: [
    BrowserModule,
    BrowserAnimationsModule,
    LayoutModule.forRoot(true, { brand: 'Pavellis Observability', brandLogo: 'logo.svg', defaultMenuOpen: true }),
    AuthModule.forRoot(authOptions as never),
    UserProfileDialogModule,
    OAuthModule.forRoot(),
    // No remote translations: the Console's text is English as written.
    LocalizeModule.forRoot({ localizeApi: '', cultureApi: '' }),
    TranslatePipe,
    AppRoutingModule,
  ],
  providers: [
    provideHttpClient(withInterceptorsFromDi()),
    provideJuiceObservability({ apiBase: settings.apiBase, basePath: '/', notificationsLink: NOTIFICATIONS_BASE_PATH }),
    // The menu, routes and slots of the libraries in this build (console-modules.ts), as the server's /modules lists them installed.
    provideObservabilityModules(CONSOLE_MODULES, {
      signedIn: () => inject(OAuthService).hasValidAccessToken(),
      alertNotifications: relabelAlertNotifications(notificationsAdminMenus(NOTIFICATIONS_BASE_PATH, 1, NOTIFICATIONS_PAGES)),
    }),
    // The notification pages: the host maps their API under /notifications (Juice.Notifications.Admin), on the API's origin.
    { provide: OBSERVABILITY_CAN_ADMIN, useFactory: canAdmin },
    { provide: OBSERVABILITY_CAN_OPERATE, useFactory: canOperate },
    // Embedded: this deployment's one workspace, with no tenant in the pages; Mutes links to Observability's Silences (mounted at /).
    provideNotificationsAdmin({ apiBase: `${settings.apiBase}/notifications`, basePath: NOTIFICATIONS_BASE_PATH, embedded: true, silencesUrl: '/silences', signedIn,
      // The menu hides the notifications entries from a viewer: the roles come from the same configured role claim as canAdmin; the platform's admin and operator administer.
      roles: notificationsRoles, adminRoles: ['admin', 'operator'] }),
    // The header bell, when config.json says the host has the embedded inbox.
    ...inboxProviders(settings),
    provideTranslateService({ missingTranslationHandler: { provide: MissingTranslationHandler, useClass: ShowKeyHandler } }),
  ],
  bootstrap: [AppComponent],
})
export class AppModule { }
