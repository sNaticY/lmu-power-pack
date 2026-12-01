import {readFileSync} from 'node:fs';
import vm from 'node:vm';
import test from 'node:test';
import assert from 'node:assert/strict';

const source = '(' + readFileSync(new URL('context.js', import.meta.url), 'utf8') + ')';
function ui() {
  const values = new Map([['lmu.event.metadata', '{"existing":true}']]);
  const reports = [];
  const context = vm.createContext({window: {},
    location: {origin: 'http://127.0.0.1:6397', pathname: '/start/index.html', hash: '#/main-menu/home', href: 'game-menu'},
    document: {readyState: 'complete', querySelectorAll: () => []}, navigator: {userAgent: 'cohtml'},
    sessionStorage: {getItem: key => values.get(key) ?? null,
      setItem: (key, value) => values.set(key, value), removeItem: key => values.delete(key)},
    fetch: (_url, options) => {reports.push(JSON.parse(options.body)); return Promise.resolve();}});
  const command = vm.runInContext(source, context);
  return {context, values, run: (op, nonce = 'a'.repeat(32)) => {
    command(op, 12345, 'c'.repeat(32), nonce,
      btoa(JSON.stringify({settings: {tires: {}, damageMultiplier: 100}}))); return reports.at(-1);
  }};
}
test('repeated preparation restores the exact preexisting context, then supports a new transaction', () => {
  const view = ui();
  assert.equal(view.run(2).prepared, true);
  assert.equal(view.run(1).transactionOwner, 'a'.repeat(32));
  assert.equal(view.run(2).prepared, true);
  assert.equal(view.run(3).restored, true);
  assert.equal(view.values.has('lm.event.mode'), false);
  assert.equal(view.values.get('lmu.event.metadata'), '{"existing":true}');
  assert.equal(view.run(2, 'b'.repeat(32)).prepared, true);
});
test('does not overwrite a different owner or player/UI changes', () => {
  const view = ui();
  view.run(2);
  assert.match(view.run(2, 'b'.repeat(32)).error, /Another context transaction/);
  view.values.set('lm.event.mode', 'championship');
  assert.match(view.run(3).error, /refusing to overwrite/);
  assert.equal(view.values.get('lm.event.mode'), 'championship');
});
test('commit releases rollback ownership, without removing prepared event mode', () => {
  const view = ui();
  view.run(2);
  assert.equal(view.run(4).committed, true);
  assert.equal(view.run(1).transactionPending, false);
  assert.equal(view.values.get('lm.event.mode'), 'quick-race');
  // Official main-menu loader clears event mode after exiting a weekend.
  view.values.delete('lm.event.mode');
  assert.equal(view.run(2, 'b'.repeat(32)).prepared, true);
});
test('no mutation in event/monitor route, external browser, or another event mode', () => {
  const view = ui();
  view.context.location.hash = '#/event';
  assert.match(view.run(2).error, /idle menu route/);
  assert.equal(view.values.has('lm.event.mode'), false);
  view.context.location.hash = '#/main-menu/home';
  view.context.navigator.userAgent = 'external';
  assert.match(view.run(2).error, /not ready/);
  view.context.navigator.userAgent = 'cohtml';
  view.values.set('lm.event.mode', 'co-op');
  assert.match(view.run(2).error, /another event mode/);
});
test('returns an idle menu page to home without disturbing a pending transaction', () => {
  const view = ui();
  view.context.location.hash = '#/main-menu/settings';
  assert.equal(view.run(5).homeRequested, true);
  assert.equal(view.context.location.hash, '#/main-menu/home');
  view.run(2);
  assert.match(view.run(5).error, /transaction is pending/);
  view.context.location.hash = '#/event/monitor';
  assert.match(view.run(5).error, /idle menu route/);
});
