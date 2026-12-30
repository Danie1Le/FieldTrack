import { formatDate } from '@angular/common';
import { Component, DestroyRef, ElementRef, afterRenderEffect, inject, input, output, untracked } from '@angular/core';
import * as L from 'leaflet';
import { baseMap } from '../base-map';
import { BROWSER_DEMO } from '../browser-demo';
import { geofenceLayer, geofenceName } from '../geofences/geofence-layer';
import { alsoOffline, kindLetter, onMap, statusLabels } from './asset-status';
import { Geofence, LiveAsset, timeFormat } from './live';

/**
 * A marker's face: colour plus shape so Asset Status reads without colour vision (green circle Normal, red diamond
 * Alerting, hollow amber ring Offline; a red diamond with a small amber ring is both), with the Asset Type's letter
 * inside. Styles live in styles.css because Leaflet, not Angular, puts the element on the page.
 */
export function markerElement(asset: LiveAsset, selected: boolean): HTMLElement {
  const marker = document.createElement('div');
  marker.className = `mk mk-${asset.status.toLowerCase()}${alsoOffline(asset) ? ' mk-silent' : ''}${selected ? ' mk-sel' : ''}`;
  const letter = document.createElement('span');
  letter.textContent = kindLetter(asset.type);
  marker.append(letter);
  return marker;
}

/** A marker's title: the Asset's name and Asset Status, and when a silent Alerting Asset was last seen. */
function markerTitle(asset: LiveAsset): string {
  const title = `${asset.name} · ${statusLabels[asset.status]}`;
  if (!alsoOffline(asset)) {
    return title;
  }

  // The time, not how long ago: a marker is redrawn only when its Asset changes, and a silent one does not.
  const seen = asset.lastReceivedAt && `, last seen ${formatDate(asset.lastReceivedAt, timeFormat, 'en-US')}`;
  return `${title} · ${statusLabels.Offline}${seen ?? ''}`;
}

/**
 * The live map: one marker per Asset with a position, over the Geofences and their names (read-only; Admins edit them on
 * their own page). Selecting an Asset highlights and centres its marker.
 */
@Component({
  selector: 'app-fleet-map',
  template: '',
  styles: ':host { display: block; }',
})
export class FleetMap {
  readonly assets = input.required<LiveAsset[]>();
  readonly geofences = input<Geofence[]>([]);
  /** Both lists have been read: until then the first view would frame a part of what is on its way. */
  readonly loaded = input(true);
  readonly selected = input<string | null>(null);
  /** Centres on this Asset; a new object each time, so selecting the same Asset again centres it again. */
  readonly focus = input<{ id: string } | null>(null);
  readonly select = output<string>();

  private readonly host: HTMLElement = inject(ElementRef).nativeElement;
  /** By Asset id: the marker and what it was last drawn from. */
  private readonly markers = new Map<string, { marker: L.Marker; asset: LiveAsset; selected: boolean }>();
  // On narrow screens the map sits behind a tab: baseMap re-measures whenever it is shown or resized.
  private readonly map = baseMap(this.host, () => {
    this.fitOnce();
    this.arrangeNames();
  });
  private readonly areas = L.layerGroup().addTo(this.map);
  private readonly names = L.layerGroup().addTo(this.map);
  private readonly browserDemo = inject(BROWSER_DEMO);
  /** The first view was framed, or someone moved the map or selected an Asset before it could be. */
  private fitted = false;

  constructor() {
    this.map.on('movestart', () => (this.fitted = true));
    this.map.on('zoomend', () => this.arrangeNames());
    afterRenderEffect(() => this.draw(this.assets(), this.selected()));
    afterRenderEffect(() => {
      this.areas.clearLayers();
      this.names.clearLayers();
      for (const geofence of this.geofences()) {
        const shape = geofenceLayer(geofence);
        this.areas.addLayer(shape);
        this.names.addLayer(geofenceName(geofence, shape));
      }
      this.arrangeNames();
    });
    afterRenderEffect(() => this.fitOnce());
    afterRenderEffect(() => {
      const id = this.focus()?.id;
      const marker = id && untracked(() => this.markers.get(id)?.marker);
      if (marker) {
        this.map.setView(marker.getLatLng(), Math.max(this.map.getZoom(), 14));
      }
    });
  }

