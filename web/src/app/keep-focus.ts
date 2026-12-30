/**
 * Where keyboard focus can go when `control` leaves the page, nearest first: its row, the row after it, the row before
 * it, its section. Read it before the change, while the row still has neighbours.
 */
export function placesNear(control: Element): (Element | null | undefined)[] {
  const row = control.closest('tr, li');
  return [row, row?.nextElementSibling, row?.previousElementSibling, control.closest('section, [role=region]')];
}

/**
 * Gives keyboard focus to the first of `places` still on the page, once `had`, the control that had it, is gone or has
 * lost it by moving. Focus that is anywhere else stays there: the user moved it. `scroll` shows another control that
 * gets it; leave it off for a change the user did not make, as they may have scrolled away.
 */
export function focusFirst(places: readonly (Element | null | undefined)[], had?: Element, scroll = false): void {
  const place = places.find((p) => p?.isConnected) as HTMLElement | undefined;
  if (!place || document.activeElement !== document.body) {
    return;
  }

  const control = place.tabIndex >= 0;
  if (!control) {
    // A row or a section takes focus from code only, so Tab goes on from there.
    place.tabIndex = -1;
  }
  place.focus({ preventScroll: !scroll || !control || place === had });
}
