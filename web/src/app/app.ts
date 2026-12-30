import { Component, inject } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { BROWSER_DEMO, browserDemoLinks } from './browser-demo';

/** The dashboard shell: every page is a route, under the Browser demo's banner in that build (ADR 0008). */
@Component({
  selector: 'app-root',
  imports: [RouterOutlet],
  template: `
    @if (browserDemo) {
      <p class="demo-banner" role="note">
        <strong>Browser demo:</strong> simulated data running in your browser. The real FieldTrack ingests MQTT into
        PostgreSQL behind an ASP.NET Core API: see the <a [href]="links.video" target="_blank" rel="noopener noreferrer">video</a>,
        <a [href]="links.results" target="_blank" rel="noopener noreferrer">results</a> and
        <a [href]="links.source" target="_blank" rel="noopener noreferrer">source</a>.
      </p>
    }
    <router-outlet />
  `,
  styles: `
    /* With the banner: it takes its own row, and a page of 100% height fills the rest. A page as tall as its content keeps
       that height and the document scrolls, as without the banner: a stretched one would be squeezed into the row. */
    :host(.with-banner) { display: grid; grid-template-rows: auto minmax(0, 1fr); align-items: start; }
    :host(.with-banner) router-outlet { display: none; }
    .demo-banner { margin: 0; padding: 6px 16px; font-size: 13px; background: var(--panel-2); border-bottom: 1px solid var(--line); }
    .demo-banner a { color: var(--accent); }
  `,
  host: { '[class.with-banner]': 'browserDemo' },
})
export class App {
  protected readonly browserDemo = inject(BROWSER_DEMO) !== null;
  protected readonly links = browserDemoLinks;
}
