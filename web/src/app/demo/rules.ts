import { Geofence, Reading, Sensor, sensorNames, sensorValue } from '../control-room/live';

/**
 * What an Alert Rule watches, for the three kinds the Browser demo runs. A second copy of the API's rules engine
 * (`RuleEvaluator`, ADR 0005), kept honest by the rule cases both engines run (tests/rule-cases.json, ADR 0008).
 */
export type RuleCondition =
  | { kind: 'Threshold'; sensor: Sensor; operator: 'GreaterThan' | 'LessThan'; threshold: number; hysteresis: number }
  | { kind: 'GeofenceExit'; geofence: Pick<Geofence, 'name' | 'area'> }
  | { kind: 'Offline'; offlineSeconds: number };

/** What one Reading or sweep did: the new Rule state (Breached; null while unknown), and an Alert raised or the condition cleared. */
export interface RuleOutcome {
  breached: boolean | null;
  /** The raised Alert's message, or null. */
  raised: string | null;
  cleared: boolean;
}

const units: Record<Sensor, string> = { SpeedKph: 'km/h', EngineTempC: '°C', FuelPct: '%', VibrationMmS: 'mm/s', BatteryV: 'V' };

/**
 * Formats as C#'s `0.##` does: the value rounded to `digits` significant digits (7 for a float, 15 for a double), then to two
 * decimals half away from zero, with the sign kept even when it rounds to zero ("-0").
 */
function format(value: number, digits: 7 | 15): string {
  const sign = value < 0 || Object.is(value, -0) ? '-' : '';
  const [mantissa, exponent] = Math.abs(value).toExponential(digits - 1).split('e');
  if (Number(exponent) >= digits - 1) {
    // No decimals left to round, and String(Number) would switch to exponent form from 1e21: write the digits out.
    const significant = mantissa.replace('.', '');
    return sign + significant + '0'.repeat(Number(exponent) - (significant.length - 1));
  }

  const hundredths = Math.round(Number(`${mantissa}e${Number(exponent) + 2}`));
  return sign + String(Number(`${hundredths}e-2`));
}

/** Evaluates one Reading of the rule's Asset against the Rule state `breached`. */
export function evaluate(rule: RuleCondition, breached: boolean | null, reading: Reading): RuleOutcome {
  switch (rule.kind) {
    case 'Offline':
      // Any Reading ends the silence.
      return breached ? { breached: false, raised: null, cleared: true } : { breached, raised: null, cleared: false };
    case 'GeofenceExit': {
      // The first Reading only sets the baseline, so an Alert needs an observed crossing (ADR 0005).
      const outside = !within(rule.geofence.area.coordinates, reading.longitude, reading.latitude);
      return transition(breached ?? outside, outside, `Left Geofence ${rule.geofence.name}`);
    }
    case 'Threshold': {
      const raw = sensorValue[rule.sensor](reading);
      if (raw === null) {
        return { breached, raised: null, cleared: false };
      }

      // Compared at the float precision Devices send; unknown Rule state counts as clear.
      const [value, was] = [Math.fround(raw), breached ?? false];
      const greater = rule.operator === 'GreaterThan';
      const clearsAt = greater ? rule.threshold - rule.hysteresis : rule.threshold + rule.hysteresis;
      const [threshold, clearPoint] = [Math.fround(rule.threshold), Math.fround(clearsAt)];
      const now = greater ? (was ? value >= clearPoint : value > threshold) : was ? value <= clearPoint : value < threshold;
      const message =
        `${sensorNames[rule.sensor]} ${format(value, 7)} ${units[rule.sensor]}, ${greater ? 'above' : 'below'} ` +
        `${format(rule.threshold, 15)} (clears ${greater ? 'below' : 'above'} ${format(clearsAt, 15)})`;
      return transition(was, now, message);
    }
  }
}

/** One Offline sweep, `silentSeconds` after the Asset's last Reading (or its Attachment); other kinds change nothing. */
export function sweep(rule: RuleCondition, breached: boolean | null, silentSeconds: number): RuleOutcome {
  if (rule.kind !== 'Offline' || breached || silentSeconds < rule.offlineSeconds) {
    return { breached, raised: null, cleared: false };
  }

  return { breached: true, raised: `No Reading received for ${rule.offlineSeconds} s`, cleared: false };
}

function transition(was: boolean, now: boolean, message: string): RuleOutcome {
  return { breached: now, raised: now && !was ? message : null, cleared: was && !now };
}

/** Whether the position is in the area (its outer ring, then holes) or on any ring's edge, planar on degrees like ingest's Geofence. */
function within([outer, ...holes]: number[][][], lon: number, lat: number): boolean {
  const place = where(outer, lon, lat);
  return place === 'edge' || (place === 'inside' && !holes.some((hole) => where(hole, lon, lat) === 'inside'));
}

/** Where the position lies against one ring of `[lon, lat]` positions. */
function where(ring: number[][], lon: number, lat: number): 'inside' | 'edge' | 'outside' {
  let inside = false;
  for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
    const [[x1, y1], [x2, y2]] = [ring[i], ring[j]];
    const onLine = (x2 - x1) * (lat - y1) === (y2 - y1) * (lon - x1);
    if (onLine && lon >= Math.min(x1, x2) && lon <= Math.max(x1, x2) && lat >= Math.min(y1, y2) && lat <= Math.max(y1, y2)) {
      return 'edge';
    }

    if (y1 > lat !== y2 > lat && lon < x1 + ((lat - y1) * (x2 - x1)) / (y2 - y1)) {
      inside = !inside;
    }
  }

  return inside ? 'inside' : 'outside';
}
