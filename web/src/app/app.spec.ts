import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { App } from './app';
import { BROWSER_DEMO } from './browser-demo';

describe('App', () => {
  async function render(browserDemo: boolean): Promise<HTMLElement> {
    const value = browserDemo ? { site: { type: 'FeatureCollection', features: [] } } : null;
    TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: BROWSER_DEMO, useValue: value }] });
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    return fixture.nativeElement;
  }

  it('renders the routed page', async () => {
    const page = await render(false);

    expect(page.querySelector('router-outlet')).not.toBeNull();
    expect(page.textContent).not.toContain('Browser demo');
  });

  it('says on every page of the Browser demo that its data is simulated, with links to the video, the results and the source', async () => {
    const banner = (await render(true)).querySelector('[role="note"]')!;

    expect(banner.textContent!.replace(/\s+/g, ' ').trim()).toBe(
      'Browser demo: simulated data running in your browser. The real FieldTrack ingests MQTT into PostgreSQL behind an ' +
        'ASP.NET Core API: see the video, results and source.',
    );
    const links = [...banner.querySelectorAll('a')].map((a) => [a.textContent, a.getAttribute('href')]);
    expect(links).toEqual([
      // Relative to the demo's own site, so a fork plays its own copy.
      ['video', 'media/fieldtrack-film.mp4'],
      ['results', 'https://github.com/Danie1Le/FieldTrack/blob/main/docs/RESULTS.md'],
      ['source', 'https://github.com/Danie1Le/FieldTrack'],
    ]);
    expect([...banner.querySelectorAll('a')].map((a) => [a.target, a.rel])).toEqual([
      ['_blank', 'noopener noreferrer'],
      ['_blank', 'noopener noreferrer'],
      ['_blank', 'noopener noreferrer'],
    ]);
  });

  it('lays the shell out as banner plus page only in the Browser demo, so the normal build keeps its plain block shell', async () => {
    const normal = await render(false);
    expect(normal.classList.contains('with-banner')).toBe(false);
    // What main gives the host: an app-root with no component styles, under whatever global rules the page has.
    const plain = document.body.appendChild(document.createElement(normal.localName));
    expect(getComputedStyle(normal).display).toBe(getComputedStyle(plain).display);
    plain.remove();
    TestBed.resetTestingModule();

    const demo = await render(true);
    expect(demo.classList.contains('with-banner')).toBe(true);
    expect(getComputedStyle(demo).display).toBe('grid');
  });
});
