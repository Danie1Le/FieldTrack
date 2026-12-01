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

  it('says on every page of the Browser demo that its data is simulated, with links to the video and the measured results', async () => {
    const banner = (await render(true)).querySelector('[role="note"]')!;

    expect(banner.textContent!.replace(/\s+/g, ' ').trim()).toBe(
      'Browser demo: simulated data running in your browser. The real FieldTrack ingests MQTT into PostgreSQL behind an ' +
        'ASP.NET Core API: see the video and the measured results.',
    );
    const links = [...banner.querySelectorAll('a')].map((a) => [a.textContent, a.getAttribute('href')]);
    expect(links).toEqual([
      ['the video', 'https://github.com/Danie1Le/FieldTrack#readme'],
      ['the measured results', 'https://github.com/Danie1Le/FieldTrack/blob/main/docs/RESULTS.md'],
    ]);
  });
});
