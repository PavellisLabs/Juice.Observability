import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { PageNotfoundComponent } from '@juice-js/layout';
import { provideTranslateService } from '@ngx-translate/core';
import { routes } from './app-routing.module';

// #167: the Console's 404 is layout's page (the app's `**` route), which offers a way back to the home page.
describe('#167: the not-found page links home', () => {
  it('an unknown path shows "Go to the home page", linking to /', async () => {
    expect(routes[0].children!.find(r => r.path === '**')?.component).toBe(PageNotfoundComponent);
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', component: PageNotfoundComponent }]), provideTranslateService()] });
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl('/no-such-page');
    expect(harness.routeNativeElement!.querySelector('[data-testid="notfound-home"]')?.getAttribute('href')).toBe('/');
  });
});
