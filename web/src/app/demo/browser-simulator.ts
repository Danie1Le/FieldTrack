import { Alert, AssetStatus, LiveAsset, Reading, covers } from '../control-room/live';
import { ManagedRule } from '../manage/api';
import { FleetDevice, devices, northYard, rules } from './fleet';
import { RuleCondition, RuleOutcome, evaluate, sweep } from './rules';
import { injectionsAt, readingAt } from './simulated-device';

/** A message the simulated hub sends, named and shaped as the API's live hub sends it. */
export type Push = { event: 'AssetsUpdated'; payload: LiveAsset[] } | { event: 'AlertRaised' | 'AlertUpdated'; payload: Alert };

/** Who does everything in the Browser demo (GLOSSARY: Demo Operator). */
export const demoOperatorName = 'Demo Operator';
/** The API's 120 s Offline Asset Status, compressed like the Offline rule (60 s to 15 s). */
const offlineAfter = 30_000;
/** GLOSSARY From backlog: the condition cleared more than this long before the Alert was created. */
const backlogMargin = 10_000;
/** How long a Device's Readings stay in memory, like the history's 24 h look-back. */
const readingWindow = 24 * 3600 * 1000;
/**
 * Generated history, so the Asset page has charts and a replay: a day of one Reading a minute up to the hour before the
 * page loaded, then one every 5 s, close enough that a truck's route follows its road. In seconds from the page load.
 */
const history = [
  ...Array.from({ length: 23 * 60 }, (_, i) => -86_400 + i * 60),
  ...Array.from({ length: 720 }, (_, i) => -3_600 + i * 5),
];

interface DeviceState {
  device: FleetDevice;
  boot: number;
  sequence: number;
  off: boolean;
  /** Readings taken during a Coverage gap, sent when it ends. */
  backlog: Reading[];
  lastReceivedAt: number | null;
  readings: Reading[];
}

/**
 * The Browser demo's stand-in for the API, ingest and the Devices (ADR 0008): the demo fleet, its Scenario on a 3-minute
 * loop, one Reading per Device a second, evaluated by the TypeScript rules. Deterministic: the same start time gives the
 * same Readings and Alerts. Times are real, counted from `startedAt` (the page load); nothing it produces is a measurement.
 */
export class BrowserSimulator {
  // Boot 1 is the generated history before the page loaded.
  private readonly states: DeviceState[] = devices.map((device) => ({
    device,
    boot: 2,
    sequence: 0,
    off: false,
    backlog: [],
    lastReceivedAt: null,
    readings: [],
  }));
  private readonly alertList: Alert[] = [];
  /** Rule state (Breached) per rule and Asset. */
  private readonly breached = new Map<string, boolean | null>();
  private next = 0;

  constructor(readonly startedAt: number) {}

  /**
   * Runs every whole second up to `now` that has not run yet, and returns what the hub would push: one AssetsUpdated for
   * the last second run (a tab that slept pushes the final state, not one per missed second), then every Alert raised or
   * updated along the way, in order.
   */
  advanceTo(now: number): Push[] {
    const first = this.next;
    const alerts: Push[] = [];
    for (; this.startedAt + this.next * 1000 <= now; this.next++) {
      alerts.push(...this.step(this.next));
    }

    return this.next === first ? [] : [{ event: 'AssetsUpdated', payload: this.liveAssets() }, ...alerts];
  }

  /** `GET /assets/live`, judged at the time of the last step that ran. */
  liveAssets(): LiveAsset[] {
    const now = this.startedAt + Math.max(0, this.next - 1) * 1000;
    return this.states.map(({ device, lastReceivedAt, readings }) => ({
      id: device.assetId,
      name: device.assetName,
      type: device.assetType,
      assetGroupId: device.assetGroupId,
      status: this.statusOf(device.assetId, lastReceivedAt, now),
      lastReceivedAt: lastReceivedAt === null ? null : iso(lastReceivedAt),
      silent: this.isSilent(lastReceivedAt, now),
      // Readings arrive in Device time order, backlog included.
      latest: readings.at(-1) ?? null,
    }));
  }

  /** Every Alert raised so far, oldest first. */
  alerts(): Alert[] {
    return this.alertList.map((a) => this.withLatch(a));
  }

  /**
   * The Asset's Readings with Device time in [`from`, `to`), as the API's history read: the day before the page loaded,
   * generated in Boot 1 without the Scenario, then what its Device has delivered since.
   */
  readings(assetId: string, from: number, to: number): Reading[] {
    const state = this.states.find((s) => s.device.assetId === assetId);
    if (!state) {
      return [];
    }

    const generated = history.flatMap((second, i) => {
      const time = this.startedAt + second * 1000;
      return time >= from && time < to ? [readingAt(state.device, this.startedAt, second, 1, i, true)] : [];
    });
    const live = state.readings.filter((r) => Date.parse(r.deviceTime) >= from && Date.parse(r.deviceTime) < to);
    return [...generated, ...live];
  }

  /** Acknowledges an Open Alert; answers 404 or 409 as the API would. */
  acknowledge(alertId: string, now: number): Alert | 404 | 409 {
    return this.act(alertId, (a) => a.status === 'Open', () => ({
      status: 'Acknowledged',
      acknowledgedBy: demoOperatorName,
      acknowledgedAt: iso(now),
    }));
  }

  /** Resolves an Active Alert by hand; it latches when the condition still holds, so nothing new is raised until it clears. */
  resolve(alertId: string, note: string, now: number): Alert | 404 | 409 {
    return this.act(alertId, (a) => a.status !== 'Resolved', (a) => ({
      status: 'Resolved',
      resolveReason: 'Manual',
      resolvedBy: demoOperatorName,
      resolvedAt: iso(now),
      note: note.trim() === '' ? null : note,
      latched: this.breached.get(`${a.alertRuleId}/${a.assetId}`) === true,
    }));
  }

