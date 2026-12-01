import { Reading } from '../control-room/live';
import { RuleCondition, RuleOutcome, evaluate, sweep } from './rules';
import shared from '../../../../tests/rule-cases.json';

interface Step {
  at: number;
  reading?: Partial<Reading>;
  sweep?: boolean;
  expect: 'raise' | 'clear' | 'none';
  message?: string;
}

/** The case file's rule, as the Browser demo holds it. */
function condition(rule: Record<string, unknown>): RuleCondition {
  if (rule['kind'] === 'GeofenceExit') {
    const area = { type: 'Polygon', coordinates: rule['area'] as number[][][] } as const;
    return { kind: 'GeofenceExit', geofence: { name: rule['geofenceName'] as string, area } };
  }

  return rule as unknown as RuleCondition;
}

const reading = (values: Partial<Reading>): Reading => ({
  deviceSerialNumber: 'CASE-1',
  boot: 1,
  sequenceNumber: 0,
  deviceTime: '',
  receivedTime: '',
  latitude: 0,
  longitude: 0,
  speedKph: null,
  engineTempC: null,
  fuelPct: null,
  vibrationMmS: null,
  batteryV: null,
  ...values,
});

// tests/rule-cases.json is also run by the C# RuleCaseTests against the real RuleEvaluator (ADR 0008).
describe('Browser demo rules against the shared rule cases', () => {
  it.each(shared.cases.map((c) => [c.name, c] as const))('%s', (_, sharedCase) => {
    const rule = condition(sharedCase.rule);
    let breached: boolean | null = null;
    let lastReceivedAt = 0;
    for (const step of sharedCase.steps as Step[]) {
      const outcome: RuleOutcome = step.sweep
        ? sweep(rule, breached, step.at - lastReceivedAt)
        : evaluate(rule, breached, reading(step.reading ?? {}));
      if (!step.sweep) {
        lastReceivedAt = step.at;
      }

      const said = outcome.raised !== null ? `raise ${outcome.raised}` : outcome.cleared ? 'clear' : 'none';
      expect(said, `step at ${step.at} s`).toBe(`${step.expect} ${step.message ?? ''}`.trimEnd());
      breached = outcome.breached;
    }
  });
});
