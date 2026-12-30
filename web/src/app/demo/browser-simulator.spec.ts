import { Alert, LiveAsset } from '../control-room/live';
import { BrowserSimulator, Push } from './browser-simulator';

const start = Date.parse('2026-12-01T12:00:00Z');
const at = (seconds: number) => start + seconds * 1000;

/** Runs a fresh simulator second by second up to `seconds`, collecting every push. */
function run(seconds: number, simulator = new BrowserSimulator(start)): { simulator: BrowserSimulator; pushes: Push[] } {
  const pushes: Push[] = [];
  for (let s = 0; s <= seconds; s++) {
    pushes.push(...simulator.advanceTo(at(s)));
  }

  return { simulator, pushes };
}

const raised = (pushes: Push[]) => pushes.filter((p) => p.event === 'AlertRaised').map((p) => p.payload as Alert);
const asset = (simulator: BrowserSimulator, name: string) => simulator.liveAssets().find((a) => a.name === name) as LiveAsset;
const raisedFor = (simulator: BrowserSimulator, assetName: string) =>
  simulator.alerts().filter((a) => a.assetId === asset(simulator, assetName).id);
const secondsAfterStart = (iso: string) => (Date.parse(iso) - start) / 1000;

describe('BrowserSimulator', () => {
  it('runs the demo fleet: 5 Assets, in the Haul fleet and Power site Asset Groups', () => {
    const { simulator } = run(0);

    expect(simulator.liveAssets().map((a) => [a.name, a.type, a.assetGroupId])).toEqual([
      ['Haul truck 1', 'Truck', 'haul-fleet'],
      ['Haul truck 2', 'Truck', 'haul-fleet'],
      ['Excavator 1', 'Excavator', null],
      ['Generator 1', 'Generator', 'power-site'],
      ['Substation sensor 1', 'Sensor', 'power-site'],
    ]);
    expect(simulator.liveAssets().every((a) => a.status === 'Normal' && a.latest?.boot === 2)).toBe(true);
  });

  it('is deterministic: the same start gives the same pushes', () => {
    expect(run(90).pushes).toEqual(run(90).pushes);
  });

  it('raises a Critical Overheat Alert for Haul truck 1 about 5 s in', () => {
    const { simulator, pushes } = run(10);

    const [overheat] = raised(pushes);
    expect(overheat.severity).toBe('Critical');
    expect(overheat.assetId).toBe(asset(simulator, 'Haul truck 1').id);
    expect(overheat.message).toMatch(/^Engine temp 1\d\d(\.\d+)? °C, above 105 \(clears below 100\)$/);
    expect(secondsAfterStart(overheat.raisedAt)).toBeGreaterThanOrEqual(4);
    expect(secondsAfterStart(overheat.raisedAt)).toBeLessThanOrEqual(7);
    expect(asset(simulator, 'Haul truck 1').status).toBe('Alerting');
  });

  it('raises a Geofence exit for Haul truck 2 about 12 s in', () => {
    const { simulator } = run(15);

    const [exit] = raisedFor(simulator, 'Haul truck 2');
    expect(exit.message).toBe('Left Geofence North yard');
    expect(secondsAfterStart(exit.raisedAt)).toBeGreaterThanOrEqual(10);
    expect(secondsAfterStart(exit.raisedAt)).toBeLessThanOrEqual(14);
  });

  it('raises Generator 1 Offline after 15 s of silence, about 20 s in', () => {
    const { simulator } = run(25);

    const [offline] = raisedFor(simulator, 'Generator 1');
    expect(offline.message).toBe('No Reading received for 15 s');
    expect(secondsAfterStart(offline.raisedAt)).toBe(19);
    expect(offline.status).toBe('Open');
  });

  it('shows all three in the first 30 s and nothing else, each at its second', () => {
    const { simulator, pushes } = run(30);

    expect(raised(pushes).map((a) => [secondsAfterStart(a.raisedAt), a.message.split(' ')[0]])).toEqual([
      [6, 'Engine'],
      [13, 'Left'],
      [19, 'No'],
    ]);
    // All three are still Active, for a visitor who reads the banner first.
    expect(simulator.alerts().map((a) => a.resolvedAt)).toEqual([null, null, null]);
  });

  it('keeps the Overheat Alert of Haul truck 1 Active for 75 s, over well before the next round', () => {
    const [overheat] = raisedFor(run(179).simulator, 'Haul truck 1');

    expect(overheat).toMatchObject({ status: 'Resolved', resolveReason: 'Cleared' });
    expect([overheat.raisedAt, overheat.resolvedAt!].map(secondsAfterStart)).toEqual([6, 81]);
  });

  it('raises 18 Alerts in 15 minutes, never more than 3 Active at once', () => {
    const simulator = new BrowserSimulator(start);
    const active = Array.from({ length: 900 }, (_, s) => {
      simulator.advanceTo(at(s));
      return simulator.alerts().filter((a) => a.status !== 'Resolved').length;
    });

    expect(simulator.alerts()).toHaveLength(18);
    expect(Math.max(...active)).toBe(3);
  });

  it('resolves Alerts as their conditions clear, and the Coverage gap backlog raises and clears an Overheat From backlog', () => {
    const { simulator } = run(90);

    const [offline, overheat] = raisedFor(simulator, 'Generator 1');
    expect(offline).toMatchObject({ status: 'Resolved', resolveReason: 'Cleared', fromBacklog: false });
    expect(secondsAfterStart(offline.resolvedAt!)).toBe(65);
    expect(overheat).toMatchObject({ status: 'Resolved', resolveReason: 'Cleared', fromBacklog: true, severity: 'Critical' });
    // Raised and cleared at Device times inside the gap, received when it ended.
    expect(secondsAfterStart(overheat.raisedAt)).toBeLessThan(50);
    expect(raisedFor(simulator, 'Haul truck 1')[0]).toMatchObject({ status: 'Resolved', resolveReason: 'Cleared' });
  });

  it('shows the Power off as the Offline Asset Status, then starts a new Boot', () => {
    const during = run(100).simulator;
    expect(asset(during, 'Excavator 1').status).toBe('Offline');
    expect(asset(during, 'Excavator 1').latest?.boot).toBe(2);
    expect(asset(during, 'Excavator 1').lastReceivedAt).toBe(new Date(at(39)).toISOString());

    const after = run(140).simulator;
    expect(asset(after, 'Excavator 1').status).toBe('Normal');
    expect(asset(after, 'Excavator 1').latest).toMatchObject({ boot: 3, sequenceNumber: 0 });
  });

  it('loops the Scenario every 3 minutes', () => {
    const { simulator } = run(200);

    const truck1 = raisedFor(simulator, 'Haul truck 1');
    expect(truck1).toHaveLength(2);
    // Noise differs from loop to loop, so the crossing may move by a Reading.
    expect(Math.abs(secondsAfterStart(truck1[1].raisedAt) - secondsAfterStart(truck1[0].raisedAt) - 180)).toBeLessThanOrEqual(1);
  });

  it('clears the Geofence exit when Haul truck 2 drives back into North yard, and raises it again a lap after the first', () => {
    const [first, second] = raisedFor(run(340).simulator, 'Haul truck 2');

    expect(first).toMatchObject({ status: 'Resolved', resolveReason: 'Cleared' });
    expect(secondsAfterStart(first.resolvedAt!)).toBe(294);
    // Its 2,498 m road takes 321 s at 28 km/h.
    expect(secondsAfterStart(second.raisedAt) - secondsAfterStart(first.raisedAt)).toBe(321);
  });

  it('catches up on every second it missed, as if it had run them', () => {
    const caughtUp = new BrowserSimulator(start);
    caughtUp.advanceTo(at(70));

    expect(caughtUp.alerts()).toEqual(run(70).simulator.alerts());
    expect(caughtUp.advanceTo(at(70))).toEqual([]);
  });

  it('pushes every Asset each second, and each Alert as it is raised or updated', () => {
    const simulator = new BrowserSimulator(start);
    simulator.advanceTo(at(5));
    const pushes = simulator.advanceTo(at(6));

    expect(pushes[0]).toMatchObject({ event: 'AssetsUpdated' });
    // Generator 1 has been in its Coverage gap since 5 s.
    const [now, gap] = [new Date(at(6)).toISOString(), new Date(at(4)).toISOString()];
    expect((pushes[0].payload as LiveAsset[]).map((a) => a.latest?.deviceTime)).toEqual([now, now, now, gap, now]);
    const { pushes: later } = run(70);
    const backlogOverheat = raised(later).find((a) => a.message.startsWith('Engine') && a.assetId === 'gen-001');
    expect(later.filter((p) => p.event === 'AlertUpdated' && (p.payload as Alert).id === backlogOverheat!.id)).toHaveLength(1);
  });

  it('has 24 h of generated history before the page loaded, calm and in Boot 1: one Reading a minute, in the last hour one every 5 s, then the live Readings', () => {
    const { simulator } = run(3);
    const iso = (time: number) => new Date(time).toISOString();
    const day = 86_400_000;

    const all = simulator.readings('trk-001', start - day, start + 4_000);
    // 23 h of minutes, an hour of 5 s steps.
    expect(all).toHaveLength(1380 + 720 + 4);
    expect(all[0]).toMatchObject({ boot: 1, sequenceNumber: 0, deviceTime: iso(start - day) });
    expect(all[1379]).toMatchObject({ boot: 1, sequenceNumber: 1379, deviceTime: iso(start - 3_660_000) });
    expect(all[1380]).toMatchObject({ boot: 1, sequenceNumber: 1380, deviceTime: iso(start - 3_600_000) });
    expect(all[2099]).toMatchObject({ boot: 1, sequenceNumber: 2099, deviceTime: iso(start - 5_000) });
    expect(all[2100]).toMatchObject({ boot: 2, sequenceNumber: 0, deviceTime: iso(start) });
    expect(Math.max(...all.slice(0, 2100).map((r) => r.engineTempC!))).toBeLessThan(95);
    // Device time in [from, to), as the API reads history.
    expect(simulator.readings('trk-001', start - 7_260_000, start - 7_200_000).map((r) => r.deviceTime)).toEqual([iso(start - 7_260_000)]);
    expect(simulator.readings('trk-001', start - 10_000, start - 5_000).map((r) => r.deviceTime)).toEqual([iso(start - 10_000)]);
    expect(simulator.readings('trk-001', start - 2 * day, start - day)).toEqual([]);
    expect(simulator.readings('trk-001', start + 1_000, start + 3_000).map((r) => r.sequenceNumber)).toEqual([1, 2]);
    expect(simulator.readings('no-such-asset', start - day, start)).toEqual([]);
  });

  it('judges Asset Status at the time of its own step, so a GET right after a push agrees with it', () => {
    const simulator = new BrowserSimulator(start);
    for (let s = 0; s <= 68; s++) {
      simulator.advanceTo(at(s));
    }

    // Excavator 1 last reported at 39 s: silent for exactly 30 s at 69 s, which is Offline.
    const [push] = simulator.advanceTo(at(69));

    expect((push.payload as LiveAsset[]).map((a) => a.status)).toEqual(simulator.liveAssets().map((a) => a.status));
    expect(asset(simulator, 'Excavator 1')).toMatchObject({ status: 'Offline', silent: true });
  });

  it('says an Alerting Asset is silent after the same 30 s that make one Offline, until its Device reports again', () => {
    const simulator = new BrowserSimulator(start);
    const generator = (s: number) => {
      simulator.advanceTo(at(s));
      return asset(simulator, 'Generator 1');
    };

    // Generator 1 last reported at 4 s, and its Offline Alert is Active from 19 s.
    expect(generator(33)).toMatchObject({ status: 'Alerting', silent: false });
    expect(generator(34)).toMatchObject({ status: 'Alerting', silent: true });
    expect(generator(64)).toMatchObject({ status: 'Alerting', silent: true });
    expect(generator(65).silent).toBe(false);
  });

  it('keeps a Reading window of 24 h', () => {
    const day = 24 * 3600;
    const simulator = new BrowserSimulator(start);
    simulator.advanceTo(at(day + 100));

    for (const { id } of simulator.liveAssets()) {
      // The live Readings only: the generated history before the page load is not held in memory.
      const readings = simulator.readings(id, start, Infinity);
      expect(readings.length).toBeGreaterThan(0);
      // A Device in a Power off has not trimmed since its last Reading, so it may hold up to a minute more.
      expect(readings.every((r) => Date.parse(r.receivedTime) >= at(39))).toBe(true);
      expect(readings.length).toBeLessThanOrEqual(day + 1);
    }
  }, 30_000);

  it('pushes one AssetsUpdated when it catches up on missed seconds, and still every Alert in order', () => {
    const stepwise = run(70).pushes.filter((p) => p.event !== 'AssetsUpdated');
    const caughtUp = new BrowserSimulator(start).advanceTo(at(70));

    expect(caughtUp.filter((p) => p.event === 'AssetsUpdated')).toHaveLength(1);
    expect(caughtUp.filter((p) => p.event !== 'AssetsUpdated')).toEqual(stepwise);
    expect(caughtUp[0]).toMatchObject({ event: 'AssetsUpdated' });
  });

  describe('Alert actions, in memory as the Demo Operator', () => {
    it('Acknowledges an Open Alert once', () => {
      const { simulator } = run(8);
      const [overheat] = simulator.alerts();

      const acknowledged = simulator.acknowledge(overheat.id, at(8.5));

      expect(acknowledged).toMatchObject({
        status: 'Acknowledged',
        acknowledgedBy: 'Demo Operator',
        acknowledgedAt: new Date(at(8.5)).toISOString(),
      });
      expect(simulator.alerts()[0].status).toBe('Acknowledged');
      expect(simulator.acknowledge(overheat.id, at(9))).toBe(409);
      expect(simulator.acknowledge('no-such-alert', at(9))).toBe(404);
      // An Acknowledged Alert is still Active: it clears by itself and keeps who acknowledged it.
      run(90, simulator);
      expect(simulator.alerts()[0]).toMatchObject({ status: 'Resolved', resolveReason: 'Cleared', acknowledgedBy: 'Demo Operator' });
      expect(simulator.acknowledge(overheat.id, at(90))).toBe(409);
    });

    it('Resolves with a note and latches while the condition holds: no new Alert until it clears and breaches again', () => {
      const { simulator } = run(8);
      const [overheat] = simulator.alerts();

      expect(simulator.resolve(overheat.id, '  Checked the coolant  ', at(8))).toMatchObject({
        status: 'Resolved',
        resolveReason: 'Manual',
        resolvedBy: 'Demo Operator',
        note: '  Checked the coolant  ',
        latched: true,
      });
      expect(simulator.resolve(overheat.id, '', at(8))).toBe(409);
      expect(simulator.resolve('no-such-alert', '', at(8))).toBe(404);
      run(179, simulator);
      expect(raisedFor(simulator, 'Haul truck 1')).toHaveLength(1);
      run(190, simulator);
      expect(raisedFor(simulator, 'Haul truck 1')).toHaveLength(2);
    });

    it('shows an Active Alert as latched while its condition holds, as the API does', () => {
      const { simulator, pushes } = run(8);
      const [overheat] = simulator.alerts();

      expect(overheat).toMatchObject({ status: 'Open', latched: true });
      expect(raised(pushes)[0].latched).toBe(true);
      expect(simulator.acknowledge(overheat.id, at(8))).toMatchObject({ status: 'Acknowledged', latched: true });
      expect(simulator.alerts()[0]).toMatchObject({ status: 'Acknowledged', latched: true });
    });

    it('stores an empty note as none', () => {
      const { simulator } = run(8);

      expect(simulator.resolve(simulator.alerts()[0].id, ' ', at(8))).toMatchObject({ note: null });
    });
  });
});
