import { InjectionToken } from '@angular/core';

/** What the Browser demo build (ADR 0008) changes in pages the normal build shares with it. */
export interface BrowserDemo {}

/**
 * Set only in the Browser demo build, which runs on simulated data in the visitor's browser: every page then says so,
 * and Ask shows a notice instead of a conversation.
 */
export const BROWSER_DEMO = new InjectionToken<BrowserDemo | null>('BROWSER_DEMO', { providedIn: 'root', factory: () => null });

/** Where the Browser demo points for what it cannot show: the recorded videos and the measured results. */
export const browserDemoLinks = {
  video: 'https://github.com/Danie1Le/FieldTrack#readme',
  askVideo: 'https://github.com/Danie1Le/FieldTrack#ask-fieldtrack',
  results: 'https://github.com/Danie1Le/FieldTrack/blob/main/docs/RESULTS.md',
};
