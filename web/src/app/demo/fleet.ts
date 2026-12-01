import { AssetGroup, AssetType, Geofence, Sensor } from '../control-room/live';
import { ManagedRule } from '../manage/api';
import demo from '../../../../src/FieldTrack.Simulator/fleets/demo.json';
import scenario from '../../../../src/FieldTrack.Simulator/fleets/demo-scenario.json';
import haulRoad from '../../../../src/FieldTrack.Simulator/fleets/routes/haul-road.gpx' with { loader: 'text' };
import siteLoop from '../../../../src/FieldTrack.Simulator/fleets/routes/site-loop.gpx' with { loader: 'text' };

/** A `[lat, lon]` position in degrees. */
export type LatLon = [number, number];

/** One Device of the repo's demo fleet (fleets/demo.json) and the Asset it is attached to, which takes its id from the serial. */
export interface FleetDevice {
  serial: string;
  assetId: string;
  assetName: string;
  assetType: AssetType;
  assetGroupId: string | null;
  sensors: Sensor[];
  /** Gaussian noise sigma per Sensor. */
  noise: Partial<Record<Sensor, number>>;
  speedKph: number;
  /** A closed route to loop along, starting `startMeters` along it; a fixed position; or neither (it circles a work area). */
  route?: LatLon[];
  startMeters: number;
  position?: LatLon;
}

/** A Scenario Injection on the Browser demo's clock: seconds into each loop. */
export interface DemoInjection {
  device: string;
  kind: 'overheat' | 'powerOff' | 'coverageGap';
  at: number;
  seconds: number;
  amount?: number;
}

/** The Browser demo replays its Scenario every 3 minutes (ADR 0008). */
export const loopSeconds = 180;

const routes: Record<string, string> = { 'routes/haul-road.gpx': haulRoad, 'routes/site-loop.gpx': siteLoop };
const points = (gpx: string): LatLon[] => [...gpx.matchAll(/<trkpt lat="([-\d.]+)" lon="([-\d.]+)"/g)].map((m) => [+m[1], +m[2]]);
const sensorOf = (name: string) => (name[0].toUpperCase() + name.slice(1)) as Sensor;

// DemoSetup's Asset Groups (src/FieldTrack.Simulator/DemoSetup.cs); Excavator 1 stays out of both.
export const groups: AssetGroup[] = [
  { id: 'haul-fleet', name: 'Haul fleet' },
  { id: 'power-site', name: 'Power site' },
];
const groupOf: Record<string, string> = { 'TRK-001': 'haul-fleet', 'TRK-002': 'haul-fleet', 'GEN-001': 'power-site', 'SUB-001': 'power-site' };

export const devices: FleetDevice[] = demo.devices.map((d) => ({
  serial: d.serial,
  assetId: d.serial.toLowerCase(),
  assetName: d.assetName,
  assetType: d.assetType as AssetType,
  assetGroupId: groupOf[d.serial] ?? null,
  sensors: d.sensors.map(sensorOf),
  noise: Object.fromEntries(Object.entries(d.noise).map(([sensor, sigma]) => [sensorOf(sensor), sigma])),
  speedKph: 'speedKph' in d ? (d.speedKph ?? 0) : 0,
  route: 'route' in d && d.route ? points(routes[d.route]) : undefined,
  // Haul truck 2 starts nearer North yard's edge than the API demo's truck, so it leaves at ~12 s rather than ~25 s.
  startMeters: d.serial === 'TRK-002' ? 100 : 0,
  position: 'position' in d && d.position ? [d.position.lat, d.position.lon] : undefined,
}));

/** DemoSetup's Geofence, which Haul truck 2 starts in. */
export const northYard: Geofence = {
  id: 'north-yard',
  name: 'North yard',
  kind: 'Inclusion',
  area: {
    type: 'Polygon',
    coordinates: [[[-122.6845, 45.528], [-122.6805, 45.528], [-122.6805, 45.53], [-122.6845, 45.53], [-122.6845, 45.528]]],
  },
};

const rule = (r: Partial<ManagedRule> & Pick<ManagedRule, 'id' | 'name' | 'kind' | 'severity'>): ManagedRule => ({
  assetId: null,
  assetGroupId: null,
  enabled: true,
  sensor: null,
  operator: null,
  threshold: null,
  hysteresis: null,
  geofenceId: null,
  offlineSeconds: null,
  ...r,
});
const overheat = { kind: 'Threshold', severity: 'Critical', sensor: 'EngineTempC', operator: 'GreaterThan', threshold: 105, hysteresis: 5 } as const;

/** DemoSetup's Alert Rules, except that the Offline rule waits 15 s instead of 60 s, so it shows inside the first 30 s. */
export const rules: ManagedRule[] = [
  rule({ id: 'truck-1-overheat', name: 'Demo: Haul truck 1 overheat', assetId: 'trk-001', ...overheat }),
  rule({ id: 'truck-2-left-yard', name: 'Demo: Haul truck 2 left North yard', kind: 'GeofenceExit', severity: 'Warning', assetId: 'trk-002', geofenceId: northYard.id }),
  rule({ id: 'generator-1-overheat', name: 'Demo: Generator 1 overheat', assetId: 'gen-001', ...overheat }),
  rule({ id: 'generator-1-offline', name: 'Demo: Generator 1 offline', kind: 'Offline', severity: 'Warning', assetId: 'gen-001', offlineSeconds: 15 }),
  rule({
    id: 'haul-fleet-low-fuel',
    name: 'Demo: Haul fleet low fuel',
    kind: 'Threshold',
    severity: 'Warning',
    assetGroupId: 'haul-fleet',
    sensor: 'FuelPct',
    operator: 'LessThan',
    threshold: 10,
    hysteresis: 2,
  }),
];

// The demo Scenario's Injections in its order, retimed for a 3-minute loop so every visitor sees an Overheat (~5 s),
// a Coverage gap that leaves Generator 1 silent (Offline at ~20 s, the backlog then raises and clears its Overheat)
// and a Power off of Excavator 1 (Offline Asset Status, which has no Offline rule).
const retimed = [
  { at: 0, seconds: 25 },
  { at: 40, seconds: 100 },
  { at: 5, seconds: 60 },
  { at: 20, seconds: 30 },
];

export const injections: DemoInjection[] = scenario.injections.map((injection, i) => ({
  device: injection.device,
  kind: injection.kind as DemoInjection['kind'],
  amount: 'amount' in injection ? injection.amount : undefined,
  ...retimed[i],
}));