  private draw(assets: LiveAsset[], selected: string | null): void {
    const shown = assets.filter(onMap);
    for (const asset of shown) {
      const isSelected = asset.id === selected;
      const held = this.markers.get(asset.id);
      // A push replaces the objects of changed Assets only (LiveFleet.merge), so the same object looks the same.
      if (held?.asset === asset && held.selected === isSelected) {
        continue;
      }

      const position = L.latLng(asset.latest!.latitude, asset.latest!.longitude);
      const html = markerElement(asset, isSelected);
      const icon = L.divIcon({ className: '', iconSize: [22, 22], iconAnchor: [11, 11], html });
      // Leaflet sets title as the marker's title attribute, so the Asset's name stays text.
      const title = markerTitle(asset);
      if (held) {
        const { marker } = held;
        marker.setLatLng(position);
        // Replace the icon only when its face or title changed, so a moving marker keeps keyboard focus.
        const face = (marker.getIcon() as L.DivIcon).options.html as HTMLElement;
        if (marker.options.title !== title || face.outerHTML !== html.outerHTML) {
          marker.options.title = title;
          marker.setIcon(icon);
          // Leaflet reuses the marker's element and sets the title only on a new one.
          marker.getElement()!.title = title;
        }
        held.asset = asset;
        held.selected = isSelected;
      } else {
        const created = L.marker(position, { icon, title, keyboard: true })
          .on('click', () => this.select.emit(asset.id))
          // Leaflet makes the marker a button but presses it only to open a popup.
          .on('keydown', ({ originalEvent }) => {
            if (originalEvent.key === 'Enter' || originalEvent.key === ' ') {
              originalEvent.preventDefault();
              this.select.emit(asset.id);
            }
          });
        this.markers.set(asset.id, { marker: created.addTo(this.map), asset, selected: isSelected });
      }
    }

    const ids = new Set(shown.map((a) => a.id));
    for (const [id, { marker }] of this.markers) {
      if (!ids.has(id)) {
        marker.remove();
        this.markers.delete(id);
      }
    }
  }

  /** Hides each name that would lie on one already shown, until zooming in parts them; hovering the shape still tells it. */
  private arrangeNames(): void {
    const names = this.names.getLayers() as L.Tooltip[];
    // Leaflet centres a name by its width, which is none while the map is behind a tab.
    names.forEach((name) => name.update());
    const boxes = names.map((name) => {
      const { left, top, right, bottom } = name.getElement()!.getBoundingClientRect();
      return L.bounds([left, top], [right, bottom]);
    });
    const taken: L.Bounds[] = [];
    names.forEach((name, i) => {
      const free = !taken.some((other) => other.overlaps(boxes[i]));
      name.getElement()!.style.visibility = free ? '' : 'hidden';
      if (free) {
        taken.push(boxes[i]);
      }
    });
  }

  /**
   * Frames the Assets and the Geofences together the first time there is something to show on a visible map; then the
   * user's view stays. In the Browser demo the whole site too, as its Assets drive all over it.
   */
  private fitOnce(): void {
    if (this.fitted || !this.loaded()) {
      return;
    }

    const bounds = L.latLngBounds([
      ...this.assets().filter(onMap).map(({ latest }) => L.latLng(latest!.latitude, latest!.longitude)),
      ...this.geofences().flatMap(({ area }) => L.GeoJSON.coordsToLatLngs(area.coordinates[0]) as L.LatLng[]),
    ]).extend(L.geoJSON(this.browserDemo?.site).getBounds());
    if (!bounds.isValid() || this.host.clientWidth === 0) {
      return;
    }

    // Leaflet keeps the size it measured first (none: the map is made before the page lays it out).
    this.map.invalidateSize();
    this.map.fitBounds(bounds, { padding: [24, 24], maxZoom: 16 });
    this.fitted = true;
  }
}
