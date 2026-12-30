import { Component, DestroyRef, ElementRef, Injector, afterNextRender, inject, input, output, signal, viewChild } from '@angular/core';
import { focusFirst, placesNear } from '../keep-focus';

/**
 * A button for a destructive action that asks first, in the page (#40): a first click shows what will happen and a
 * "Yes, …" button; only that one emits `confirmed`. Keyboard focus goes to the question and back to the button, or near
 * it when the action takes the button off the page.
 */
@Component({
  selector: 'app-confirm-action',
  template: `
    @if (asking()) {
      <!-- The question takes focus, not "Yes": Enter held down on the button would press that too. -->
      <span #step class="ask" role="group" tabindex="-1" [attr.aria-label]="question()" (keydown.escape)="ask(false)">
        <span>{{ question() }}</span>
        <button type="button" class="btn yes" [disabled]="disabled()" (click)="ask(false); confirmed.emit()">
          Yes, {{ label().toLowerCase() }}
        </button>
        <button type="button" class="btn" (click)="ask(false)">Cancel</button>
      </span>
    } @else {
      <!-- aria-disabled, as a disabled button cannot hold focus while the action runs. -->
      <button #step type="button" class="btn" [attr.aria-disabled]="disabled() || null" (click)="disabled() || ask(true)">{{ label() }}</button>
    }
  `,
  styles: `
    .ask { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; max-width: 18rem; margin: 6px 0 0 auto; white-space: normal; text-align: left; }
    .yes { color: var(--alert); border-color: var(--alert); }
  `,
})
export class ConfirmAction {
  /** What the button does, such as Delete or Detach. */
  readonly label = input.required<string>();
  /** What will happen, asked before it does. */
  readonly question = input.required<string>();
  readonly disabled = input(false);
  readonly confirmed = output<void>();
  protected readonly asking = signal(false);

  private readonly host: HTMLElement = inject(ElementRef).nativeElement;
  private readonly injector = inject(Injector);
  /** The question while asking, else the button. */
  private readonly step = viewChild.required<ElementRef<HTMLElement>>('step');
  private places: ReturnType<typeof placesNear> = [];

  constructor() {
    // After the redraw that takes this off the page.
    inject(DestroyRef).onDestroy(() => queueMicrotask(() => focusFirst(this.places)));
  }

  protected ask(asking: boolean): void {
    this.places = placesNear(this.host);
    this.asking.set(asking);
    afterNextRender(() => this.step().nativeElement.focus(), { injector: this.injector });
  }
}
