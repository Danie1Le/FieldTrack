import setup from '../../../../src/FieldTrack.Simulator/fleets/demo-setup.json';
import { demoOverrides, devices, injections, northYard, rules } from './fleet';
import { injectionsAt, readingAt } from './simulated-device';

const start = Date.parse('2026-12-01T12:00:00Z');
const device = (serial: string) => devices.find((d) => d.serial === serial)!;

describe('the Browser demo fleet', () => {
  it('is the repo demo fleet: 5 Devices with their routes, positions and sensors', () => {
    expect(devices.map((d) => [d.serial, d.assetName, d.assetType, d.assetGroupId, d.route?.length, d.position])).toEqual([
      ['TRK-001', 'Haul truck 1', 'Truck', 'haul-fleet', 8, undefined],
      ['TRK-002', 'Haul truck 2', 'Truck', 'haul-fleet', 9, undefined],
      ['EXC-001', 'Excavator 1', 'Excavator', null, undefined, undefined],
      ['GEN-001', 'Generator 1', 'Generator', 'power-site', undefined, [45.5231, -122.6765]],
      ['SUB-001', 'Substation sensor 1', 'Sensor', 'power-site', undefined, [45.5262, -122.6742]],
    ]);
    expect(device('TRK-001').route![0]).toEqual([45.5198, -122.6702]);
    expect(device('GEN-001')).toMatchObject({ sensors: ['EngineTempC', 'FuelPct', 'VibrationMmS', 'BatteryV'], noise: { EngineTempC: 1.2 } });
  });

  it('has the demo Scenario Injections, retimed for a 3-minute loop', () => {
    expect(injections).toEqual([
      { device: 'TRK-001', kind: 'overheat', at: 0, seconds: 83, peakSeconds: 65.5, amount: 120 },
      { device: 'EXC-001', kind: 'powerOff', at: 40, seconds: 100, amount: undefined },
      { device: 'GEN-001', kind: 'coverageGap', at: 5, seconds: 60, amount: undefined },
      { device: 'GEN-001', kind: 'overheat', at: 20, seconds: 30, amount: 120 },
    ]);
  });

  it("has DemoSetup's Alert Rules, the Offline one waiting 15 s", () => {
    expect(rules.map((r) => [r.name, r.kind, r.severity])).toEqual([
      ['Demo: Haul truck 1 overheat', 'Threshold', 'Critical'],
      ['Demo: Haul truck 2 left North yard', 'GeofenceExit', 'Warning'],
      ['Demo: Generator 1 overheat', 'Threshold', 'Critical'],
      ['Demo: Generator 1 offline', 'Offline', 'Warning'],
      ['Demo: Haul fleet low fuel', 'Threshold', 'Warning'],
    ]);
    expect(rules[3].offlineSeconds).toBe(15);
  });

  it("is DemoSetup's file except for the one named override: North yard, Asset Groups and every rule value", () => {
    expect(demoOverrides).toEqual({ 'Demo: Generator 1 offline': { offlineSeconds: 15 } });
    expect(setup.rules.find((r) => r.name === 'Demo: Generator 1 offline')!.offlineSeconds).toBe(60);
    expect(northYard.area.coordinates).toEqual(setup.yard.area.coordinates);
    expect(devices.filter((d) => d.assetGroupId === 'power-site').map((d) => d.assetName)).toEqual(setup.groups[1].assets);
    for (const r of rules) {
      const real = setup.rules.find((s) => s.name === r.name)! as Record<string, unknown>;
      expect([r.kind, r.severity, r.sensor ?? undefined, r.operator ?? undefined, r.threshold ?? undefined, r.hysteresis ?? undefined]).toEqual(
        [real['kind'], real['severity'], real['sensor'], real['operator'], real['threshold'], real['hysteresis']],
      );
    }
    expect(rules.map((r) => r.name)).toEqual(setup.rules.map((r) => r.name));
  });
});

