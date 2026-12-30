import { ApplicationRef } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { App } from './app';
import { BROWSER_DEMO } from './browser-demo';

describe('App', () => {
  const lineStart = 'The first 30 seconds bring three simulated Alerts';

  async function render(browserDemo: boolean): Promise<HTMLElement> {
    const value = browserDemo ? { site: { type: 'FeatureCollection', features: [] } } : null;
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', children: [] }]), { provide: BROWSER_DEMO, useValue: value }] });
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    return fixture.nativeElement;
  }

  it('renders the routed page', async () => {
    const page = await render(false);

    expect(page.querySelector('router-outlet')).not.toBeNull();
    expect(page.textContent!.trim()).toBe('');
    expect(page.querySelector('button')).toBeNull();
  });

  it('says on every page of the Browser demo that its data is simulated, with links to the video, the results and the source', async () => {
    const banner = (await render(true)).querySelector('[role="note"] p')!;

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

  it('says in the Browser demo what happens and what to try, until the visitor hides it, on every page', async () => {
    const page = document.body.appendChild(await render(true));
    const banner = page.querySelector<HTMLElement>('[role="note"]')!;
    const hide = banner.querySelector('button')!;
    expect(hide.parentElement!.textContent!.replace(/\s+/g, ' ').trim()).toBe(
      `${lineStart}: Acknowledge or Resolve one, or open an Asset. Hide tip`,
    );
    // Static text: a live region would announce it again.
    expect(page.querySelector('[aria-live], [role="status"], [role="alert"]')).toBeNull();

    hide.focus();
    hide.click();
    await TestBed.inject(Router).navigateByUrl('/assets/trk-001');
    await TestBed.inject(ApplicationRef).whenStable();

    expect(page.textContent).not.toContain(lineStart);
    expect(page.querySelector('button')).toBeNull();
    expect(banner.textContent).toContain('simulated data');
    // Not lost to the page's start: Tab goes on from the banner.
    expect(document.activeElement).toBe(banner);
    page.remove();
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
