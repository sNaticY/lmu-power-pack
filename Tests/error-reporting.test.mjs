import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { runInNewContext } from 'node:vm';
import test from 'node:test';

const source = await readFile(new URL('../App/wwwroot/error-reporting.js', import.meta.url), 'utf8');

function browser() {
  const listeners = new Map();
  const calls = [];
  const window = {
    location: { href: 'http://localhost/index.html', origin: 'http://localhost' },
    addEventListener(name, handler) { listeners.set(name, handler); }
  };
  runInNewContext(source, { window, URL, Error, Promise });
  const callback = { invokeMethodAsync(name, report) { calls.push(JSON.parse(JSON.stringify({ name, report }))); return Promise.resolve(); } };
  const error = () => {
    const result = new TypeError('private-player C:\\Users\\private-user\\save token=secret');
    result.stack = 'TypeError: private-player\n at privateFunction (http://localhost/map.js:42:9)\n at http://localhost/_framework/blazor.webview.js:10:3';
    return result;
  };
  return { window, calls, callback, error, emit: (name, event) => listeners.get(name)(event) };
}

test('the shipped bridge drops pre-consent history and stops on withdrawal/disconnect', () => {
  const b = browser();
  b.window.powerPackErrors.connect(b.callback, false);
  b.emit('error', { error: b.error() });
  b.window.powerPackErrors.setEnabled(true);
  assert.equal(b.calls.length, 0);
  b.emit('error', { error: b.error() });
  assert.equal(b.calls.length, 1);
  b.window.powerPackErrors.setEnabled(false);
  b.emit('unhandledrejection', { reason: b.error() });
  b.window.powerPackErrors.disconnect();
  b.emit('error', { error: b.error() });
  assert.equal(b.calls.length, 1);
});

test('script errors and rejections send only owned locations and deduplicate the same Error', () => {
  const b = browser();
  b.window.powerPackErrors.connect(b.callback, true);
  const error = b.error();
  b.emit('error', { error });
  b.emit('unhandledrejection', { reason: error });
  assert.deepEqual(b.calls, [{ name: 'ReportJavaScript', report: {
    kind: 'error', errorType: 'TypeError', frames: [{ file: 'map.js', line: 42, column: 9 }]
  } }]);
  b.emit('unhandledrejection', { reason: b.error() });
  assert.equal(b.calls[1].report.kind, 'unhandledrejection');
  assert.doesNotMatch(JSON.stringify(b.calls), /private|token|localhost|blazor/);
});

test('foreign/framework locations and arbitrary rejection values are not uploaded', () => {
  const b = browser();
  b.window.powerPackErrors.connect(b.callback, true);
  for (const location of ['https://foreign.example/map.js:2:3', 'http://localhost/_framework/blazor.webview.js:2:3',
    'file:///C:/Users/private/map.js:2:3', 'http://localhost/map.js?token=secret:2:3']) {
    const error = b.error();
    error.stack = `Error: secret\n at ${location}`;
    b.emit('unhandledrejection', { reason: error });
  }
  b.emit('unhandledrejection', { reason: 'private rejection text' });
  b.emit('error', { target: { src: 'private-image' } });
  assert.equal(b.calls.length, 0);
});

test('a failed reporting bridge does not cause an unhandled rejection', async () => {
  const b = browser();
  b.window.powerPackErrors.connect({ invokeMethodAsync() { return Promise.reject(new Error('bridge closed')); } }, true);
  b.emit('error', { error: b.error() });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(b.calls.length, 0);
});
