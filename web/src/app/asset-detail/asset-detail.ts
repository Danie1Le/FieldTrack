import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Component, DestroyRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import {
  Alert,
  AlertRule,
  AssetType,
  Reading,
  Sensor,
  cutOffNote,
  readAlerts,
  reasonLabels,
  sensorNames,
  sensorUnits,
  sensorValue,
  timeFormat,
} from '../control-room/live';
import { LiveFleet } from '../control-room/live-fleet';
import { problemsOf } from '../problems';
import { maxDrawn, positionAt, ruleLines } from './replay';
import { ReplayMap } from './replay-map';
import { SensorChart } from './sensor-chart';

/** An Asset as `GET /assets/{id}` returns it (Archived ones too). */
interface Asset {
  id: string;
  name: string;
  type: AssetType;
  assetGroupId: string | null;
  archived: boolean;
}

const minute = 60_000;
/** How often a playing replay moves on, in real milliseconds. */
const tick = 100;
/** The sensors the page charts, in the order it draws them. */
const charted: Sensor[] = ['EngineTempC', 'FuelPct', 'VibrationMmS', 'BatteryV'];

/** A time as a `datetime-local` input shows it: local time to the minute. */
function localInput(time: number): string {
  const local = new Date(time - new Date(time).getTimezoneOffset() * minute);
  return local.toISOString().slice(0, 16);
}

/** The time a date field stands for: exactly the one `shown` while the field still shows it, else the typed minute. */
function exact(typed: string, shown: number): number {
  return typed === localInput(shown) ? shown : new Date(typed).getTime();
}

/** Why the API refused a request, for people, such as a range over 31 days (#26). */
function refusal(error: unknown, fallback = 'The history could not be read. Try again.'): string {
  return error instanceof HttpErrorResponse && error.status === 404 ? 'No Asset has this id.' : problemsOf(error, fallback).join(' ');
}

/**
 * One Asset's page (Dashboard UX, #20): a route replay over a chosen range of Device time (it opens on the last hour) with
 * play, pause, scrub and speed, a chart for each sensor with values whose cursor follows the replay, and the Asset's Alerts.
 */
@Component({
  selector: 'app-asset-detail',
  imports: [DatePipe, DecimalPipe, ReplayMap, RouterLink, SensorChart],
  templateUrl: './asset-detail.html',
  styleUrl: './asset-detail.css',
})
export class AssetDetail {
  /** The Asset's id, from the route. */
  readonly id = input.required<string>();

  private readonly http = inject(HttpClient);
  private readonly fleet = inject(LiveFleet);
  private player?: ReturnType<typeof setInterval>;
  /** Count reads, so only the latest one's answer is shown. */
  private reads = 0;
  private assetReads = 0;
  private alertReads = 0;

  protected readonly asset = signal<Asset | null>(null);
  /** Whether the API has no Asset with this id; null until it answers. */
  protected readonly missing = signal<boolean | null>(null);
  protected readonly rules = signal<AlertRule[]>([]);
  protected readonly alerts = signal<Alert[]>([]);
  /** Why the last read of the Alerts failed: the list is old then, or was never read. */
  protected readonly alertsProblem = signal<string | null>(null);
  /**
   * This Asset's Alerts as the live push has them: it changes with one of them, and not with another Asset's. A change to
   * an Alert beyond the limit of the live list is not pushed, so the page shows it only with its next read.
   */
  private readonly pushedAlerts = computed(() =>
    this.fleet.alerts().filter((a) => a.assetId === this.id()).map((a) => `${a.id} ${a.status}`).sort().join(),
  );
  /** The note over the Alerts when the API cut the list off. */
  protected readonly cutOff = signal<string | null>(null);
  protected readonly readings = signal<Reading[]>([]);
  protected readonly loading = signal(true);
  /** The last read of the range failed, so the page cannot say what the range holds. */
  protected readonly failed = signal(false);
  protected readonly problem = signal<string | null>(null);
  /** An export is being issued: the button is off so one click makes one download. */
  protected readonly exporting = signal(false);
  /** The range button in use: the range is the last this many minutes, up to its press. None once a date is edited. */
  protected readonly lastMinutes = signal<number | null>(60);
  protected readonly from = signal(Date.now() - 60 * minute);
  protected readonly to = signal(Date.now());

  /** Replay time: a Device time inside the range's Readings. */
  protected readonly time = signal(0);
  protected readonly playing = signal(false);
  /** Seconds of Device time per real second. */
  protected readonly speed = signal(300);
  protected readonly speeds = [60, 300, 1200, 3600];

  protected readonly start = computed(() => Date.parse(this.readings()[0]?.deviceTime ?? '') || 0);
  protected readonly end = computed(() => Date.parse(this.readings().at(-1)?.deviceTime ?? '') || 0);
  /** Where the slider starts: up to a second early, as its steps of a second count from here and must end on the last Reading. */
  protected readonly sliderStart = computed(() => this.end() - Math.ceil((this.end() - this.start()) / 1000) * 1000);
  protected readonly position = computed(() => positionAt(this.readings(), this.time()));
  protected readonly current = computed(() => this.readings()[this.position()] ?? null);
  /** The charted sensors that have a value in the range, each with its Threshold rules' lines. */
  protected readonly charts = computed(() => {
    const asset = this.asset();
    return charted
      .filter((sensor) => this.readings().some((reading) => sensorValue[sensor](reading) !== null))
      .map((sensor) => ({ sensor, lines: asset ? ruleLines(this.rules(), asset, sensor) : [] }));
  });
  protected readonly sensorNames = sensorNames;
  protected readonly sensorUnits = sensorUnits;
  protected readonly reasonLabels = reasonLabels;
  protected readonly timeFormat = timeFormat;
  protected readonly localInput = localInput;

