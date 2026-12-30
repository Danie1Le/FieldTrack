import { Component, DestroyRef, effect, inject } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { LiveFleet } from './control-room/live-fleet';
import { PageTitle } from './page-title';

/**
 * The route around every page behind sign-in. It holds the tab's one LiveFleet, so moving between pages keeps the same
 * connection and count; opening the Control room again only reads the fleet anew. Any way out of the session ends on the
 * sign-in page, outside this route: that closes the connection and drops the data and the number, and the next user gets
 * a new LiveFleet.
 */
@Component({
  selector: 'app-signed-in-pages',
  imports: [RouterOutlet],
  providers: [LiveFleet],
  template: '<router-outlet />',
  // No box of its own: each page is laid out in app-root.
  styles: ':host { display: contents; } router-outlet { display: none; }',
})
export class SignedInPages {
  constructor() {
    const fleet = inject(LiveFleet);
    const title = inject(PageTitle);
    fleet.start();
    // Also while the connection is lost: the last number, as in the Alert feed. No number would read as no Active Alerts.
    effect(() => title.activeAlerts.set(fleet.activeCount()));
    inject(DestroyRef).onDestroy(() => title.activeAlerts.set(0));
  }
}
