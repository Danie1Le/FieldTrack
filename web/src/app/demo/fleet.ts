import { AssetGroup, AssetType, Geofence, Sensor } from '../control-room/live';
import { ManagedRule } from '../manage/api';
import demo from '../../../../src/FieldTrack.Simulator/fleets/demo.json';
import setup from '../../../../src/FieldTrack.Simulator/fleets/demo-setup.json';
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
  /** How much of an overheat's `seconds` is at its peak; 30%, as in the C# simulator, when not given. */
  peakSeconds?: number;
  amount?: number;
}

/** The Browser demo replays its Scenario every 3 minutes (ADR 0008). */
export const loopSeconds = 180;

const routes: Record<string, string> = { 'routes/haul-road.gpx': haulRoad, 'routes/site-loop.gpx': siteLoop };
const points = (gpx: string): LatLon[] => [...gpx.matchAll(/<trkpt lat="([-\d.]+)" lon="([-\d.]+)"/g)].map((m) => [+m[1], +m[2]]);
const sensorOf = (name: string) => (name[0].toUpperCase() + name.slice(1)) as Sensor;

// The Geofence, Asset Groups and Alert Rules are DemoSetup's own file (fleets/demo-setup.json); ids are slugs of the names.
const slug = (name: string) => name.toLowerCase().replace(/^demo: /, '').replace(/[^a-z0-9]+/g, '-');

export const groups: AssetGroup[] = setup.groups.map((g) => ({ id: slug(g.name), name: g.name }));
const groupIdOf = (assetName: string) => {
  const group = setup.groups.find((g) => g.assets.includes(assetName));
  return group ? slug(group.name) : null;
};

export const devices: FleetDevice[] = demo.devices.map((d) => ({
  serial: d.serial,
  assetId: d.serial.toLowerCase(),
  assetName: d.assetName,
  assetType: d.assetType as AssetType,
  assetGroupId: groupIdOf(d.assetName),
  sensors: d.sensors.map(sensorOf),
  noise: Object.fromEntries(Object.entries(d.noise).map(([sensor, sigma]) => [sensorOf(sensor), sigma])),
  speedKph: 'speedKph' in d ? (d.speedKph ?? 0) : 0,
  route: 'route' in d && d.route ? points(routes[d.route]) : undefined,
  // Haul truck 2 starts nearer North yard's edge than the API demo's truck, so it leaves at ~12 s rather than ~25 s.
  startMeters: d.serial === 'TRK-002' ? 100 : 0,
  position: 'position' in d && d.position ? [d.position.lat, d.position.lon] : undefined,
}));

/** DemoSetup's Geofence, which Haul truck 2 starts in. */
export const northYard: Geofence = { id: slug(setup.yard.name), ...setup.yard, kind: 'Inclusion', area: { ...setup.yard.area, type: 'Polygon' } };

/** One rule of fleets/demo-setup.json, which names its Asset, Asset Group and Geofence. */
interface RuleSpec {
  name: string;
  kind: ManagedRule['kind'];
  severity: ManagedRule['severity'];
  asset?: string;
  assetGroup?: string;
  geofence?: string;
  sensor?: ManagedRule['sensor'];
  operator?: ManagedRule['operator'];
  threshold?: number;
  hysteresis?: number;
  offlineSeconds?: number;
}

/** Where the Browser demo deliberately differs from DemoSetup, by rule name: its Offline rule waits 15 s instead of 60 s (ADR 0008), so it shows inside the first 30 s. */
export const demoOverrides: Record<string, Partial<ManagedRule>> = { 'Demo: Generator 1 offline': { offlineSeconds: 15 } };

const assetIdOf = (assetName: string) => demo.devices.find((d) => d.assetName === assetName)!.serial.toLowerCase();

/** DemoSetup's Alert Rules, with `demoOverrides` applied. */
export const rules: ManagedRule[] = (setup.rules as RuleSpec[]).map((r) => ({
  id: slug(r.name),
  name: r.name,
  kind: r.kind,
  severity: r.severity,
  assetId: r.asset ? assetIdOf(r.asset) : null,
  assetGroupId: r.assetGroup ? slug(r.assetGroup) : null,
  enabled: true,
  sensor: r.sensor ?? null,
  operator: r.operator ?? null,
  threshold: r.threshold ?? null,
  hysteresis: r.hysteresis ?? null,
  geofenceId: r.geofence ? slug(r.geofence) : null,
  offlineSeconds: r.offlineSeconds ?? null,
  ...demoOverrides[r.name],
}));

// The demo Scenario's Injections in its order, retimed for a 3-minute loop so every visitor sees an Overheat (Alert at 6 s,
// Active for 75 s by a longer peak than the C# simulator's, so there is time to Acknowledge and Resolve it),
// a Coverage gap that leaves Generator 1 silent (Offline at ~20 s, the backlog then raises and clears its Overheat)
// and a Power off of Excavator 1 (Offline Asset Status, which has no Offline rule).
const retimed = [
  { at: 0, seconds: 83, peakSeconds: 65.5 },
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