  constructor() {
    inject(DestroyRef).onDestroy(() => this.pause());
    // Again for another id: the router reuses this page when only the id changes.
    effect(() => {
      const id = this.id();
      untracked(() => {
        void this.loadAsset(id);
        void this.loadHistory();
      });
    });
    // And again when one is raised or changes. Only the Alerts: the replay and its range stay as they are.
    effect(() => {
      const id = this.id();
      this.pushedAlerts();
      untracked(() => void this.loadAlerts(id));
    });
  }

  /** Reads the history of the last `minutes` up to now, and shows that range in the form's date fields. */
  protected showLast(minutes: number, from: HTMLInputElement, to: HTMLInputElement): void {
    const now = Date.now();
    this.lastMinutes.set(minutes);
    this.from.set(now - minutes * minute);
    this.to.set(now);
    // The template's bindings miss an edited field when the range is the same to the minute.
    from.value = localInput(this.from());
    to.value = localInput(this.to());
    void this.loadHistory();
  }

  /** Reads the history of the range in the form. */
  protected show(from: string, to: string): void {
    this.from.set(exact(from, this.from()));
    this.to.set(exact(to, this.to()));
    void this.loadHistory();
  }

  /**
   * Exports the range in the form as CSV (#42). The API issues a single-use URL, and the browser downloads it with its
   * own download UI, so a month of Readings streams to disk instead of into the page.
   */
  protected async export(from: string, to: string): Promise<void> {
    if (this.exporting()) return;
    // The button is type=button, so the form's `required` does not stop an empty bound.
    if (Number.isNaN(Date.parse(from)) || Number.isNaN(Date.parse(to))) {
      this.problem.set('Pick a start and end time.');
      return;
    }

    this.problem.set(null);
    this.exporting.set(true);
    const range = {
      from: new Date(exact(from, this.from())).toISOString(),
      to: new Date(exact(to, this.to())).toISOString(),
    };
    try {
      const { url } = await firstValueFrom(
        this.http.post<{ url: string }>(`/api/assets/${encodeURIComponent(this.id())}/exports`, range),
      );
      const link = document.createElement('a');
      // An API path; the Browser demo (ADR 0008) answers with a complete blob: URL of a CSV built in the page.
      link.href = url.startsWith('/') ? `/api${url}` : url;
      // A refused download then fails in the download UI instead of replacing the page.
      link.download = '';
      link.click();
    } catch (error) {
      this.problem.set(refusal(error, 'The export could not be started. Try again.'));
    } finally {
      this.exporting.set(false);
    }
  }

  protected toggle(): void {
    if (this.playing()) {
      this.pause();
      return;
    }

    if (this.time() >= this.end()) {
      this.time.set(this.start());
    }

    this.playing.set(true);
    this.player = setInterval(() => {
      const next = Math.min(this.end(), this.time() + (this.speed() * tick));
      this.time.set(next);
      if (next >= this.end()) {
        this.pause();
      }
    }, tick);
  }

  protected scrub(time: number): void {
    // The slider starts up to a second before the first Reading.
    this.time.set(Math.max(this.start(), time));
  }

  private pause(): void {
    clearInterval(this.player);
    this.playing.set(false);
  }

  private async loadAsset(id: string): Promise<void> {
    const read = ++this.assetReads;
    this.asset.set(null);
    this.missing.set(null);
    this.rules.set([]);
    this.alerts.set([]);
    this.alertsProblem.set(null);
    this.cutOff.set(null);
    try {
      const [asset, rules] = await Promise.all([
        firstValueFrom(this.http.get<Asset>(`/api/assets/${encodeURIComponent(id)}`)),
        firstValueFrom(this.http.get<AlertRule[]>('/api/alert-rules')),
      ]);
      if (read === this.assetReads) {
        this.asset.set(asset);
        this.missing.set(false);
        this.rules.set(rules);
      }
    } catch (error) {
      if (read === this.assetReads) {
        this.missing.set(error instanceof HttpErrorResponse && error.status === 404);
        this.problem.set(refusal(error));
      }
    }
  }

  /** Reads the Asset's Alerts; the ones shown stay until the answer. */
  private async loadAlerts(id: string): Promise<void> {
    const read = ++this.alertReads;
    try {
      const { alerts, cutOff } = await readAlerts(this.http, { assetId: id });
      if (read === this.alertReads) {
        this.alerts.set(alerts);
        this.cutOff.set(cutOffNote(alerts.length, cutOff));
        this.alertsProblem.set(null);
      }
    } catch (error) {
      if (read === this.alertReads) {
        this.alertsProblem.set(refusal(error, 'The Alerts could not be read. Reload the page.'));
      }
    }
  }

  /**
   * Reads the range's Readings by Device time (the Asset history endpoint, #26), thinned server-side to what the map
   * draws (#126), and shows the latest one.
   */
  private async loadHistory(): Promise<void> {
    const read = ++this.reads;
    this.pause();
    this.loading.set(true);
    this.failed.set(false);
    this.problem.set(null);
    const params = { from: new Date(this.from()).toISOString(), to: new Date(this.to()).toISOString(), thinTo: maxDrawn };
    try {
      const readings = await firstValueFrom(
        this.http.get<Reading[]>(`/api/assets/${encodeURIComponent(this.id())}/readings`, { params }),
      );
      if (read === this.reads) {
        this.readings.set(readings);
        this.time.set(this.end());
      }
    } catch (error) {
      if (read === this.reads) {
        this.readings.set([]);
        this.failed.set(true);
        this.problem.set(refusal(error));
      }
    } finally {
      if (read === this.reads) {
        this.loading.set(false);
      }
    }
  }
}
