import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Asset, Attachment, Device } from './api';
import { DevicesPage } from './devices-page';
import { page } from './testing';

const device = (id: string, serialNumber: string, lastReceivedAt: string | null = null): Device => ({ id, serialNumber, archived: false, lastReceivedAt });

const asset = (id: string, name: string, archived = false): Asset => ({ id, name, type: 'Truck', assetGroupId: null, archived });

const attachment = (id: string, deviceId: string, assetId: string, attachedAt: string, detachedAt: string | null = null): Attachment => ({
  id,
  deviceId,
  assetId,
  attachedAt,
  detachedAt,
});

describe('DevicesPage', () => {
  let fixture: ComponentFixture<DevicesPage>;
  let api: HttpTestingController;
  let view: ReturnType<typeof page>;

  const assets = [asset('truck7', 'Haul truck 7'), asset('truck8', 'Haul truck 8'), asset('old', 'Old truck', true)];
  const history = [
    attachment('now', 'trk7', 'truck7', '2026-11-17T09:00:00Z'),
    attachment('before', 'trk7', 'old', '2026-11-10T08:00:00Z', '2026-11-16T17:30:00Z'),
  ];

  beforeEach(async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()] });
    api = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(DevicesPage);
    view = page(fixture);
    await serve([device('trk7', 'TRK-007', '2026-11-17T10:00:00Z'), device('trk9', 'TRK-009')]);
  });

  afterEach(() => api.verify());

  /** Answers the page's reads, then lets the answers render. */
  async function serve(devices: Device[], attachments: Attachment[] = history, inUse: Asset[] = assets) {
    await vi.waitFor(() => api.expectOne('/api/devices').flush(devices));
    api.expectOne('/api/assets?includeArchived=true').flush(inUse);
    api.expectOne('/api/attachments').flush(attachments);
    await view.settle();
  }

  it('lists the Devices with the Asset each one is attached to', () => {
    expect(view.rows('[aria-label="Devices"] tbody tr').map((row) => row.slice(0, 2))).toEqual([
      ['TRK-007', 'Haul truck 7'],
      ['TRK-009', 'Not attached'],
    ]);
  });

  it('registers a Device by serial number', async () => {
    view.button('Register Device').click();
    await view.settle();
    view.fill('serialNumber', 'TRK-010');
    view.button('Save').click();

    const create = api.expectOne({ method: 'POST', url: '/api/devices' });
    expect(create.request.body).toEqual({ serialNumber: 'TRK-010' });
    create.flush(device('trk10', 'TRK-010'));
    await serve([device('trk10', 'TRK-010')]);
  });

  it('attaches a Device to an Asset in use that has no Device', async () => {
    view.button('Attach', 'TRK-009').click();
    await view.settle();
    const choices = [...view.root.querySelectorAll('select[name="assetId"] option')].map((option) => view.text(option));
    expect(choices).toEqual(['Haul truck 8']);

    view.fill('assetId', 'truck8');
    view.button('Save').click();
    const attach = api.expectOne({ method: 'POST', url: '/api/attachments' });
    expect(attach.request.body).toEqual({ deviceId: 'trk9', assetId: 'truck8' });
    attach.flush(attachment('new', 'trk9', 'truck8', '2026-11-17T11:00:00Z'));
    await serve([device('trk9', 'TRK-009')]);
  });

  /** Opens the form that attaches TRK-009, once the page has read these Assets and Attachments. */
  async function openAttachWith(inUse: Asset[], attachments: Attachment[]) {
    fixture = TestBed.createComponent(DevicesPage);
    view = page(fixture);
    await serve([device('trk7', 'TRK-007'), device('trk9', 'TRK-009')], attachments, inUse);
    view.button('Attach', 'TRK-009').click();
    await view.settle();
    return view.root.querySelector('form')!;
  }

  it.each([
    ['no Assets', []],
    ['only Archived Assets', [asset('old', 'Old truck', true)]],
  ])('says to add an Asset first when there are %s, and links the Assets page', async (_, none) => {
    const form = await openAttachWith(none, []);

    expect(view.text(form.querySelector('.muted'))).toBe('Add an Asset on the Assets page first.');
    expect(form.querySelector('.muted a')!.getAttribute('href')).toBe('/manage/assets');
    expect(view.button('Save').disabled).toBe(true);
  });

  it('says to detach a Device first when every Asset in use has one', async () => {
    const form = await openAttachWith([asset('truck7', 'Haul truck 7'), asset('old', 'Old truck', true)], history);

    expect(view.text(form.querySelector('.muted'))).toBe('Every Asset in use already has a Device. Detach one first.');
  });

  it('builds the attach form afresh for each Device, so an unsaved choice never attaches another Device', async () => {
    view.button('Detach', 'TRK-007').click();
    await view.settle();
    view.button('Yes, detach').click();
    api.expectOne({ method: 'POST', url: '/api/attachments/now/detach' }).flush(null);
    await serve([device('trk7', 'TRK-007'), device('trk9', 'TRK-009')], []);

    view.button('Attach', 'TRK-007').click();
    await view.settle();
    view.fill('assetId', 'truck8');
    view.button('Attach', 'TRK-009').click();
    await view.settle();
    view.button('Save').click();

    const attach = api.expectOne({ method: 'POST', url: '/api/attachments' });
    expect(attach.request.body).toEqual({ deviceId: 'trk9', assetId: 'truck7' });
    attach.flush(attachment('new', 'trk9', 'truck7', '2026-11-17T11:00:00Z'));
    await serve([device('trk9', 'TRK-009')]);
  });

  it('detaches a Device only once the Admin confirms it in the page', async () => {
    view.button('Detach', 'TRK-007').click();
    await view.settle();
    api.expectNone({ method: 'POST' });
    expect(view.text(view.root.querySelector('[role="group"]'))).toContain('Device detached');

    view.button('Yes, detach').click();
    api.expectOne({ method: 'POST', url: '/api/attachments/now/detach' }).flush(attachment('now', 'trk7', 'truck7', '2026-11-17T09:00:00Z', '2026-11-17T11:00:00Z'));
    await serve([device('trk7', 'TRK-007')]);
  });

  it("shows a Device's Attachment history, newest first, naming Archived Assets too", async () => {
    view.button('History', 'TRK-007').click();
    await view.settle();

    const rows = view.rows('[aria-label="Attachment history"] tbody tr');
    expect(rows.map((row) => row[0])).toEqual(['Haul truck 7', 'Old truck']);
    expect(rows[0][2]).toBe('Still attached');
  });

  it('deletes a Device only once the Admin confirms it in the page, closing its Attachment history', async () => {
    view.button('History', 'TRK-009').click();
    view.button('Delete', 'TRK-009').click();
    await view.settle();
    api.expectNone({ method: 'DELETE' });
    const question = view.text(view.root.querySelector('[role="group"]'));
    expect(question).toContain('Archived instead');
    expect(question).toContain("Either way its Asset's Active Alerts resolve as Device detached");

    view.button('Yes, delete').click();
    api.expectOne({ method: 'DELETE', url: '/api/devices/trk9' }).flush(null, { status: 204, statusText: 'No Content' });
    await serve([device('trk7', 'TRK-007')]);

    expect(view.root.querySelector('[aria-label="Attachment history"]')).toBeNull();
  });

  it('shows why the API refused a change, as text', async () => {
    view.button('Register Device').click();
    await view.settle();
    view.fill('serialNumber', 'TRK-007');
    view.button('Save').click();
    api.expectOne({ method: 'POST', url: '/api/devices' }).flush(
      { detail: 'A Device with serial number TRK-007 is already registered.' },
      { status: 409, statusText: 'Conflict' },
    );
    await serve([device('trk7', 'TRK-007', '2026-11-17T10:00:00Z'), device('trk9', 'TRK-009')]);

    expect(view.text(view.root.querySelector('[role="alert"]'))).toBe('A Device with serial number TRK-007 is already registered.');
    expect(view.root.querySelector<HTMLInputElement>('[name="serialNumber"]')!.value).toBe('TRK-007');
  });

  it('reads its data again when the API says an Attachment has already ended, so Detach is no longer offered', async () => {
    view.button('Detach', 'TRK-007').click();
    await view.settle();
    view.button('Yes, detach').click();
    api.expectOne({ method: 'POST', url: '/api/attachments/now/detach' }).flush(
      { detail: 'The Attachment has already ended.' },
      { status: 409, statusText: 'Conflict' },
    );
    await serve([device('trk7', 'TRK-007')], [attachment('now', 'trk7', 'truck7', '2026-11-17T09:00:00Z', '2026-11-17T10:30:00Z')]);

    expect(view.text(view.root.querySelector('[role="alert"]'))).toBe('The Attachment has already ended.');
    expect(() => view.button('Detach', 'TRK-007')).toThrow();
    expect(view.button('Attach', 'TRK-007')).toBeTruthy();
  });

  describe('keyboard focus around a confirm step', () => {
    const row = (serialNumber: string) => view.button('History', serialNumber).closest('tr');

    /** Presses the button labelled `label`, which has focus as it would from the keyboard. */
    async function press(label: string, serialNumber?: string) {
      const button = view.button(label, serialNumber);
      button.focus();
      button.click();
      await view.settle();
    }

    it('goes to the question, so holding Enter down does not confirm it', async () => {
      await press('Delete', 'TRK-007');

      expect(document.activeElement!.getAttribute('role')).toBe('group');
      expect(document.activeElement!.getAttribute('aria-label')).toMatch(/^Delete TRK-007\? With Readings/);
    });

    it('goes back to the button on Cancel and on Escape', async () => {
      await press('Delete', 'TRK-007');
      await press('Cancel');
      expect(document.activeElement).toBe(view.button('Delete', 'TRK-007'));

      await press('Delete', 'TRK-007');
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await view.settle();
      expect(document.activeElement).toBe(view.button('Delete', 'TRK-007'));
    });

    it('is on the button while the change is sent and after it is refused, and the button sends nothing meanwhile', async () => {
      await press('Delete', 'TRK-007');
      await press('Yes, delete');
      const button = view.button('Delete', 'TRK-007');
      expect(document.activeElement).toBe(button);
      expect(button.getAttribute('aria-disabled')).toBe('true');
      await press('Delete', 'TRK-007');
      expect(view.root.querySelector('[role="group"]')).toBeNull();

      api.expectOne({ method: 'DELETE', url: '/api/devices/trk7' }).flush(null, { status: 500, statusText: 'Server Error' });
      await view.settle();

      expect(document.activeElement).toBe(view.button('Delete', 'TRK-007'));
      expect(button.getAttribute('aria-disabled')).toBeNull();
    });

    it('goes to the next row when the row is deleted, to the one before from the last row, and to the section from the only row', async () => {
      const [trk7, trk8, trk9] = [device('trk7', 'TRK-007'), device('trk8', 'TRK-008'), device('trk9', 'TRK-009')];
      const remove = async (gone: Device, left: Device[]) => {
        await press('Delete', gone.serialNumber);
        await press('Yes, delete');
        api.expectOne({ method: 'DELETE', url: `/api/devices/${gone.id}` }).flush(null, { status: 204, statusText: 'No Content' });
        await serve(left, []);
      };
      await remove(trk7, [trk8, trk9]);
      await remove(trk8, [trk7, trk9]);
      expect(document.activeElement).toBe(row('TRK-009'));

      await remove(trk9, [trk7]);
      expect(document.activeElement).toBe(row('TRK-007'));

      await remove(trk7, []);
      expect(document.activeElement!.getAttribute('aria-label')).toBe('Devices');
    });

    it('stays in the row when the change replaces the button', async () => {
      await press('Detach', 'TRK-007');
      await press('Yes, detach');
      api.expectOne({ method: 'POST', url: '/api/attachments/now/detach' }).flush(null);
      await serve([device('trk7', 'TRK-007')], []);

      expect(document.activeElement).toBe(row('TRK-007'));
    });

    it('stays where the user has moved it meanwhile', async () => {
      await press('Delete', 'TRK-007');
      await press('Yes, delete');
      view.button('Register Device').focus();
      api.expectOne({ method: 'DELETE', url: '/api/devices/trk7' }).flush(null, { status: 204, statusText: 'No Content' });
      await serve([device('trk9', 'TRK-009')]);

      expect(document.activeElement).toBe(view.button('Register Device'));
    });
  });
});
