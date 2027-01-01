import { Component, inject, signal } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { AuthService } from './auth/auth';
import { BROWSER_DEMO, browserDemoLinks } from './browser-demo';

/** The dashboard shell: every page is a route, under the Browser demo's banner in that build (ADR 0008). */
@Component({
  selector: 'app-root',
  imports: [RouterOutlet],
  template: `
    @if (browserDemo) {
      <div #banner class="demo-banner" role="note" tabindex="-1">
        <p>
          <strong>Browser demo:</strong> simulated data running in your browser. The real FieldTrack ingests MQTT into
          PostgreSQL behind an ASP.NET Core API: see the <a [href]="links.video" target="_blank" rel="noopener noreferrer">video</a>,
          <a [href]="links.results" target="_blank" rel="noopener noreferrer">results</a> and
          <a [href]="links.source" target="_blank" rel="noopener noreferrer">source</a>.
        </p>
        @if (tipShown()) {
          <p>
            <!-- The button leaves with the line, so the banner takes the focus first. -->
            <button type="button" (click)="banner.focus(); tipShown.set(false)">Hide tip</button>
            The first 30 seconds bring three simulated Alerts: Acknowledge or Resolve one, or open an Asset.
          </p>
        }
      </div>
    } @else {
      <!-- Always there, so a screen reader announces the text when it appears. The Browser demo's API always answers. -->
      <p class="waiting" role="status">{{ auth.waiting() ? 'The server is not answering. This page opens once it does.' : '' }}</p>
    }
    <router-outlet />
  `,
  styles: `
    /* No height while empty, so the page keeps the whole window. */
    .waiting { margin: 0; text-align: center; }
    .waiting:not(:empty) { padding: 16px; }
    /* With the banner: it takes its own row, and a page of 100% height fills the rest. A page as tall as its content keeps
       that height and the document scrolls, as without the banner: a stretched one would be squeezed into the row. */
    :host(.with-banner) { display: grid; grid-template-rows: auto minmax(0, 1fr); align-items: start; }
    :host(.with-banner) router-outlet { display: none; }
    .demo-banner { padding: 6px 16px; font-size: 13px; background: var(--panel-2); border-bottom: 1px solid var(--line); }
    .demo-banner:focus-visible { outline-offset: -2px; }
    .demo-banner p { margin: 0; }
    .demo-banner a { color: var(--accent); }
    /* On the first text line: from the second, a double click would land on the Ask button that moves up there once the
       line is gone. 24 px to click; the margin keeps it from making the line taller. */
    .demo-banner button { float: right; margin: -4px 0 -4px 8px; padding: 3px 6px; border: 1px solid var(--line); border-radius: 6px; background: var(--panel); font-size: 12px; white-space: nowrap; }
  `,
  host: { '[class.with-banner]': 'browserDemo' },
})
export class App {
  protected readonly auth = inject(AuthService);
  protected readonly browserDemo = inject(BROWSER_DEMO) !== null;
  protected readonly links = browserDemoLinks;
  /** The line on what to try, until the visitor hides it. Kept here only, so it is back after a reload. */
  protected readonly tipShown = signal(true);
}
