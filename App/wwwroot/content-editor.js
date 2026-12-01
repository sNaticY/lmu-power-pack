let shortcut;
export function install(callback) {
  dispose();
  shortcut = e => {
    if (!e.ctrlKey || e.altKey || e.shiftKey || e.key.toLowerCase() !== 'e' || e.repeat) return;
    e.preventDefault();
    callback.invokeMethodAsync('ToggleContentEditor').catch(console.error);
  };
  document.addEventListener('keydown', shortcut);
}
export function dispose() {
  if (shortcut) document.removeEventListener('keydown', shortcut);
  shortcut = null;
}
