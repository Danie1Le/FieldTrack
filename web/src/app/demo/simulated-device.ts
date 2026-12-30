import { Reading, Sensor } from '../control-room/live';
import { DemoInjection, FleetDevice, LatLon, injections, loopSeconds } from './fleet';

const normalEngineTempC = 85;
const metersPerDegree = 111_320;
/** Where the C# simulator's random walkers wander, which Excavator 1 circles here. */
const workArea: LatLon = [45.5231, -122.6765];

/** Positive remainder, so seconds before the page loaded fall in a loop too. */
const mod = (value: number, by: number) => ((value % by) + by) % by;

/** The Injections in force on the Device `second` seconds after the page loaded: from their start, up to their end, in every loop. */
export function injectionsAt(serial: string, second: number): DemoInjection[] {
  const phase = mod(second, loopSeconds);
  return injections.filter((i) => i.device === serial && phase >= i.at && phase < i.at + i.seconds);
}

/**
 * The Reading the Device takes `second` seconds after `startedAt` (the page load; negative for history), as the C#
 * simulator's Devices do: steady values with seeded Gaussian noise, its Overheat Fault unless `calm`. Pure, so every
 * visitor and every test sees the same Readings for the same second.
 */
export function readingAt(device: FleetDevice, startedAt: number, second: number, boot: number, sequenceNumber: number, calm = false): Reading {
  const random = mulberry32([...`${device.serial}/${second}`].reduce((hash, c) => Math.imul(hash, 31) + c.charCodeAt(0), 17));
  const value = (sensor: Sensor, base: number) => {
    if (!device.sensors.includes(sensor)) {
      return null;
    }

    // Box-Muller; noise never takes a sensor past what it can read.
    const noisy = base + (device.noise[sensor] ?? 0) * Math.sqrt(-2 * Math.log(1 - random())) * Math.cos(2 * Math.PI * random());
    return Math.round((sensor === 'FuelPct' ? Math.min(Math.max(noisy, 0), 100) : Math.max(noisy, 0)) * 100) / 100;
  };
  const [latitude, longitude] = positionOf(device, second);
  const time = new Date(startedAt + second * 1000).toISOString();
  return {
    deviceSerialNumber: device.serial,
    boot,
    sequenceNumber,
    deviceTime: time,
    receivedTime: time,
    latitude: Math.round(latitude * 1e6) / 1e6,
    longitude: Math.round(longitude * 1e6) / 1e6,
    speedKph: value('SpeedKph', device.speedKph),
    engineTempC: value('EngineTempC', calm ? normalEngineTempC : engineTempC(device.serial, second)),
    // Drains half a percent a minute, topping up before it runs low.
    fuelPct: value('FuelPct', 90 - mod(second / 120, 75)),
    vibrationMmS: value('VibrationMmS', 2),
    batteryV: value('BatteryV', 13.8),
  };
}

/**
 * As the C# simulator's Overheat Fault: 40% ramping to the peak, 30% at it, 30% cooling. With its own `peakSeconds`, the
 * ramp and the cooling share the rest, four parts to three.
 */
function engineTempC(serial: string, second: number): number {
  const overheat = injectionsAt(serial, second).find((i) => i.kind === 'overheat');
  if (!overheat) {
    return normalEngineTempC;
  }

  const elapsed = mod(second, loopSeconds) - overheat.at;
  const changing = overheat.seconds - (overheat.peakSeconds ?? overheat.seconds * 0.3);
  const level = Math.min(elapsed / ((changing * 4) / 7), 1, (overheat.seconds - elapsed) / ((changing * 3) / 7));
  return normalEngineTempC + ((overheat.amount ?? 120) - normalEngineTempC) * level;
}

/** Where the Device is `second` seconds after the page loaded: along its route, at its position, or circling a work area. A Scenario restart does not move it. */
function positionOf(device: FleetDevice, second: number): LatLon {
  if (device.position) {
    return device.position;
  }

  const meters = device.startMeters + (device.speedKph / 3.6) * second;
  if (!device.route) {
    const [lat, lon] = workArea;
    const angle = meters / 150;
    return [lat + (150 * Math.sin(angle)) / metersPerDegree, lon + (150 * Math.cos(angle)) / (metersPerDegree * Math.cos((lat * Math.PI) / 180))];
  }

  const route = device.route;
  const legs = route.slice(1).map((to, i) => [route[i], to, distance(route[i], to)] as const);
  let left = mod(meters, legs.reduce((sum, [, , length]) => sum + length, 0));
  for (const [from, to, length] of legs) {
    if (left <= length) {
      return [from[0] + ((to[0] - from[0]) * left) / length, from[1] + ((to[1] - from[1]) * left) / length];
    }

    left -= length;
  }

  return route[0];
}

/** Metres between two nearby positions (equirectangular; fine at site scale). */
function distance([lat1, lon1]: LatLon, [lat2, lon2]: LatLon): number {
  return metersPerDegree * Math.hypot(lat2 - lat1, (lon2 - lon1) * Math.cos((lat1 * Math.PI) / 180));
}

/** A small seeded PRNG (mulberry32). */
function mulberry32(seed: number): () => number {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4_294_967_296;
  };
}
