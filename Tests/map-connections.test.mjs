import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

// Exercise the shipped connector renderer without adding a browser/test dependency.
const source = await readFile(new URL('../App/wwwroot/map.js', import.meta.url), 'utf8');
const { attach, detach, recenter, zoom, hoverCardPosition, draggedNodePosition, connectionPath, connectionFishbonePath, connectionCellAt } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

test('shipped squares mark only the overall event as the external connection anchor', async () => {
  const square = await readFile(new URL('../App/Components/CareerMapSquare.razor', import.meta.url), 'utf8');
  assert.ok(square.includes('data-route-anchor="@(Round is null ? "true" : null)"'));
});

test('route unlock uses career requirements independently of car and DLC appearance', async () => {
  const app = await readFile(new URL('../App/App.razor', import.meta.url), 'utf8');
  assert.match(app, /data-route-unlocked="@\(mapEvent\.MapRequirementsMet \? "true" : "false"\)"/);
});

test('authored series badges are distinct and single-race logos exist', async () => {
  const content = JSON.parse(await readFile(new URL('../App/Content/careers.json', import.meta.url), 'utf8'));
  const series = content.events.filter(event => event.type === 'Championship');
  const singles = content.events.filter(event => event.type === 'Single');
  const sprite = await readFile(new URL('../App/wwwroot/assets/series-badges.svg', import.meta.url), 'utf8');
  const artwork = new Map(Array.from(sprite.matchAll(/<symbol id="([^"]+)" viewBox="0 0 48 48">([\s\S]*?)<\/symbol>/g),
    ([, key, outline]) => [key, outline.trim()]));
  assert.equal(new Set(series.map(event => event.id)).size, series.length);
  assert.equal(new Set(series.map(event => event.logo)).size, series.length);
  const singleLogos = new Set(singles.map(event => event.logo));
  for (const { id, logo } of series) {
    assert.ok(artwork.get(logo), `${id} references missing series artwork ${logo}`);
    assert.ok(!singleLogos.has(logo), `${id} reuses a single-race logo`);
  }
  assert.equal(new Set(series.map(event => artwork.get(event.logo))).size, series.length);
  const compactMarks = singles.map(({ logo }) =>
    logo.startsWith('race-') ? `race-badges/${logo}.png` : `event-logos/${logo}-compact-v3.png`);
  for (const file of new Set(compactMarks)) {
    assert.ok((await readFile(new URL(`../App/wwwroot/assets/${file}`, import.meta.url))).length > 0);
  }
});

test('custom connections visit ordered cell centers and map clicks account for pan and zoom', () => {
  const a = { left: 0, right: 112, top: 0, bottom: 112 };
  const b = { left: 448, right: 560, top: 0, bottom: 112 };
  assert.equal(connectionPath(a, b, [{ column: 1, row: 0 }, { column: 1, row: 2 }, { column: 4, row: 2 }]),
    'M 112 56 H 168 V 280 H 504 V 112');
  const viewport = { left: 25, top: 80 };
  assert.deepEqual(connectionCellAt(25 + 100 + 280 * .65, 80 - 50 + 392 * .65, viewport,
    { x: 100, y: -50, scale: .65 }), { column: 2, row: 3 });
  assert.deepEqual(connectionCellAt(25 - 200 + 280 * 1.55, 80 + 75 + 392 * 1.55, viewport,
    { x: -200, y: 75, scale: 1.55 }), { column: 2, row: 3 });
  assert.equal(connectionCellAt(0, 0, viewport, { x: 0, y: 0, scale: 1 }), null);
});

