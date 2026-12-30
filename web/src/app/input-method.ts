/**
 * Whether an input method (IME) is using this key, to pick or drop the characters it is composing, so the page must not
 * act on it. The browser marks such a key with key code 229. `isComposing` does not do: Safari ends the composition
 * before it sends the key, so there it is already false.
 */
export function usedByInputMethod(key: Event): boolean {
  return (key as KeyboardEvent).keyCode === 229;
}
