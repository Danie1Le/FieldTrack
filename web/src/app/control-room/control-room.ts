import { DecimalPipe } from '@angular/common';
import { Component, DestroyRef, ElementRef, afterRenderEffect, computed, effect, inject, signal, viewChild } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AuthService } from '../auth/auth';
import { BROWSER_DEMO } from '../browser-demo';
import { usedByInputMethod } from '../input-method';
import { focusFirst, placesNear } from '../keep-focus';
import { AlertFeed } from './alert-feed';
import { AskPanel } from './ask-panel';
import { alsoOffline, breachedSensors, groupByStatus, kindLetter, lastSeen, onMap } from './asset-status';
import { FleetMap } from './fleet-map';
import { LiveAsset, assetTypes } from './live';
import { LiveFleet } from './live-fleet';

/** Below this width the three columns become tabs (Dashboard UX, #20); matches the media query in control-room.css. */
const narrow = '(max-width: 1000px)';

/**
 * The Control room: Assets grouped by Asset Status, the live map and the Alert feed (Dashboard UX prototype, variant B),
 * with the Ask panel when Ask is on.
 */
@Component({
  selector: 'app-control-room',
  imports: [AlertFeed, AskPanel, DecimalPipe, FleetMap, RouterLink],
  templateUrl: './control-room.html',
  styleUrl: './control-room.css',
})
export class ControlRoom {
  protected readonly auth = inject(AuthService);
  protected readonly fleet = inject(LiveFleet);
  protected readonly browserDemo = inject(BROWSER_DEMO) !== null;

  protected readonly alsoOffline = alsoOffline;
  protected readonly assetTypes = assetTypes;
  protected readonly kindLetter = kindLetter;
  protected readonly tab = signal<'map' | 'assets' | 'alerts'>('map');
  protected readonly selected = signal<string | null>(null);
  /** Set on every selection, even of the selected Asset, so the map centres again after a pan. */
  protected readonly focus = signal<{ id: string } | null>(null);
  /** Ticks so "last seen" stays current between pushes. */
  private readonly now = signal(Date.now());

  protected readonly groups = computed(() => groupByStatus(this.fleet.assets()));
  /** The Asset name typed over the list, as typed. It narrows only the list: the counts and the map keep the whole fleet. */
  protected readonly search = signal('');
  protected readonly searched = computed(() => this.search().trim());
  /** The groups with only the Assets that match; a group without one stays, so the list shows what the search hides. */
  protected readonly listed = computed(() => {
    // Upper case, not lower: only that makes "Σ" and "ς", or "SS" and "ß", the same letters.
    const name = this.searched().toUpperCase();
    return this.groups().map((group) => ({
      ...group,
      matches: name ? group.assets.filter((a) => a.name.toUpperCase().includes(name)) : group.assets,
    }));
  });
  protected readonly matchCount = computed(() => this.listed().reduce((sum, group) => sum + group.matches.length, 0));
  private readonly list = viewChild.required<ElementRef<HTMLElement>>('list');
  private readonly groupNames = computed(() => new Map(this.fleet.groups().map((g) => [g.id, g.name])));

  constructor() {
    this.fleet.refresh();
    const clock = setInterval(() => this.now.set(Date.now()), 5_000);
    inject(DestroyRef).onDestroy(() => clearInterval(clock));
    // Another search is another list: show it from its first match.
    afterRenderEffect(() => {
      this.searched();
      this.list().nativeElement.scrollTop = 0;
    });
    // An Asset that changes status gets a new row in another group, which drops the focus of its row or the link in it.
    // As in the Alert feed: what has focus before the list is redrawn, and after it the same on the new row.
    let held: { control: Element; id: string; places: ReturnType<typeof placesNear> } | null = null;
    effect(() => {
      this.listed();
      const control = document.activeElement;
      const row = control?.closest<HTMLElement>('tr.asset');
      held = control && row ? { control, id: row.dataset['asset']!, places: placesNear(control) } : null;
    });
    afterRenderEffect(() => {
      this.listed();
      if (held) {
        const { control, id, places } = held;
        const row = this.list().nativeElement.querySelector(`[data-asset="${CSS.escape(id)}"]`);
        focusFirst([control.matches('a') ? row?.querySelector('a') : row, ...places], control);
      }
    });
  }

  protected groupName(asset: LiveAsset): string {
    return asset.assetGroupId ? (this.groupNames().get(asset.assetGroupId) ?? '') : '';
  }

  protected lastSeen(asset: LiveAsset): string {
    return lastSeen(asset.lastReceivedAt, this.now());
  }

  protected breached(asset: LiveAsset) {
    return breachedSensors(asset, this.fleet.rules());
  }

  protected escapeSearch(key: Event): void {
    if (!usedByInputMethod(key)) {
      this.search.set('');
    }
  }

  protected select(id: string): void {
    this.selected.set(id);
    this.focus.set({ id });
  }

  protected selectRow(asset: LiveAsset): void {
    this.select(asset.id);
    // On a phone the map is behind its tab; show it so the selection is visible.
    if (onMap(asset) && matchMedia(narrow).matches) {
      this.tab.set('map');
    }
  }
}