test('fishbone dashes point from prerequisite to dependent even to the left, upwards and around authored bends', () => {
  const a = { left: 0, right: 112, top: 0, bottom: 112 };
  const right = { left: 448, right: 560, top: 0, bottom: 112 };
  const below = { left: 0, right: 112, top: 448, bottom: 560 };
  const bones = path => [...path.matchAll(/M ([-\d.]+) ([-\d.]+) L ([-\d.]+) ([-\d.]+) L ([-\d.]+) ([-\d.]+) L ([-\d.]+) ([-\d.]+) Z/g)]
    .map(match => match.slice(1).map(Number));
  const leftward = bones(connectionFishbonePath(right, a));
  assert.ok(leftward.length > 2 && leftward.length % 2 === 0);
  assert.ok(leftward.every(([, , backX, , frontX, , outerFrontX]) => frontX < backX && frontX < outerFrontX && frontX > a.right));
  assert.equal(leftward[0][5] + leftward[1][5], a.top + a.bottom, 'paired blocks mirror across the route axis');
  assert.equal(Math.abs(leftward[0][4] - leftward[2][0]), Math.abs(leftward[0][1] - leftward[0][3]) / 2,
    'the gap between adjacent pairs is half the block thickness');
  const upward = bones(connectionFishbonePath(below, a));
  assert.ok(upward.length > 1);
  assert.ok(upward.every(([, , , backY, , frontY, , outerFrontY]) => frontY < backY && frontY < outerFrontY && frontY > a.bottom));
  const routed = bones(connectionFishbonePath(a, right, [{ column: 1, row: 0 }, { column: 1, row: 2 }, { column: 4, row: 2 }]));
  assert.ok(routed.some(([, , backX, backY, frontX, frontY]) => frontX > backX && frontY === backY), 'rightward legs');
  assert.ok(routed.some(([, , backX, backY, frontX, frontY]) => frontY > backY && frontX === backX), 'downward leg');
  assert.ok(routed.some(([, , backX, backY, frontX, frontY]) => frontY < backY && frontX === backX), 'upward final leg');
});

test('editor dragging snaps world coordinates to node-sized cells regardless of zoom', () => {
  assert.deepEqual(draggedNodePosition(90, 205, 65, 130, .65), { x: 224, y: 448 });
  assert.deepEqual(draggedNodePosition(90, 205, 155, -155, 1.55), { x: 224, y: 112 });
  assert.deepEqual(draggedNodePosition(90, 205, -900, 90000, 1), { x: 0, y: 9968 });
  assert.deepEqual(draggedNodePosition(112, 224, 55, -55, 1), { x: 112, y: 224 });
  assert.deepEqual(draggedNodePosition(112, 224, 57, -57, 1), { x: 224, y: 112 });
  assert.deepEqual(draggedNodePosition(0, 0, 150, 260, 1, 100), { x: 200, y: 300 });
});

