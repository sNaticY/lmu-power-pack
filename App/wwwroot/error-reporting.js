// Local bridge only: no SDK, network, message/URL upload or pre-consent error queue.
(() => {
  let callback = null;
  let enabled = false;
  let seen = new WeakSet();
  let pending = 0;
  const files = new Set(['map.js', 'dialog.js', 'content-editor.js', 'error-reporting.js']);
  const types = new Set(['Error', 'TypeError', 'RangeError', 'ReferenceError', 'SyntaxError',
    'URIError', 'EvalError', 'AggregateError']);

  function frame(url, line, column) {
    try {
      const parsed = new URL(url, window.location.href);
      if (parsed.origin !== window.location.origin || parsed.search || parsed.hash) return null;
      const file = parsed.pathname.slice(1);
      if (!files.has(file) || !Number.isInteger(line) || !Number.isInteger(column)
        || line <= 0 || line > 1000000 || column <= 0 || column > 1000000) return null;
      return { file, line, column };
    } catch { return null; }
  }

  function capture(kind, error, event) {
    if (!enabled || !callback || pending >= 4 || !(error instanceof Error) || seen.has(error)) return;
    try {
      // Stack locations only. Discard function names and the first line (exception text).
      const frames = [];
      for (const entry of String(error.stack ?? '').slice(0, 16384).split('\n').slice(1, 25)) {
        const match = entry.match(/((?:https?|app):\/\/[^\s()]+):(\d+):(\d+)\)?\s*$/);
        const location = match && frame(match[1], Number(match[2]), Number(match[3]));
        if (location) frames.push(location);
        if (frames.length === 12) break;
      }
      if (!frames.length && event) {
        const location = frame(event.filename, event.lineno, event.colno);
        if (location) frames.push(location);
      }
      // Framework-only .NET/interop rejections are owned by the component/host boundary.
      if (!frames.length) return;
      seen.add(error);
      const report = { kind, errorType: types.has(error.name) ? error.name : 'Error', frames };
      pending++;
      try {
        Promise.resolve(callback.invokeMethodAsync('ReportJavaScript', report))
          .catch(() => {}) // Never create another unhandled rejection while reporting one.
          .finally(() => { pending--; });
      } catch { pending--; }
    } catch { /* Reporting must not interfere with the failing application. */ }
  }

  window.addEventListener('error', event => capture('error', event.error, event));
  window.addEventListener('unhandledrejection', event => capture('unhandledrejection', event.reason));
  window.powerPackErrors = {
    connect(reference, allow) { callback = reference; enabled = allow === true; },
    setEnabled(allow) { enabled = allow === true; seen = new WeakSet(); },
    disconnect() { enabled = false; callback = null; },
    // Reached only from the explicitly enabled, isolated test host's verification button.
    testRejection() {
      if (enabled) void Promise.reject(new TypeError('Explicit isolated JavaScript verification.'));
    }
  };
})();
