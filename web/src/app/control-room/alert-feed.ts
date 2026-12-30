import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, ElementRef, afterRenderEffect, computed, effect, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AuthService } from '../auth/auth';
import { usedByInputMethod } from '../input-method';
import { focusFirst, placesNear } from '../keep-focus';
import { Alert, cutOffNote, reasonLabels, timeFormat } from './live';
import { LiveFleet } from './live-fleet';

/** Newest first by Device time raised, ties by id: the API's order, so a pushed Alert lands where a reload would put it. */
const newestFirst = (a: Alert, b: Alert) =>
  Date.parse(b.raisedAt) - Date.parse(a.raisedAt) || (a.id < b.id ? 1 : a.id > b.id ? -1 : 0);

/** The Active Alerts, newest first: the feed's main list. */
export function activeAlerts(alerts: readonly Alert[]): Alert[] {
  return alerts.filter((a) => a.status !== 'Resolved').sort(newestFirst);
}

/** The Resolved Alerts, newest first: the History tab. */
export function resolvedAlerts(alerts: readonly Alert[]): Alert[] {
  return alerts.filter((a) => a.status === 'Resolved').sort(newestFirst);
}

/**
 * The Alert feed (Dashboard UX, #20): Active Alerts newest first with Acknowledge (Open only) and Resolve, which opens
 * an inline form with an optional note; Resolved Alerts on a History tab. Everything shown comes from LiveFleet, so it
 * updates live.
 */
@Component({
  selector: 'app-alert-feed',
  imports: [DatePipe, DecimalPipe, RouterLink],
  templateUrl: './alert-feed.html',
  styleUrl: './alert-feed.css',
})
export class AlertFeed {
  protected readonly auth = inject(AuthService);
  protected readonly fleet = inject(LiveFleet);

  protected readonly view = signal<'active' | 'history'>('active');
  protected readonly active = computed(() => activeAlerts(this.fleet.alerts()));
  protected readonly history = computed(() => resolvedAlerts(this.fleet.alerts()));
  /** Whether anything can raise an Alert. Only meaningful once live, when the rules have been read. */
  protected readonly ruleEnabled = computed(() => this.fleet.rules().some((rule) => rule.enabled));
  /** The note over the list in view when it is cut off. */
  protected readonly cutOff = computed(() =>
    this.view() === 'active'
      ? cutOffNote(this.active().length, this.fleet.activeCutOff())
      : cutOffNote(this.history().length, this.fleet.resolvedCutOff()),
  );
  /** The Alert whose Resolve form is open; one at a time. */
  protected readonly resolving = signal<string | null>(null);
  protected readonly note = signal('');
  /** Alerts with an action in flight (several can be at once). */
  protected readonly busy = signal<ReadonlySet<string>>(new Set());
  /** Why an Alert's last action failed, by Alert id. */
  protected readonly failures = signal<ReadonlyMap<string, string>>(new Map());
  protected readonly reasonLabels = reasonLabels;
  protected readonly timeFormat = timeFormat;

  private readonly assetNames = computed(() => new Map(this.fleet.assets().map((a) => [a.id, a.name])));
  private readonly ruleNames = computed(() => new Map(this.fleet.rules().map((r) => [r.id, r.name])));

  constructor() {
    const host: HTMLElement = inject(ElementRef).nativeElement;
    let held: { control: HTMLElement; places: ReturnType<typeof placesNear>; scroll: boolean } | null = null;
    let form: string | null = null;
    const redrawn = () => [this.fleet.alerts(), this.resolving()];
    // Runs before the list is redrawn: what has keyboard focus now.
    effect(() => {
      redrawn();
      const control = document.activeElement as HTMLElement;
      // Only the user opens or closes the Resolve form; the rest can be a push, which must not scroll the list.
      const scroll = this.resolving() !== form;
      form = this.resolving();
      held = host.contains(control) ? { control, places: placesNear(control), scroll } : null;
    });
    // An action or a push can move that control, which drops its focus, or take it off the page: then focus goes on to
    // the Alert's note or its Resolve button, or with the Alert gone from the list to the next one.
    afterRenderEffect(() => {
      redrawn();
      if (held) {
        const { control, places, scroll } = held;
        focusFirst([control, places[0]?.querySelector('textarea, .acts button:last-child'), ...places], control, scroll);
      }
    });
  }

  /** Archived Assets are not in the live list, so their Alerts fall back to a generic name. */
  protected assetName(alert: Alert): string {
    return this.assetNames().get(alert.assetId) ?? 'Archived Asset';
  }

  protected ruleName(alert: Alert): string {
    return this.ruleNames().get(alert.alertRuleId) ?? '';
  }

  protected async acknowledge(alert: Alert): Promise<void> {
    await this.act(alert, () => this.fleet.acknowledge(alert.id), 'It is no longer Open.');
  }

  protected openResolve(alert: Alert): void {
    this.resolving.set(alert.id);
    this.note.set('');
    this.setFailure(alert.id, null);
  }

  protected cancelResolve(alert: Alert): void {
    this.resolving.set(null);
    this.setFailure(alert.id, null);
  }

  /** Escape closes the form only while the note is empty, so one key never throws away what was typed. */
  protected escapeResolve(alert: Alert, key: Event): void {
    if (!this.note() && !usedByInputMethod(key)) {
      this.cancelResolve(alert);
    }
  }

  protected async confirmResolve(alert: Alert): Promise<void> {
    if (await this.act(alert, () => this.fleet.resolve(alert.id, this.note()), 'It is already Resolved.')) {
      // The form of another Alert may have been opened meanwhile.
      this.resolving.update((id) => (id === alert.id ? null : id));
    }
  }

  /** Runs an Alert action; on failure shows why under the Alert and answers false. */
  private async act(alert: Alert, action: () => Promise<void>, conflict: string): Promise<boolean> {
    // The buttons are only aria-disabled meanwhile: a disabled one would lose keyboard focus.
    if (this.busy().has(alert.id)) {
      return false;
    }

    this.busy.update((ids) => new Set(ids).add(alert.id));
    this.setFailure(alert.id, null);
    try {
      await action();
      return true;
    } catch (error) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      this.setFailure(alert.id, status === 409 ? conflict : 'The Alert could not be updated. Try again.');
      return false;
    } finally {
      this.busy.update((ids) => new Set([...ids].filter((id) => id !== alert.id)));
    }
  }

  private setFailure(alertId: string, text: string | null): void {
    this.failures.update((held) => {
      const next = new Map(held);
      if (text === null) {
        next.delete(alertId);
      } else {
        next.set(alertId, text);
      }
      return next;
    });
  }
}
