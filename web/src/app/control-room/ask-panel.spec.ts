import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { BROWSER_DEMO } from '../browser-demo';
import { AskPanel } from './ask-panel';

describe('AskPanel', () => {
  let fixture: ComponentFixture<AskPanel>;
  let api: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    api = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(AskPanel);
  });

  afterEach(() => api.verify());

  const page = () => fixture.nativeElement as HTMLElement;
  const toggle = () => page().querySelector<HTMLButtonElement>('button[aria-controls="ask-panel"]');

  async function settle() {
    await new Promise((resolve) => setTimeout(resolve));
    await fixture.whenStable();
  }

  /** Answers the panel's read of `/ask/status`, with the API's conversation limits unless `limits` gives others. */
  async function status(enabled: boolean, limits: object = { maxMessages: 20, maxMessageLength: 4000 }) {
    await vi.waitFor(() => api.expectOne({ method: 'GET', url: '/api/ask/status' }).flush({ enabled, ...limits }));
    await settle();
  }

  /** Answers the status with Ask on (and `limits`, if given), then opens the panel. */
  async function open(limits?: object) {
    await status(true, limits);
    toggle()!.click();
    await settle();
  }

  async function ask(question: string) {
    const field = page().querySelector<HTMLTextAreaElement>('#ask-question')!;
    field.value = question;
    field.dispatchEvent(new Event('input'));
    page().querySelector('form')!.dispatchEvent(new Event('submit'));
    await settle();
  }

  /** Answers the panel's question and returns the conversation it sent. */
  async function answer(body: object) {
    const request = api.expectOne({ method: 'POST', url: '/api/ask' });
    const sent = request.request.body;
    request.flush(body);
    await settle();
    return sent;
  }

  /** Asks `rounds` questions, the last answer `longAnswer` characters long, then one more, and returns the conversation that one sent. */
  async function longConversation(rounds: number, longAnswer: number) {
    for (let round = 1; round <= rounds; round++) {
      await ask(`Question ${round}`);
      await answer({ answer: round === rounds ? 'x'.repeat(longAnswer) : `Answer ${round}`, toolCalls: [] });
    }
    await ask(`Question ${rounds + 1}`);
    return (await answer({ answer: 'Last answer', toolCalls: [] })).messages;
  }

  const maxLength = () => page().querySelector('#ask-question')!.getAttribute('maxlength');

  it('in the Browser demo, offers Ask and opens a notice with links instead of a conversation, asking nothing', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: BROWSER_DEMO, useValue: { site: { type: 'FeatureCollection', features: [] } } }],
    });
    api = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(AskPanel);
    await settle();

    toggle()!.click();
    await settle();

    const panel = page().querySelector('#ask-panel')!;
    expect(panel.textContent).toContain("Ask needs a language model, which the Browser demo doesn't run.");
    expect([...panel.querySelectorAll('a')].map((a) => a.getAttribute('href'))).toEqual([
      'media/ask-fieldtrack.mp4',
      'https://github.com/Danie1Le/FieldTrack/blob/main/docs/RESULTS.md',
    ]);
    expect([...panel.querySelectorAll('a')].map((a) => [a.target, a.rel])).toEqual([
      ['_blank', 'noopener noreferrer'],
      ['_blank', 'noopener noreferrer'],
    ]);
    expect(panel.querySelector('header')!.textContent).not.toContain('live data');
    expect(panel.querySelector('form')).toBeNull();
    api.expectNone('/api/ask/status');
  });

  it('shows nothing when Ask is off', async () => {
    await status(false);

    expect(page().textContent!.trim()).toBe('');
  });

  it('shows nothing when the status cannot be read', async () => {
    await vi.waitFor(() => api.expectOne('/api/ask/status').flush(null, { status: 500, statusText: 'Server Error' }));
    await settle();

    expect(page().textContent!.trim()).toBe('');
  });

  it('offers Ask, closed, when Ask is on', async () => {
    await status(true);

    expect(toggle()!.textContent!.trim()).toBe('Ask');
    expect(toggle()!.getAttribute('aria-expanded')).toBe('false');
    expect(page().querySelector('#ask-panel')).toBeNull();
  });

  describe('with the limits the status reports', () => {
    beforeEach(() => open({ maxMessages: 6, maxMessageLength: 12 }));

    it('keeps a long conversation within them: the newest messages, each cut to the longest length', async () => {
      const messages = await longConversation(3, 50);

      expect(messages).toHaveLength(6);
      expect(messages[0]).toEqual({ role: 'Assistant', content: 'Answer 1' });
      expect(messages[4].content).toBe('x'.repeat(12));
      expect(messages[5]).toEqual({ role: 'User', content: 'Question 4' });
    });

    it('lets a question be no longer than a message may be', () => {
      expect(maxLength()).toBe('12');
    });
  });

  describe.each([
    ['missing', {}],
    ['not positive whole numbers', { maxMessages: 0, maxMessageLength: 'long' }],
  ])('when the status limits are %s', (_, limits) => {
    beforeEach(() => open(limits));

    it("falls back to the API's own limits, never to none: 20 messages of 4000 characters", async () => {
      const messages = await longConversation(10, 5000);

      expect(messages).toHaveLength(20);
      expect(messages[18].content).toHaveLength(4000);
      expect(maxLength()).toBe('4000');
    });
  });

  describe('when open', () => {
    beforeEach(() => open());

    const text = (selector: string) => page().querySelector(selector)?.textContent!.trim();
    const working = () => text('[role="status"]');
    const answers = () => [...page().querySelectorAll('.message.assistant > p')].map((p) => p.textContent!.trim());

    it('opens a labelled panel with the question focused', () => {
      expect(toggle()!.getAttribute('aria-expanded')).toBe('true');
      expect(page().querySelector('#ask-panel')!.getAttribute('aria-label')).toBe('Ask FieldTrack');
      expect(document.activeElement!.id).toBe('ask-question');
    });

    it('shows the agent working, then its answer', async () => {
      await ask('Which Assets are offline?');

      expect(working()).toBe('Working on it…');
      expect(page().querySelector('button[type="submit"]')!.getAttribute('aria-disabled')).toBe('true');

      const sent = await answer({ answer: 'T-102 is offline.', toolCalls: [] });

      expect(sent).toEqual({ messages: [{ role: 'User', content: 'Which Assets are offline?' }] });
      expect(working()).toBe('');
      expect(text('.message.user')).toBe('Which Assets are offline?');
      expect(answers()).toEqual(['T-102 is offline.']);
    });

    it('lists the tool calls under the answer, collapsed', async () => {
      await ask('How many Alerts did T-101 raise today?');
      await answer({
        answer: 'T-101 raised 3 Alerts today.',
        toolCalls: [
          { name: 'list_assets', arguments: {}, ok: true, error: null, durationMs: 41.6 },
          { name: 'get_alert_history', arguments: { assetId: 'truck-1' }, ok: false, error: 'Unknown Asset.', durationMs: 12 },
        ],
      });

      const details = page().querySelector('.message.assistant details') as HTMLDetailsElement;
      expect(details.open).toBe(false);
      expect(details.querySelector('summary')!.textContent!.trim()).toBe('2 tool calls');
      const calls = [...details.querySelectorAll('.calls > li')].map((li) =>
        [...li.querySelectorAll('code, span, pre')].map((part) => part.textContent!.replace(/\s+/g, ' ').trim()),
      );
      expect(calls).toEqual([
        ['list_assets', '42 ms', '{}'],
        ['get_alert_history', '12 ms', '{ "assetId": "truck-1" }', 'Failed: Unknown Asset.'],
      ]);
    });

    it('sends the whole conversation with a follow-up question', async () => {
      await ask('Which Assets are offline?');
      await answer({ answer: 'T-102 is offline.', toolCalls: [] });
      await ask('Since when?');

      expect(await answer({ answer: 'Since 09:12 UTC.', toolCalls: [] })).toEqual({
        messages: [
          { role: 'User', content: 'Which Assets are offline?' },
          { role: 'Assistant', content: 'T-102 is offline.' },
          { role: 'User', content: 'Since when?' },
        ],
      });
      expect(answers()).toEqual(['T-102 is offline.', 'Since 09:12 UTC.']);
    });

    it.each([
      [422, 'used all the tool calls it is allowed'],
      [504, 'ran out of time'],
      [429, 'too many questions this minute'],
      [502, 'model or its tools cannot be reached'],
      [404, 'turned off'],
      [500, 'could not be answered'],
    ])('says in plain words why a question got no answer (%i), and gives the question back', async (code, words) => {
      await ask('Which Assets are offline?');
      api.expectOne('/api/ask').flush({ title: 'Problem', detail: 'Internal detail.' }, { status: code, statusText: 'Error' });
      await settle();

      expect(text('[role="alert"]')).toContain(words);
      expect(page().querySelectorAll('.message')).toHaveLength(0);
      expect(page().querySelector<HTMLTextAreaElement>('#ask-question')!.value).toBe('Which Assets are offline?');
      expect(working()).toBe('');
    });

    it('shows the validation message of a refused question (400)', async () => {
      await ask('Which Assets are offline?');
      api.expectOne('/api/ask').flush({ errors: { Messages: ["The conversation must end with the user's question."] } }, { status: 400, statusText: 'Bad Request' });
      await settle();

      expect(text('[role="alert"]')).toBe("The conversation must end with the user's question.");
    });

    it('keeps a follow-up typed while waiting when the question fails', async () => {
      await ask('Which Assets are offline?');
      const field = page().querySelector<HTMLTextAreaElement>('#ask-question')!;
      field.value = 'And Alerts?';
      field.dispatchEvent(new Event('input'));

      api.expectOne('/api/ask').flush(null, { status: 500, statusText: 'Error' });
      await settle();

      expect(field.value).toBe('And Alerts?');
    });

    it('does not keep an empty answer: says so, and the next question carries no empty message', async () => {
      await ask('Which Assets are offline?');
      await answer({ answer: '  ', toolCalls: [] });

      expect(text('[role="alert"]')).toContain('no answer');
      expect(page().querySelectorAll('.message')).toHaveLength(0);

      await ask('Which Assets are offline, please?');
      const sent = await answer({ answer: 'T-102 is offline.', toolCalls: [] });
      expect(sent).toEqual({ messages: [{ role: 'User', content: 'Which Assets are offline, please?' }] });
    });

    it('keeps keyboard focus on Send, which sends neither an empty question nor a second one while the agent works', async () => {
      const send = page().querySelector<HTMLButtonElement>('button[type="submit"]')!;
      const field = page().querySelector<HTMLTextAreaElement>('#ask-question')!;
      const press = async (question: string) => {
        field.value = question;
        field.dispatchEvent(new Event('input'));
        await settle();
        send.focus();
        send.click();
        await settle();
      };
      await press('  ');
      expect(send.getAttribute('aria-disabled')).toBe('true');
      api.expectNone('/api/ask');

      await press('Which Assets are offline?');
      expect(document.activeElement).toBe(send);
      await press('Since when?');

      // One request only: expectOne fails on two.
      expect(await answer({ answer: 'T-102 is offline.', toolCalls: [] })).toEqual({ messages: [{ role: 'User', content: 'Which Assets are offline?' }] });
      expect(document.activeElement).toBe(send);
      expect(send.getAttribute('aria-disabled')).toBeNull();
    });

    it('sends on Enter, but not on the Enter that picks characters in an input method (IME)', async () => {
      const field = page().querySelector<HTMLTextAreaElement>('#ask-question')!;
      const enter = async (init: KeyboardEventInit) => {
        const event = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true, ...init });
        field.dispatchEvent(event);
        await settle();
        return event.defaultPrevented;
      };
      field.value = '稼働中';
      field.dispatchEvent(new Event('input'));

      expect(await enter({ isComposing: true, keyCode: 229 })).toBe(false);
      // Safari ends the composition before this keydown, so only the key code tells.
      expect(await enter({ isComposing: false, keyCode: 229 })).toBe(false);
      api.expectNone('/api/ask');

      expect(await enter({ keyCode: 13 })).toBe(true);
      expect(await answer({ answer: '2', toolCalls: [] })).toEqual({ messages: [{ role: 'User', content: '稼働中' }] });
    });

    it('stays open on the Escape that drops what an input method (IME) was composing', async () => {
      const field = page().querySelector('#ask-question')!;
      field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, isComposing: true, keyCode: 229 }));
      await settle();

      expect(page().querySelector('#ask-question')).toBe(field);
      expect(document.activeElement).toBe(field);
    });

    it('is a region, not a complementary landmark nested in the header banner', () => {
      expect(page().querySelector('aside')).toBeNull();
      expect(page().querySelector('#ask-panel')!.tagName).toBe('SECTION');
    });

    it('closes on Escape and gives focus back to Ask, keeping the conversation', async () => {
      await ask('Which Assets are offline?');
      await answer({ answer: 'T-102 is offline.', toolCalls: [] });

      page().querySelector('#ask-panel')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      await settle();
      expect(page().querySelector('#ask-panel')).toBeNull();
      expect(document.activeElement).toBe(toggle());

      toggle()!.click();
      await settle();
      expect(answers()).toEqual(['T-102 is offline.']);
    });
  });
});