test('map route states refresh and manual recentering animates without moving on selection', () => {
  const originalGlobals = Object.fromEntries(
    ['document', 'window', 'ResizeObserver', 'MutationObserver', 'Node'].map(key => [key, globalThis[key]]));
  let onMutation;
  let frameId = 0;
  let reducedMotion = false;
  const frames = new Map();
  const runFrame = timestamp => {
    const pending = [...frames.values()];
    frames.clear();
    for (const tick of pending) tick(timestamp);
  };
  const paths = [];
  const observer = class { observe() {} unobserve() {} disconnect() {} };
  const connections = { setAttribute() {}, replaceChildren() { paths.length = 0; }, append(path) { paths.push(path); } };
  const makeNode = (id, prerequisites, completed, unlocked, index) => ({
    dataset: { eventId: id, prerequisites, routeCompleted: String(completed), routeUnlocked: String(unlocked) },
    offsetLeft: index * 150, offsetTop: 100, offsetWidth: 112, offsetHeight: 112,
    getBoundingClientRect() { throw new Error('camera updates must not measure every transformed node'); },
    matches(selector) { return selector === '.event-route'; }
  });
  // Same branch structure and initial states as the offline UI preview.
  const nodes = [
    makeNode('rookie', '', true, true, 0),
    makeNode('mid', 'rookie', true, true, 1),
    makeNode('advanced', 'mid', false, true, 2),
    makeNode('dlc-sprint', 'rookie', false, false, 3),
    makeNode('merge', 'mid,dlc-sprint', false, true, 4),
    makeNode('championship', 'advanced', false, false, 5),
    makeNode('star-gate', 'championship', false, false, 6)
  ];
  // A championship is one route endpoint, even though its group contains four squares.
  nodes[5].offsetWidth = 448;
  nodes[5].querySelector = () => ({ offsetLeft: 0, offsetTop: 0, offsetWidth: 112, offsetHeight: 112, offsetParent: nodes[5] });
  const rect = { left: 0, right: 1280, top: 0, bottom: 600 };
  const world = {
    style: { setProperty(name, value) { this[name] = value; } }, offsetWidth: 1280, offsetHeight: 600,
    querySelector: () => connections, querySelectorAll: () => nodes,
    getBoundingClientRect: () => { throw new Error('connector geometry must not read transformed screen bounds'); }
  };
  const handlers = new Map();
  const windowHandlers = new Map();
  const classes = new Set();
  const viewport = {
    clientWidth: 1280, clientHeight: 600, closest: () => null,
    classList: { add(name) { classes.add(name); }, remove(name) { classes.delete(name); }, toggle() {} }, addEventListener(name, handler) { handlers.set(name, handler); }, removeEventListener() {},
    setPointerCapture() {},
    getBoundingClientRect: () => rect
  };
  const goldIndices = () => paths.flatMap((path, i) => path.class === 'connection connection-progressed' ? [i] : []);
  try {
    globalThis.document = {
      querySelector: () => null,
      createElementNS: () => ({ setAttribute(key, value) { this[key] = value; } })
    };
    globalThis.window = {
      innerHeight: 900, addEventListener(name, handler) { windowHandlers.set(name, handler); }, removeEventListener() {},
      matchMedia: () => ({ matches: reducedMotion }),
      requestAnimationFrame(tick) { frames.set(++frameId, tick); return frameId; },
      cancelAnimationFrame(id) { frames.delete(id); }
    };
    globalThis.ResizeObserver = observer;
    globalThis.MutationObserver = class extends observer { constructor(callback) { super(); onMutation = callback; } };
    globalThis.Node = { ELEMENT_NODE: 1 };

    attach(viewport, world, { x: 356, y: 156 });
    assert.ok(classes.has('map-ready'));
    const retainedTransform = world.style.transform;
    viewport.clientWidth = 0;
    onMutation([{ type: 'attributes', target: nodes[0], attributeName: 'data-route-unlocked' }]);
    assert.equal(paths.length, 7, 'hiding the map does not replace routes with zero-sized geometry');
    viewport.clientWidth = 1280;
    attach(viewport, world, { x: 356, y: 156 });
    assert.equal(world.style.transform, retainedTransform, 'showing an existing map preserves its view');
    assert.equal(paths.length, 7);
    assert.equal(paths[5].d, connectionFishbonePath({ left: 300, top: 100, right: 412, bottom: 212 },
      { left: 750, top: 100, right: 862, bottom: 212 }), 'external route enters the overall square, not a round');
    assert.equal(paths[6].d, connectionFishbonePath({ left: 750, top: 100, right: 862, bottom: 212 },
      { left: 900, top: 100, right: 1012, bottom: 212 }), 'outgoing routes also leave the overall square, not the last round');
    assert.deepEqual(goldIndices(), [0, 1, 3]); // rookie→mid, mid→advanced, mid→merge

    nodes[1].dataset.connectionRoutes = JSON.stringify({ rookie: [{ column: 1, row: 3 }, { column: 2, row: 3 }] });
    onMutation([{ type: 'attributes', target: nodes[1], attributeName: 'data-connection-routes' }]);
    const stablePaths = paths.map(path => path.d);
    handlers.get('pointerdown')({ button: 0, target: { closest: () => null }, pointerId: 1, clientX: 100, clientY: 100 });
    handlers.get('pointermove')({ pointerId: 1, clientX: 237.5, clientY: 166.25 });
    handlers.get('pointerup')({ pointerId: 1 });
    zoom(viewport, world, -1);
    attach(viewport, world, { x: 356, y: 156 });
    assert.deepEqual(paths.map(path => path.d), stablePaths, 'automatic and authored paths stay fixed through pan, fractional zoom and redraw');

    nodes[3].dataset.routeUnlocked = 'true';
    onMutation([{ type: 'attributes', target: nodes[3], attributeName: 'data-route-unlocked' }]);
    assert.deepEqual(goldIndices(), [0, 1, 2, 3]);

    nodes[1].dataset.routeCompleted = 'false';
    onMutation([{ type: 'attributes', target: nodes[1], attributeName: 'data-route-completed' }]);
    assert.deepEqual(goldIndices(), [0, 2]);
    assert.ok(paths.every(path => path.d.startsWith('M ')), 'route geometry remains present');

    const initialTransform = world.style.transform;
    const selected = { x: 1100, y: 156 };
    attach(viewport, world, selected);
    assert.equal(world.style.transform, initialTransform, 'clicking another node does not pan or zoom');
    assert.equal(frames.size, 0);

    // Scrolling the detail rail (including a browser focus/scroll adjustment)
    // can arrive before Blazor updates the map's previous selection.
    attach(viewport, world, { x: 356, y: 1500 });
    windowHandlers.get('scroll')({ target: { className: 'event-detail' } });
    assert.equal(world.style.transform, initialTransform, 'unrelated scrolling must not jump to an off-screen previous selection');
    attach(viewport, world, selected);

    assert.equal(recenter(viewport, world, selected), 100);
    assert.ok(world.style.transform.endsWith('scale(1)'), 'manual recenter first resets zoom to 100%');
    const resetTransform = world.style.transform;
    runFrame(0);
    assert.equal(world.style.transform, resetTransform, 'panning begins from the camera after the zoom reset');
    runFrame(210);
    const halfwayTransform = world.style.transform;
    assert.notEqual(halfwayTransform, initialTransform, 'camera moves during tween');
    runFrame(420);
    assert.notEqual(world.style.transform, halfwayTransform, 'camera reaches a distinct final position');
    assert.equal(world.style.transform, 'translate(-460px, 144px) scale(1)', 'selected square is centered at 100%');
    assert.equal(frames.size, 0, 'tween finishes');

    recenter(viewport, world, { x: 200, y: 156 });
    runFrame(500);
    runFrame(600);
    const interruptedTransform = world.style.transform;
    attach(viewport, world, { x: 900, y: 156 });
    assert.equal(frames.size, 0, 'selection cancels in-flight recenter');
    assert.equal(world.style.transform, interruptedTransform, 'selection does not jump after cancelling');

    recenter(viewport, world, selected);
    zoom(viewport, world, -1);
    assert.equal(frames.size, 0, 'manual zoom cancels the tween');

    for (let i = 0; i < 20; i++) zoom(viewport, world, -1);
    assert.equal(zoom(viewport, world, -1), 40, 'button zoom stops at 40%');
    handlers.get('wheel')({ preventDefault() {}, deltaY: 1, clientX: 300, clientY: 200 });
    assert.ok(world.style.transform.endsWith('scale(0.4)'), 'wheel zoom uses the same limit');
    const beforeWheel = world.style.transform;
    for (let i = 0; i < 8; i++) handlers.get('wheel')({ preventDefault() {}, deltaY: -1, clientX: 300, clientY: 200 });
    assert.equal(frames.size, 1, 'a burst of wheel input schedules one render');
    assert.equal(world.style.transform, beforeWheel, 'wheel input waits for the display frame');
    runFrame(700);
    assert.notEqual(world.style.transform, beforeWheel, 'the scheduled render applies the accumulated zoom');
    for (let i = 0; i < 20; i++) zoom(viewport, world, 1);
    assert.equal(world.style['--map-text-zoom'], 1 / 1.55, 'enlarging the map keeps title text at its normal screen size');

    reducedMotion = true;
    recenter(viewport, world, { x: 56, y: 156 });
    assert.equal(frames.size, 0, 'reduced motion uses immediate positioning');
    assert.equal(world.style.transform, 'translate(584px, 144px) scale(1)', 'even the leftmost node is centered at 100%');
    reducedMotion = false;
    recenter(viewport, world, selected);
    detach(viewport);
    assert.equal(frames.size, 0, 'detaching the map cancels outstanding frames');
    viewport.clientWidth = 320;
    assert.equal(attach(viewport, world, { x: 56, y: 156 }), 40, 'initial overview fitting also stops at 40%');
    windowHandlers.get('resize')();
    assert.ok(world.style.transform.endsWith('scale(0.4)'), 'resizing cannot bypass the 40% limit');
  } finally {
    detach(viewport);
    for (const [key, value] of Object.entries(originalGlobals)) {
      if (value === undefined) delete globalThis[key];
      else globalThis[key] = value;
    }
  }
});

test('hover cards follow the particular square above-right and stay inside map edges', () => {
  const bounds = { left: 100, top: 80, width: 1200, height: 900 };
  const card = { width: 300, height: 220 };
  const first = hoverCardPosition({ right: 400, top: 500 }, card, bounds);
  assert.deepEqual(first, { left: 312, top: 188 });
  const second = hoverCardPosition({ right: 512, top: 620 }, card, bounds);
  assert.deepEqual(second, { left: 424, top: 308 });
  assert.deepEqual(hoverCardPosition({ right: 1290, top: 100 }, card, bounds), { left: 888, top: 12 });
  assert.deepEqual(hoverCardPosition({ right: 110, top: 100 }, { width: 2000, height: 2000 }, bounds), { left: 12, top: 12 });
});
