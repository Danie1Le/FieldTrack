import { Injectable, effect, inject, signal } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { RouterStateSnapshot, TitleStrategy } from '@angular/router';

/**
 * The tab title: the page's own title from its route, after the number of Active Alerts while there are any, written as
 * the Alert feed writes it: "(3) Control room · FieldTrack".
 */
@Injectable({ providedIn: 'root' })
export class PageTitle extends TitleStrategy {
  private readonly title = inject(Title);
  private readonly page = signal(this.title.getTitle());

  /** Active Alerts to show; 0 shows no number. */
  readonly activeAlerts = signal(0);

  constructor() {
    super();
    // An effect, so Alerts raised together, or with a page change, are one write.
    effect(() => {
      const count = this.activeAlerts();
      this.title.setTitle(count > 0 ? `(${count.toLocaleString('en-US')}) ${this.page()}` : this.page());
    });
  }

  override updateTitle(snapshot: RouterStateSnapshot): void {
    this.page.update((page) => this.buildTitle(snapshot) ?? page);
  }
}
