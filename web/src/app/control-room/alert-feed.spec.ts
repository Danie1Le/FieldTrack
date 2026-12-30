import { HttpErrorResponse } from '@angular/common/http';
import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService } from '../auth/auth';
import { AlertFeed } from './alert-feed';
import { Alert, AlertRule, LiveAsset } from './live';
import { LiveFleet } from './live-fleet';

const alert = (id: string, raisedAt: string, changes: Partial<Alert> = {}): Alert => ({
  id,
  alertRuleId: 'rule-1',
  assetId: 'truck-1',
  severity: 'Critical',
  message: 'Engine temp 108.4 °C, above 105',
  status: 'Open',
  raisedAt,
  resolvedAt: null,
  resolveReason: null,
  acknowledgedBy: null,
  acknowledgedAt: null,
  resolvedBy: null,
  note: null,
  latched: false,
  createdAt: '2026-11-17T10:00:00Z',
  fromBacklog: false,
  ...changes,
});

const resolved = (id: string, changes: Partial<Alert>): Alert =>
  alert(id, '2026-11-17T09:00:00Z', { status: 'Resolved', resolvedAt: '2026-11-17T09:10:00Z', resolveReason: 'Cleared', ...changes });

@Component({ template: '' })
class AssetPage {}

describe('AlertFeed', () => {
  let fleet: {
    alerts: ReturnType<typeof signal<Alert[]>>;
    activeCount: ReturnType<typeof signal<number>>;
    activeCutOff: ReturnType<typeof signal<number>>;
    resolvedCutOff: ReturnType<typeof signal<number>>;
    assets: ReturnType<typeof signal<LiveAsset[]>>;
    rules: ReturnType<typeof signal<AlertRule[]>>;
    connection: ReturnType<typeof signal<string>>;
    acknowledge: ReturnType<typeof vi.fn>;
    resolve: ReturnType<typeof vi.fn>;
  };
  const admin = signal(false);
  let page: HTMLElement;
  let fixture: ReturnType<typeof TestBed.createComponent<AlertFeed>>;

  beforeEach(async () => {
    admin.set(false);
    fleet = {
      alerts: signal<Alert[]>([]),
      activeCount: signal(0),
      activeCutOff: signal(0),
      resolvedCutOff: signal(0),
      assets: signal<LiveAsset[]>([
        { id: 'truck-1', name: 'T-101', type: 'Truck', assetGroupId: null, status: 'Alerting', lastReceivedAt: null, silent: false, latest: null },
      ]),
      rules: signal<AlertRule[]>([
        {
          id: 'rule-1', name: 'Engine overheat', kind: 'Threshold', assetId: 'truck-1', assetGroupId: null, severity: 'Critical',
          enabled: true, sensor: 'EngineTempC', operator: 'GreaterThan', threshold: 105, hysteresis: 5, geofenceId: null,
        },
      ]),
      connection: signal('live'),
      acknowledge: vi.fn(async () => {}),
      resolve: vi.fn(async () => {}),
    };
    TestBed.configureTestingModule({
      providers: [{ provide: LiveFleet, useValue: fleet }, { provide: AuthService, useValue: { isAdmin: admin } }, provideRouter([{ path: 'assets/:id', component: AssetPage }])],
    });
    fixture = TestBed.createComponent(AlertFeed);
    page = fixture.nativeElement;
    await fixture.whenStable();
  });

  async function show(alerts: Alert[]) {
    fleet.alerts.set(alerts);
    await fixture.whenStable();
  }

  const items = () => [...page.querySelectorAll<HTMLElement>('li.alert')];
  const button = (item: HTMLElement, label: string) =>
    [...item.querySelectorAll('button')].find((b) => b.textContent!.trim() === label);

  async function click(element: HTMLElement | undefined) {
    element!.click();
    await fixture.whenStable();
  }

  it('lists Active Alerts newest first and offers Acknowledge only on Open ones', async () => {
    await show([
      alert('older', '2026-11-17T10:00:00Z'),
      resolved('done', {}),
      alert('newest', '2026-11-17T10:20:00Z', { status: 'Acknowledged', acknowledgedBy: 'Sam' }),
      alert('newer', '2026-11-17T10:10:00Z'),
    ]);

    expect(items().map((i) => i.dataset['alert'])).toEqual(['newest', 'newer', 'older']);
    expect(items().map((i) => button(i, 'Acknowledge') !== undefined)).toEqual([false, true, true]);
    expect(items()[0].textContent).toContain('Acknowledged by Sam');
    expect(items()[0].textContent).toContain('T-101');
    expect(items()[0].textContent).toContain('Engine overheat');

    await click(button(items()[1], 'Acknowledge'));
    expect(fleet.acknowledge).toHaveBeenCalledWith('newer');
  });

  describe('when a list is cut off', () => {
    const view = (label: string) => [...page.querySelectorAll<HTMLElement>('.views button')].find((b) => b.textContent!.includes(label));
    const note = () => page.querySelector('.cut-off')?.textContent ?? null;

    it('shows no note over a whole list', async () => {
      await show([alert('a', '2026-11-17T10:00:00Z'), resolved('b', {})]);
      expect(note()).toBeNull();

      await click(view('History'));
      expect(note()).toBeNull();
    });

    it('says so over the list that is, and counts every Active Alert', async () => {
      fleet.activeCutOff.set(1238);
      fleet.activeCount.set(1240);
      await show([alert('a', '2026-11-17T10:10:00Z'), alert('b', '2026-11-17T10:00:00Z'), resolved('c', {})]);

      expect(view('Active')!.textContent!.trim()).toBe('Active 1,240');
      expect(note()).toBe('Showing the newest 2 of 1,240 Alerts.');
      // Read in place, before the rows, and never announced: it changes with every push.
      expect(page.querySelector('.cut-off')!.closest('[aria-live], [role=status], [role=alert]')).toBeNull();
      expect(page.querySelector('.cut-off')!.nextElementSibling!.tagName).toBe('OL');

      await click(view('History'));
      expect(note()).toBeNull();
    });

    it('says so over History', async () => {
      fleet.resolvedCutOff.set(2500);
      await show([alert('a', '2026-11-17T10:10:00Z'), resolved('b', {})]);
      expect(note()).toBeNull();

      await click(view('History'));
      expect(note()).toBe('Showing the newest 1 of 2,501 Alerts.');
    });

    it('does not say there are no Active Alerts once every listed one is Resolved', async () => {
      fleet.activeCutOff.set(740);
      await show([resolved('a', {})]);

      expect(note()).toBe('Showing the newest 0 of 740 Alerts.');
      expect(page.querySelector('.empty')!.textContent!.trim()).toBe('Reload the page to list the rest.');
    });
  });

  describe('when no Alert Rule is enabled', () => {
    const noRule = 'No Alert Rule is enabled, so nothing can raise an Alert.';
    const empty = () => page.querySelector('.empty')?.textContent!.trim().replace(/\s+/g, ' ') ?? null;
    const disabled = () => fleet.rules().map((rule) => ({ ...rule, enabled: false }));
    async function setRules(rules: AlertRule[]) {
      fleet.rules.set(rules);
      await fixture.whenStable();
    }

    it('says that nothing can raise an Alert, until a rule is enabled', async () => {
      const [rule] = fleet.rules();
      expect(empty()).toBe('No Active Alerts.');

      await setRules(disabled());
      expect(empty()).toBe(noRule);
      await setRules([]);
      expect(empty()).toBe(noRule);
      expect(page.querySelector('.empty a')).toBeNull();

      await setRules([{ ...rule, id: 'rule-2', enabled: false }, rule]);
      expect(empty()).toBe('No Active Alerts.');
    });

    it('sends an Admin to the Alert Rules page', async () => {
      admin.set(true);
      await setRules([]);
      expect(empty()).toBe(`${noRule} Add or enable one on the Alert Rules page.`);
      expect(page.querySelector('.empty a')!.getAttribute('href')).toBe('/manage/alert-rules');
    });

    it.each(['connecting', 'reconnecting'])('does not say so while %s: the rules may not be read yet', async (connection) => {
      fleet.connection.set(connection);
      await setRules([]);
      expect(empty()).toBe('Loading…');
    });

    it('still lists the Active Alerts, and leaves History as it is', async () => {
      await setRules([]);
      await show([alert('a', '2026-11-17T10:00:00Z')]);
      expect(items()).toHaveLength(1);
      expect(empty()).toBeNull();

      await click([...page.querySelectorAll<HTMLElement>('.views button')].find((b) => b.textContent!.includes('History')));
      expect(empty()).toBe('No Resolved Alerts yet.');
    });
  });

  it('opens the Asset from its name in the row', async () => {
    await show([alert('hot', '2026-11-17T10:00:00Z'), alert('archived', '2026-11-17T09:00:00Z', { assetId: 'truck-9' })]);

    const [name, archivedName] = items().map((i) => i.querySelector('a')!);
    expect(name.textContent).toBe('T-101');
    // A real address, so the keyboard reaches it and a middle click opens a new tab.
    expect(name.getAttribute('href')).toBe('/assets/truck-1');
    // The Asset page shows Archived Assets too.
    expect(archivedName.textContent).toBe('Archived Asset');
    expect(archivedName.getAttribute('href')).toBe('/assets/truck-9');

    await click(name);
    expect(TestBed.inject(Router).url).toBe('/assets/truck-1');
  });

  it('Resolves with a note after warning up front that the condition still holds', async () => {
    await show([alert('hot', '2026-11-17T10:00:00Z', { latched: true })]);

    await click(button(items()[0], 'Resolve'));
    expect(items()[0].querySelector('form [role=note]')!.textContent!.trim()).toBe('Still breaching: no new Alert until it clears.');
    const note = items()[0].querySelector('textarea')!;
    note.value = 'Crew on the way';
    note.dispatchEvent(new Event('input'));
    await click(button(items()[0], 'Confirm'));

    expect(fleet.resolve).toHaveBeenCalledWith('hot', 'Crew on the way');
    expect(items()[0].querySelector('form')).toBeNull();
  });

  it('gives no warning when the condition has cleared, and Cancel closes the form without resolving', async () => {
    await show([alert('cooling', '2026-11-17T10:00:00Z', { latched: false })]);

    await click(button(items()[0], 'Resolve'));
    expect(items()[0].querySelector('[role=note]')).toBeNull();
    await click(button(items()[0], 'Cancel'));

    expect(items()[0].querySelector('form')).toBeNull();
    expect(fleet.resolve).not.toHaveBeenCalled();
  });

  it('keeps the form open and says why when the Resolve is refused', async () => {
    fleet.resolve.mockRejectedValue(new HttpErrorResponse({ status: 409, statusText: 'Conflict' }));
    await show([alert('raced', '2026-11-17T10:00:00Z')]);

    await click(button(items()[0], 'Resolve'));
    await click(button(items()[0], 'Confirm'));

    expect(items()[0].querySelector('form')).not.toBeNull();
    expect(items()[0].querySelector('[role=alert]')!.textContent).toContain('already Resolved');
  });

  it('says why under the Alert when an Acknowledge is refused', async () => {
    fleet.acknowledge.mockRejectedValue(new HttpErrorResponse({ status: 409, statusText: 'Conflict' }));
    await show([alert('raced', '2026-11-17T10:00:00Z')]);

    await click(button(items()[0], 'Acknowledge'));

    expect(items()[0].querySelector('[role=alert]')!.textContent).toContain('no longer Open');
    expect(button(items()[0], 'Acknowledge')!.getAttribute('aria-disabled')).toBe(null);
  });

  it("keeps each Alert disabled for its own request and keeps another Alert's failure message", async () => {
    const requests = new Map<string, { resolve: () => void; reject: (error: unknown) => void }>();
    fleet.acknowledge.mockImplementation(
      (id: string) => new Promise<void>((resolve, reject) => requests.set(id, { resolve, reject })),
    );
    await show([alert('a', '2026-11-17T10:10:00Z'), alert('b', '2026-11-17T10:00:00Z')]);
    const row = (id: string) => items().find((i) => i.dataset['alert'] === id)!;

    await click(button(row('a'), 'Acknowledge'));
    await click(button(row('b'), 'Acknowledge'));
    expect(button(row('a'), 'Acknowledge')!.getAttribute('aria-disabled')).toBe('true');
    expect(button(row('b'), 'Acknowledge')!.getAttribute('aria-disabled')).toBe('true');

    requests.get('a')!.reject(new HttpErrorResponse({ status: 409, statusText: 'Conflict' }));
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(button(row('a'), 'Acknowledge')!.getAttribute('aria-disabled')).toBe(null);
    });
    expect(button(row('b'), 'Acknowledge')!.getAttribute('aria-disabled')).toBe('true');
    expect(row('a').querySelector('[role=alert]')!.textContent).toContain('no longer Open');

    await click(button(row('b'), 'Resolve'));
    expect(row('a').querySelector('[role=alert]')!.textContent).toContain('no longer Open');
    expect(fleet.acknowledge).toHaveBeenCalledTimes(2);

    requests.get('b')!.resolve();
    await fixture.whenStable();
  });

  it("keeps another Alert's open form, with its text, when an earlier Resolve finishes", async () => {
    let finish!: () => void;
    fleet.resolve.mockImplementation(() => new Promise<void>((resolve) => (finish = resolve)));
    await show([alert('a', '2026-11-17T10:10:00Z'), alert('b', '2026-11-17T10:00:00Z')]);
    await click(button(items()[0], 'Resolve'));
    await click(button(items()[0], 'Confirm'));
    await click(button(items()[1], 'Resolve'));
    const note = items()[1].querySelector('textarea')!;
    note.value = 'Crew on the way';
    note.dispatchEvent(new Event('input'));

    finish();
    await show([resolved('a', {}), alert('b', '2026-11-17T10:00:00Z')]);

    expect(items().map((i) => i.dataset['alert'])).toEqual(['b']);
    expect(items()[0].querySelector('textarea')).toBe(note);
    expect(note.value).toBe('Crew on the way');
  });

  describe('keyboard focus', () => {
    const [first, second, third] = [
      alert('first', '2026-11-17T10:20:00Z'),
      alert('second', '2026-11-17T10:10:00Z'),
      alert('third', '2026-11-17T10:00:00Z'),
    ];
    const row = (id: string) => items().find((i) => i.dataset['alert'] === id)!;
    const focused = () => document.activeElement;

    /** Presses a button that has focus, as from the keyboard. */
    async function press(id: string, label: string) {
      button(row(id), label)!.focus();
      await click(button(row(id), label));
    }

    /** Presses Escape in the control that has focus; key code 229 is an input method (IME) using the key. */
    async function escape(keyCode = 27) {
      focused()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, keyCode }));
      await fixture.whenStable();
    }

    /** What LiveFleet does with an action's answer: the changed Alert replaces its older copy. */
    const answer = (changed: Alert) => async () => fleet.alerts.update((held) => held.map((a) => (a.id === changed.id ? changed : a)));

    beforeEach(() => show([first, second, third]));

    it('goes to the note when Resolve opens, and back to Resolve on Cancel and on Escape', async () => {
      await press('second', 'Resolve');
      expect(focused()).toBe(row('second').querySelector('textarea'));

      await press('second', 'Cancel');
      expect(focused()).toBe(button(row('second'), 'Resolve'));

      await press('second', 'Resolve');
      await escape();
      expect(row('second').querySelector('form')).toBeNull();
      expect(focused()).toBe(button(row('second'), 'Resolve'));
    });

    it('leaves the form alone on Escape while the note has text or an input method uses the key', async () => {
      await press('second', 'Resolve');
      const note = row('second').querySelector('textarea')!;
      await escape(229);
      expect(focused()).toBe(note);

      note.value = 'Crew on the way';
      note.dispatchEvent(new Event('input'));
      await escape();
      expect(focused()).toBe(note);
      expect(note.value).toBe('Crew on the way');

      await press('second', 'Cancel');
      expect(row('second').querySelector('form')).toBeNull();
    });

    // Safari gives a clicked button no focus; other browsers do.
    it.each([true, false])('goes to the note when Resolve is clicked or tapped (the click focuses the button: %s)', async (focuses) => {
      const resolve = button(row('second'), 'Resolve')!;
      if (focuses) {
        resolve.focus();
      }
      resolve.dispatchEvent(new MouseEvent('click', { bubbles: true, detail: 1 }));
      await fixture.whenStable();

      expect(focused()).toBe(row('second').querySelector('textarea'));
    });

    it('goes to the next Alert once one is Resolved, and to the one before from the last', async () => {
      fleet.resolve.mockImplementation((id: string) => answer(resolved(id, {}))());
      await press('second', 'Resolve');
      await press('second', 'Confirm');
      expect(focused()).toBe(row('third'));

      await press('third', 'Resolve');
      await press('third', 'Confirm');
      expect(focused()).toBe(row('first'));
    });

    it('stays on Confirm when the Resolve is refused', async () => {
      fleet.resolve.mockRejectedValue(new HttpErrorResponse({ status: 500, statusText: 'Server Error' }));
      await press('second', 'Resolve');
      await press('second', 'Confirm');

      expect(focused()).toBe(button(row('second'), 'Confirm'));
    });

    it('goes from Acknowledge to Resolve, and stays on Acknowledge when it is refused', async () => {
      fleet.acknowledge.mockRejectedValueOnce(new HttpErrorResponse({ status: 500, statusText: 'Server Error' }));
      await press('second', 'Acknowledge');
      expect(focused()).toBe(button(row('second'), 'Acknowledge'));

      fleet.acknowledge.mockImplementation(answer({ ...second, status: 'Acknowledged', acknowledgedBy: 'Sam' }));
      await press('second', 'Acknowledge');
      expect(focused()).toBe(button(row('second'), 'Resolve'));
    });

    it('stays in the note, with what was typed, when a push redraws the list', async () => {
      await press('second', 'Resolve');
      const note = row('second').querySelector('textarea')!;
      note.value = 'Crew on';
      note.dispatchEvent(new Event('input'));

      await show([
        { ...second, status: 'Acknowledged', acknowledgedBy: 'Sam' },
        third,
        alert('new', '2026-11-17T10:30:00Z'),
        alert('late', '2026-11-17T10:05:00Z'),
      ]);

      expect(focused()).toBe(note);
      expect(note.value).toBe('Crew on');
    });

    it('scrolls the list only when the Resolve form opens or closes, never for a push', async () => {
      button(row('second'), 'Acknowledge')!.focus();
      const focus = vi.spyOn(HTMLElement.prototype, 'focus');
      const late = alert('late', '2026-11-17T10:05:00Z');
      const moved = button(row('second'), 'Acknowledge')!;
      await show([second, third, alert('new', '2026-11-17T10:30:00Z'), late]);
      expect(focused()).toBe(moved);
      expect(focus.mock.calls).toEqual([[{ preventScroll: true }]]);

      // Acknowledged by someone else: the button that had focus is gone.
      await show([{ ...second, status: 'Acknowledged', acknowledgedBy: 'Sam' }, third, late]);
      expect(focused()).toBe(button(row('second'), 'Resolve'));
      expect(focus.mock.lastCall).toEqual([{ preventScroll: true }]);

      await press('second', 'Resolve');
      expect(focused()).toBe(row('second').querySelector('textarea'));
      expect(focus.mock.lastCall).toEqual([{ preventScroll: false }]);
    });

    it('goes to the next Alert when a push Resolves the one whose form is open', async () => {
      await press('second', 'Resolve');
      await show([first, resolved('second', {}), third]);

      expect(focused()).toBe(row('third'));
    });
  });

  it('lists Resolved Alerts on History with their reason, the From backlog tag and the latch note', async () => {
    await show([
      alert('active', '2026-11-17T10:00:00Z'),
      resolved('backlog', { raisedAt: '2026-11-17T09:00:00Z', fromBacklog: true }),
      resolved('by-hand', {
        raisedAt: '2026-11-17T09:30:00Z', resolveReason: 'Manual', resolvedBy: 'Sam', note: 'Refuel booked', latched: true,
      }),
      resolved('rule', { raisedAt: '2026-11-17T08:00:00Z', resolveReason: 'RuleChanged' }),
    ]);

    await click([...page.querySelectorAll('button')].find((b) => b.textContent!.includes('History')));

    expect(items().map((i) => i.dataset['alert'])).toEqual(['by-hand', 'backlog', 'rule']);
    const [byHand, backlog, rule] = items();
    expect(byHand.textContent).toContain('Manual');
    expect(byHand.textContent).toContain('Sam');
    expect(byHand.textContent).toContain('Refuel booked');
    expect(byHand.querySelector('.latch')).not.toBeNull();
    expect(byHand.querySelector('.tag')).toBeNull();
    expect(backlog.textContent).toContain('Cleared');
    expect(backlog.querySelector('.tag')!.textContent).toBe('From backlog');
    expect(backlog.querySelector('.latch')).toBeNull();
    expect(rule.textContent).toContain('Rule changed');
    expect(rule.querySelector('button')).toBeNull();
  });

  it('dates the raised and resolved times, and says who Acknowledged a Resolved Alert and when', async () => {
    // Without an offset these are local times, so what is shown does not depend on the machine's time zone.
    const times = { raisedAt: '2026-11-16T23:50:00', resolvedAt: '2026-11-17T09:10:05' };
    await show([
      alert('open', '2026-11-17T14:02:00'),
      resolved('seen', { ...times, acknowledgedBy: 'Sam', acknowledgedAt: '2026-11-17T00:05:00', resolveReason: 'Manual', resolvedBy: 'Eve' }),
      resolved('unseen', { ...times, raisedAt: '2026-11-16T22:00:00' }),
    ]);
    const meta = (item: HTMLElement) => [...item.querySelectorAll('.meta span')].map((s) => s.textContent!.trim());

    expect(meta(items()[0])).toEqual(['raised 17 Nov 14:02:00']);

    await click([...page.querySelectorAll('button')].find((b) => b.textContent!.includes('History')));
    const [seen, unseen] = items();
    expect(meta(seen)).toEqual(['raised 16 Nov 23:50:00', 'acknowledged 17 Nov 00:05:00 by Sam', 'resolved 17 Nov 09:10:05', 'by Eve']);
    expect(meta(unseen)).toEqual(['raised 16 Nov 22:00:00', 'resolved 17 Nov 09:10:05']);
  });

  it('shows server text as text', async () => {
    await show([
      resolved('x', {
        message: '<img src=x onerror=alert(1)>', resolveReason: 'Manual', resolvedBy: '<b>Eve</b>', note: '<script>1</script>',
      }),
    ]);
    await click([...page.querySelectorAll('button')].find((b) => b.textContent!.includes('History')));

    expect(items()[0].textContent).toContain('<img src=x onerror=alert(1)>');
    expect(items()[0].querySelector('img, b, script')).toBeNull();
  });
});
