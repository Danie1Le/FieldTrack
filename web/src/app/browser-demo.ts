import { InjectionToken } from '@angular/core';
import type { FeatureCollection } from 'geojson';

/** What the Browser demo build (ADR 0008) changes in pages the normal build shares with it. */
export interface BrowserDemo {
  /** Shapes the map draws instead of OpenStreetMap tiles, which would be an outside network call. */
  site: FeatureCollection;
}

/**
 * Set only in the Browser demo build, which runs on simulated data in the visitor's browser: every page then says so,
 * Ask shows a notice instead of a conversation, and the map draws bundled shapes instead of tiles.
 */
export const BROWSER_DEMO = new InjectionToken<BrowserDemo | null>('BROWSER_DEMO', { providedIn: 'root', factory: () => null });

/** Where the Browser demo points for what it cannot show: the recorded videos and the measured results. */
export const browserDemoLinks = {
  video: 'https://github.com/Danie1Le/FieldTrack#readme',
  askVideo: 'https://github.com/Danie1Le/FieldTrack#ask-fieldtrack',
  results: 'https://github.com/Danie1Le/FieldTrack/blob/main/docs/RESULTS.md',
};