  private act(alertId: string, allowed: (alert: Alert) => boolean, change: (alert: Alert) => Partial<Alert>): Alert | 404 | 409 {
    const i = this.alertList.findIndex((a) => a.id === alertId);
    if (i < 0) {
      return 404;
    }

    const alert = this.alertList[i];
    return allowed(alert) ? this.withLatch((this.alertList[i] = { ...alert, ...change(alert) })) : 409;
  }

  /** An Active Alert shows whether its condition holds now (GLOSSARY: Latch); a Resolved one keeps what was stored. */
  private withLatch(alert: Alert): Alert {
    return alert.status === 'Resolved' ? alert : { ...alert, latched: this.breached.get(`${alert.alertRuleId}/${alert.assetId}`) === true };
  }

  private step(second: number): Push[] {
    const now = this.startedAt + second * 1000;
    const pushes: Push[] = [];
    for (const state of this.states) {
      const kinds = injectionsAt(state.device.serial, second).map((i) => i.kind);
      if (kinds.includes('powerOff')) {
        // A Power off keeps nothing; the Device starts its next Boot when it comes back.
        [state.off, state.backlog] = [true, []];
        continue;
      }

      if (state.off) {
        [state.off, state.boot, state.sequence] = [false, state.boot + 1, 0];
      }

      state.backlog.push(readingAt(state.device, this.startedAt, second, state.boot, state.sequence++));
      if (!kinds.includes('coverageGap')) {
        state.backlog.splice(0).forEach((reading) => pushes.push(...this.deliver(state, { ...reading, receivedTime: iso(now) }, now)));
      }
    }

    for (const rule of rules.filter((r) => r.kind === 'Offline')) {
      for (const { device, lastReceivedAt } of this.states.filter((s) => covers(rule, asAsset(s.device)))) {
        const silent = (now - (lastReceivedAt ?? this.startedAt)) / 1000;
        pushes.push(...this.apply(rule, device.assetId, (breached) => sweep(condition(rule), breached, silent), iso(now), now));
      }
    }

    return pushes;
  }

  private deliver(state: DeviceState, reading: Reading, now: number): Push[] {
    state.readings.push(reading);
    const oldest = now - readingWindow;
    const expired = state.readings.findIndex((r) => Date.parse(r.receivedTime) >= oldest);
    state.readings.splice(0, expired < 0 ? state.readings.length : expired);
    state.lastReceivedAt = now;
    // An Offline rule clears at platform time, as in the API; the others at the Reading's Device time.
    return rules
      .filter((rule) => covers(rule, asAsset(state.device)))
      .flatMap((rule) =>
        this.apply(
          rule,
          state.device.assetId,
          (breached) => evaluate(condition(rule), breached, reading),
          rule.kind === 'Offline' ? iso(now) : reading.deviceTime,
          now,
        ),
      );
  }

  /** Runs one rule for one Asset, keeps its Rule state, and raises or resolves its Alert. */
  private apply(rule: ManagedRule, assetId: string, run: (breached: boolean | null) => RuleOutcome, time: string, now: number): Push[] {
    const key = `${rule.id}/${assetId}`;
    const outcome = run(this.breached.get(key) ?? null);
    this.breached.set(key, outcome.breached);
    if (outcome.raised !== null) {
      const alert: Alert = {
        id: `alert-${this.alertList.length + 1}`,
        alertRuleId: rule.id,
        assetId,
        severity: rule.severity,
        message: outcome.raised,
        status: 'Open',
        raisedAt: time,
        resolvedAt: null,
        resolveReason: null,
        acknowledgedBy: null,
        acknowledgedAt: null,
        resolvedBy: null,
        note: null,
        latched: false,
        createdAt: iso(now),
        fromBacklog: false,
      };
      this.alertList.push(alert);
      return [{ event: 'AlertRaised', payload: this.withLatch(alert) }];
    }

    const active = this.alertList.findIndex((a) => a.alertRuleId === rule.id && a.assetId === assetId && a.status !== 'Resolved');
    if (!outcome.cleared || active < 0) {
      return [];
    }

    const alert = this.alertList[active];
    const fromBacklog = Date.parse(time) < Date.parse(alert.createdAt) - backlogMargin;
    this.alertList[active] = { ...alert, status: 'Resolved', resolveReason: 'Cleared', resolvedAt: time, fromBacklog };
    return [{ event: 'AlertUpdated', payload: this.alertList[active] }];
  }

  /** Asset Status (GLOSSARY): Alerting > Offline > Normal; every demo Asset has a Device. */
  private statusOf(assetId: string, lastReceivedAt: number | null, now: number): AssetStatus {
    if (this.alertList.some((a) => a.assetId === assetId && a.status !== 'Resolved')) {
      return 'Alerting';
    }

    return this.isSilent(lastReceivedAt, now) ? 'Offline' : 'Normal';
  }

  private isSilent(lastReceivedAt: number | null, now: number): boolean {
    return now - (lastReceivedAt ?? this.startedAt) >= offlineAfter;
  }
}

const asAsset = (device: FleetDevice) => ({ id: device.assetId, assetGroupId: device.assetGroupId });

function condition(rule: ManagedRule): RuleCondition {
  switch (rule.kind) {
    case 'Offline':
      return { kind: 'Offline', offlineSeconds: rule.offlineSeconds! };
    case 'GeofenceExit':
      return { kind: 'GeofenceExit', geofence: northYard };
    default:
      return { kind: 'Threshold', sensor: rule.sensor!, operator: rule.operator!, threshold: rule.threshold!, hysteresis: rule.hysteresis! };
  }
}

const iso = (time: number) => new Date(time).toISOString();
