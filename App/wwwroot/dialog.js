export function focusModal(dialog) {
  const focusable = () => [...dialog.querySelectorAll('button:not(:disabled), input:not(:disabled), textarea:not(:disabled), select:not(:disabled), [tabindex="0"]')]
    .filter(element => element.getClientRects().length > 0);
  dialog.addEventListener('keydown', event => {
    if (event.key !== 'Tab') return;
    const elements = focusable();
    const first = elements[0], last = elements.at(-1);
    if (!first) { event.preventDefault(); dialog.focus(); return; }
    if (event.shiftKey && (document.activeElement === first || document.activeElement === dialog)) {
      event.preventDefault(); last.focus();
    } else if (!event.shiftKey && document.activeElement === last) {
      event.preventDefault(); first.focus();
    }
  });
  (focusable()[0] ?? dialog).focus({ preventScroll: true });
}

export function focusById(id) {
  document.getElementById(id)?.focus({ preventScroll: true });
}
