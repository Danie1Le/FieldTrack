import { DecimalPipe, JsonPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Component, ElementRef, effect, inject, signal, viewChild } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { BROWSER_DEMO, browserDemoLinks } from '../browser-demo';
import { problemsOf } from '../problems';

/** One tool call of the agent, as `POST /ask` reports it. */
export interface ToolCall {
  name: string;
  arguments: unknown;
  ok: boolean;
  error: string | null;
  durationMs: number;
}

/** One message of the conversation; an answer carries the tool calls the agent made to reach it. */
interface Message {
  role: 'User' | 'Assistant';
  content: string;
  toolCalls?: ToolCall[];
}

/** What `GET /ask/status` reports: whether Ask is on, and the API's limits on a conversation. */
interface AskStatus {
  enabled: boolean;
  maxMessages: number;
  maxMessageLength: number;
}

/**
 * The API's limits (AskRequest.MaxMessages, AskMessage.MaxLength), used only when the status lacks a usable one, so a
 * conversation is never sent unlimited.
 */
const fallbackLimits = { maxMessages: 20, maxMessageLength: 4000 };

/** `value` when it is a positive whole number, otherwise `fallback`. */
function limit(value: unknown, fallback: number): number {
  return Number.isInteger(value) && (value as number) > 0 ? (value as number) : fallback;
}

/** Why a question got no answer, in plain words, by the status `POST /ask` answered with. */
function failureOf(error: unknown): string {
  switch (error instanceof HttpErrorResponse ? error.status : 0) {
    case 422:
      return 'The agent used all the tool calls it is allowed for one question without finding an answer. Try a narrower question.';
    case 504:
      return 'The agent ran out of time before it found an answer. Try a narrower question.';
    case 429:
      return 'You have asked too many questions this minute. Wait a minute, then ask again.';
    case 502:
      return 'The model or its tools cannot be reached right now. Try again later.';
    case 404:
      return 'Ask has been turned off on this server.';
    case 400:
      return problemsOf(error, 'The question could not be sent.').join(' ');
    default:
      return 'The question could not be answered. Try again.';
  }
}

/**
 * Ask FieldTrack (spec #182): a side panel on the Control room where a user asks the agent about the fleet and sees its
 * answer with the tool calls it made. Shown only when `GET /ask/status` says Ask is on. The conversation lives in this
 * component only, so it ends with the browser tab (or on leaving the Control room); the server keeps none of it.
 */
@Component({
  selector: 'app-ask-panel',
  imports: [DecimalPipe, JsonPipe],
  templateUrl: './ask-panel.html',
  styleUrl: './ask-panel.css',
})
export class AskPanel {
  private readonly http = inject(HttpClient);
  /** The Browser demo runs no model: Ask opens a notice instead (ADR 0008), never canned answers. */
  protected readonly browserDemo = inject(BROWSER_DEMO) !== null;
  protected readonly links = browserDemoLinks;

  /** Null until the status says Ask is on, so a stack without a model never shows the panel. */
  protected readonly status = signal<AskStatus | null>(null);
  protected readonly open = signal(false);
  protected readonly messages = signal<Message[]>([]);
  protected readonly draft = signal('');
  protected readonly working = signal(false);
  /** Why the last question got no answer. */
  protected readonly failure = signal<string | null>(null);

  private readonly toggle = viewChild<ElementRef<HTMLButtonElement>>('toggle');
  private readonly question = viewChild<ElementRef<HTMLTextAreaElement>>('question');

  constructor() {
    if (this.browserDemo) {
      this.status.set({ enabled: true, ...fallbackLimits });
    } else {
      void this.loadStatus();
    }
    // The question field exists only while the panel is open: focus it as the panel opens.
    effect(() => this.question()?.nativeElement.focus());
  }

  protected close(): void {
    this.open.set(false);
    this.toggle()?.nativeElement.focus();
  }

  /** Enter sends the question, except the one that picks characters in an input method (IME). */
  protected enter(event: Event): void {
    // Key code 229 marks a key the input method uses. `isComposing` does not do: in Safari it is already false here.
    if ((event as KeyboardEvent).keyCode !== 229) {
      event.preventDefault();
      void this.send();
    }
  }

  protected async send(): Promise<void> {
    const question = this.draft().trim();
    const status = this.status();
    if (!question || !status || this.working()) {
      return;
    }

    const before = this.messages();
    const asked: Message[] = [...before, { role: 'User', content: question }];
    this.messages.set(asked);
    this.draft.set('');
    this.failure.set(null);
    this.working.set(true);
    try {
      // The newest messages within the API's limits, so a long conversation can still go on.
      const conversation = asked
        .slice(-status.maxMessages)
        .map(({ role, content }) => ({ role, content: content.slice(0, status.maxMessageLength) }));
      const reply = await firstValueFrom(this.http.post<{ answer: string; toolCalls: ToolCall[] }>('/api/ask', { messages: conversation }));
      // An empty answer (the model only reasoned) must never join the conversation: the API refuses empty messages.
      if (!reply.answer.trim()) {
        this.giveBack(before, question, 'The agent gave no answer. Try rephrasing the question.');
      } else {
        this.messages.update((held) => [...held, { role: 'Assistant', content: reply.answer, toolCalls: reply.toolCalls }]);
      }
    } catch (error) {
      this.giveBack(before, question, failureOf(error));
    } finally {
      this.working.set(false);
    }
  }

  /** Drops the unanswered question and takes it back into the field (unless the user has typed something new), so asking again is one keypress. */
  private giveBack(before: Message[], question: string, why: string): void {
    this.messages.set(before);
    if (!this.draft().trim()) {
      this.draft.set(question);
    }
    this.failure.set(why);
  }

  private async loadStatus(): Promise<void> {
    try {
      const status = await firstValueFrom(this.http.get<Partial<Record<keyof AskStatus, unknown>>>('/api/ask/status'));
      this.status.set(
        status.enabled === true
          ? {
              enabled: true,
              maxMessages: limit(status.maxMessages, fallbackLimits.maxMessages),
              maxMessageLength: limit(status.maxMessageLength, fallbackLimits.maxMessageLength),
            }
          : null,
      );
    } catch {
      // Ask is an extra: if its status cannot be read, the Control room works without it.
    }
  }
}