describe('injectionsAt', () => {
  it('finds an Injection from its start up to, not including, its end, in every loop', () => {
    expect(injectionsAt('GEN-001', 4)).toEqual([]);
    expect(injectionsAt('GEN-001', 5).map((i) => i.kind)).toEqual(['coverageGap']);
    expect(injectionsAt('GEN-001', 20).map((i) => i.kind)).toEqual(['coverageGap', 'overheat']);
    expect(injectionsAt('GEN-001', 65)).toEqual([]);
    expect(injectionsAt('GEN-001', 185).map((i) => i.kind)).toEqual(['coverageGap']);
    expect(injectionsAt('GEN-001', -175).map((i) => i.kind)).toEqual(['coverageGap']);
  });
});

describe('readingAt', () => {
  it('is the same for the same Device and second, and carries only its sensors', () => {
    const reading = readingAt(device('GEN-001'), start, 3, 1, 3);

    expect(readingAt(device('GEN-001'), start, 3, 1, 3)).toEqual(reading);
    expect(reading).toMatchObject({
      deviceSerialNumber: 'GEN-001',
      boot: 1,
      sequenceNumber: 3,
      deviceTime: '2026-12-01T12:00:03.000Z',
      latitude: 45.5231,
      longitude: -122.6765,
      speedKph: null,
    });
    expect(reading.engineTempC).toBeCloseTo(85, -1);
    expect(reading.batteryV).toBeCloseTo(13.8, 0);
  });

  it('adds noise that differs from second to second', () => {
    const temps = [1, 2, 3, 4].map((s) => readingAt(device('TRK-001'), start, 30 + s, 1, s).engineTempC);

    expect(new Set(temps).size).toBe(4);
  });

  it('ramps the engine to the Overheat peak and back, as the C# simulator does', () => {
    const temp = (second: number) => readingAt(device('GEN-001'), start, second, 1, second).engineTempC!;

    expect(temp(20)).toBeLessThan(90);
    expect(temp(33)).toBeGreaterThan(115);
    expect(temp(40)).toBeGreaterThan(115);
    expect(temp(50)).toBeLessThan(90);
  });

  it('holds the Overheat of Haul truck 1 at its peak for longer, with the ramp and the cooling as quick as before', () => {
    const temp = (second: number) => readingAt(device('TRK-001'), start, second, 1, second).engineTempC!;

    expect(temp(0)).toBeLessThan(90);
    expect(Math.min(...Array.from({ length: 66 }, (_, i) => temp(10 + i)))).toBeGreaterThan(110);
    expect(temp(83)).toBeLessThan(90);
  });

  it('keeps calm history free of the Scenario', () => {
    expect(readingAt(device('TRK-001'), start, -180 + 12, 1, 0, true).engineTempC).toBeLessThan(90);
  });

  it('moves Haul truck 2 out of North yard about 12 s in', () => {
    const longitude = (second: number) => readingAt(device('TRK-002'), start, second, 1, second).longitude;

    expect(longitude(0)).toBeLessThan(-122.6805);
    expect(longitude(11)).toBeLessThan(-122.6805);
    expect(longitude(13)).toBeGreaterThan(-122.6805);
  });

  it.each(['TRK-001', 'TRK-002', 'EXC-001'])('never moves %s faster than its speed, from before the page load through several Scenario restarts', (serial) => {
    const metres = (second: number) => {
      const [from, to] = [second - 1, second].map((s) => readingAt(device(serial), start, s, 1, 0));
      return 111_320 * Math.hypot(to.latitude - from.latitude, (to.longitude - from.longitude) * Math.cos((from.latitude * Math.PI) / 180));
    };
    // Positions are rounded to 6 decimals, about 0.1 m.
    const allowed = device(serial).speedKph / 3.6 + 0.2;

    const jumps = Array.from({ length: 1440 }, (_, i) => i - 540).filter((second) => metres(second) > allowed);

    expect(jumps).toEqual([]);
  });

  it('keeps every value a sensor can read: fuel 0 to 100, nothing negative', () => {
    for (let second = -86_400; second < 86_400; second += 997) {
      for (const d of devices) {
        const r = readingAt(d, start, second, 1, 0);
        expect(r.fuelPct === null || (r.fuelPct >= 0 && r.fuelPct <= 100)).toBe(true);
        expect([r.speedKph, r.engineTempC, r.vibrationMmS, r.batteryV].every((v) => v === null || v >= 0)).toBe(true);
        expect(Math.abs(r.latitude - 45.525)).toBeLessThan(0.01);
      }
    }
  });
});
