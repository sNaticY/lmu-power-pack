const bindings = new WeakMap();
const minScale = .4, maxScale = 1.55;
const clampScale = scale => Math.min(maxScale, Math.max(minScale, scale));

export function attach(viewport, world, current) {
  const existing = bindings.get(viewport);
  if (existing?.world === world) {
    const movedFocus = existing.state.current.x !== current.x || existing.state.current.y !== current.y;
    existing.state.current = current;
    existing.refreshObservedNodes();
    if (movedFocus) existing.stopAnimation();
    existing.positionHover();
    return Math.round(existing.state.scale * 100);
  }
  detach(viewport);
  const state = { x: 0, y: 0, scale: 1, drag: null, current, suppressClick: false };
  let animationFrame = null;
  let renderFrame = null;
  let textZoom, compact;
  const stopRendering = () => {
    if (renderFrame !== null) window.cancelAnimationFrame(renderFrame);
    renderFrame = null;
  };
  const stopAnimation = () => {
    if (animationFrame !== null) window.cancelAnimationFrame(animationFrame);
    animationFrame = null;
  };
  const connections = world.querySelector('.connections');
  const positionHover = () => {
    const stage = viewport.closest('.map-stage');
    const card = stage?.querySelector('.hover-card');
    if (!card) return;
    const anchor = [...world.querySelectorAll('[data-hover-anchor]')].find(node => node.dataset.hoverAnchor === card.dataset.hoverAnchor);
    if (!anchor) { card.style.visibility = 'hidden'; return; }
    const position = hoverCardPosition(anchor.getBoundingClientRect(), card.getBoundingClientRect(), stage.getBoundingClientRect());
    card.style.left = `${position.left}px`;
    card.style.top = `${position.top}px`;
    card.style.visibility = 'visible';
  };
  const drawConnections = () => {
    if (!connections || !viewport.clientWidth || !viewport.clientHeight) return;
    const nodes = [...world.querySelectorAll('.event-route')];
    const byId = new Map(nodes.map(node => [node.dataset.eventId, node]));
    connections.setAttribute('viewBox', `0 0 ${world.offsetWidth} ${world.offsetHeight}`);
    connections.replaceChildren();
    for (const to of nodes) for (const id of (to.dataset.prerequisites || '').split(',').filter(Boolean)) {
      const from = byId.get(id);
      if (!from) continue;
      const a = routeAnchorBounds(from, world);
      const b = routeAnchorBounds(to, world);
      let cells = [];
      try { cells = JSON.parse(to.dataset.connectionRoutes || 'null')?.[id] ?? []; } catch { /* Legacy nodes use auto routing. */ }
      const editing = state.connectionEdit?.from === id && state.connectionEdit?.to === to.dataset.eventId;
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      const progressed = from.dataset.routeCompleted === 'true' && to.dataset.routeUnlocked === 'true';
      path.setAttribute('class', `connection${progressed ? ' connection-progressed' : ''}${editing ? ' connection-editing' : ''}`);
      path.setAttribute('data-from', id);
      path.setAttribute('data-to', to.dataset.eventId);
      path.setAttribute('d', connectionFishbonePath(a, b, cells));
      connections.append(path);
      if (editing) cells.forEach((cell, index) => {
        const x = (cell.column + .5) * 112, y = (cell.row + .5) * 112;
        const marker = document.createElementNS('http://www.w3.org/2000/svg', 'circle');
        for (const [key, value] of Object.entries({ cx: x, cy: y, r: 12, class: 'connection-waypoint' })) marker.setAttribute(key, value);
        const label = document.createElementNS('http://www.w3.org/2000/svg', 'text');
        label.setAttribute('x', x); label.setAttribute('y', y); label.setAttribute('class', 'connection-waypoint-label');
        label.textContent = index + 1;
        connections.append(marker); connections.append(label);
      });
    }
  };
  const apply = () => {
    stopRendering();
    world.style.transform = `translate(${state.x}px, ${state.y}px) scale(${state.scale})`;
    const nextTextZoom = Math.min(1, 1 / state.scale), nextCompact = state.scale < .65;
    if (textZoom !== nextTextZoom) {
      textZoom = nextTextZoom;
      world.style.setProperty('--map-text-zoom', textZoom);
    }
    if (compact !== nextCompact) {
      compact = nextCompact;
      viewport.classList.toggle('map-compact', compact);
    }
    const zoomLabel = viewport.closest('.map-stage')?.querySelector('.map-controls span');
    const percent = Math.round(state.scale * 100);
    if (zoomLabel && zoomLabel.textContent !== `${percent}%`) zoomLabel.textContent = `${percent}%`;
    const zoomOut = zoomLabel?.previousElementSibling, zoomIn = zoomLabel?.nextElementSibling;
    if (zoomOut) zoomOut.disabled = state.scale <= minScale;
    if (zoomIn) zoomIn.disabled = state.scale >= maxScale;
    positionHover();
  };
  const scheduleApply = () => {
    if (renderFrame !== null) return;
    renderFrame = window.requestAnimationFrame(() => { renderFrame = null; apply(); });
  };
  const routeBounds = () => {
    const nodes = [...world.querySelectorAll('.event-route')];
    return {
      left: Math.min(...nodes.map(node => node.offsetLeft)),
      right: Math.max(...nodes.map(node => node.offsetLeft + node.offsetWidth)),
      top: Math.min(...nodes.map(node => node.offsetTop)),
      bottom: Math.max(...nodes.map(node => node.offsetTop + node.offsetHeight))
    };
  };
  const visibleRegion = () => {
    const rect = viewport.getBoundingClientRect();
    let top = Math.max(rect.top, 0);
    let bottom = Math.min(rect.bottom, window.innerHeight);
    const action = document.querySelector('.action-card');
    if (action) {
      const card = action.getBoundingClientRect();
      const overlapsX = card.left < rect.right && card.right > rect.left;
      if (overlapsX && card.top < bottom && card.bottom > top) {
        if (card.top <= top) top = Math.max(top, card.bottom);
        else bottom = Math.min(bottom, card.top);
      }
    }
    return { rect, top, bottom, height: bottom - top };
  };
  const center = (point, scale = state.scale, smooth = false, frameOverview = true) => {
    stopAnimation();
    const region = visibleRegion();
    // Keep the start of the route near the left edge instead of filling half
    // the canvas with empty space when the first event is selected.
    const targetX = viewport.clientWidth / 2 - point.x * scale;
    const x = frameOverview ? Math.min(targetX, 40 - 90 * scale) : targetX;
    const visibleCenterY = region.height > 0
      ? (region.top + region.bottom) / 2 - region.rect.top
      : viewport.clientHeight / 2;
    let y = visibleCenterY - point.y * scale;
    const bounds = routeBounds();
    const routeHeight = (bounds.bottom - bounds.top) * scale;
    if (frameOverview && routeHeight + 24 <= region.height) {
      y = visibleCenterY - (bounds.top + bounds.bottom) / 2 * scale;
    }
    if (!smooth || window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) {
      Object.assign(state, { x, y, scale });
      apply();
      return;
    }
    const start = { x: state.x, y: state.y, scale: state.scale };
    let startedAt;
    const tick = timestamp => {
      startedAt ??= timestamp;
      const progress = Math.min(1, (timestamp - startedAt) / 420);
      const eased = 1 - (1 - progress) ** 3;
      state.x = start.x + (x - start.x) * eased;
      state.y = start.y + (y - start.y) * eased;
      state.scale = start.scale + (scale - start.scale) * eased;
      apply();
      animationFrame = progress < 1 ? window.requestAnimationFrame(tick) : null;
    };
    animationFrame = window.requestAnimationFrame(tick);
  };
  const overviewScale = () => {
    const bounds = routeBounds();
    const region = visibleRegion();
    return Math.min(1, clampScale(Math.min(
      (viewport.clientWidth - 80) / (bounds.right - bounds.left),
      (region.height - 28) / (bounds.bottom - bounds.top)
    )));
  };
  const onResize = () => {
    if (!viewport.clientWidth || !viewport.clientHeight) return;
    if (!state.drag) center(state.current, Math.min(state.scale, overviewScale()));
  };
  const onScroll = () => {
    if (!viewport.clientWidth || !viewport.clientHeight) return;
    // Captured scrolls also come from the detail rail and browser focus changes.
    // They must not move the camera, especially before a new selection is rendered.
    positionHover();
  };
  const onDown = e => {
    if (e.button !== 0) return;
    const node = state.editor ? e.target.closest('.event-route') : null;
    if (node && viewport.dataset.prerequisiteEdit === 'true') return;
    if (!node && e.target.closest('button')) return;
    stopAnimation();
    state.drag = { id: e.pointerId, x: e.clientX, y: e.clientY, px: state.x, py: state.y, moved: false,
      node, nx: node?.offsetLeft, ny: node?.offsetTop };
  };
  const onMove = e => {
    const d = state.drag;
    if (!d || d.id !== e.pointerId) return;
    if (!d.moved && Math.hypot(e.clientX - d.x, e.clientY - d.y) > 4) {
      d.moved = true;
      viewport.setPointerCapture(e.pointerId);
      viewport.classList.add('dragging');
    }
    if (d.moved) {
      if (d.node) {
        const position = draggedNodePosition(d.nx, d.ny, e.clientX - d.x, e.clientY - d.y, state.scale, state.gridSize);
        d.node.style.left = `${position.x}px`;
        d.node.style.top = `${position.y}px`;
        drawConnections();
        apply();
      } else {
        state.x = d.px + e.clientX - d.x;
        state.y = d.py + e.clientY - d.y;
        scheduleApply();
      }
    }
  };
  const onUp = e => {
    const d = state.drag;
    if (!d || d.id !== e.pointerId) return;
    if (d.node && d.moved) {
      if (e.type === 'pointercancel') {
        d.node.style.left = `${d.nx}px`; d.node.style.top = `${d.ny}px`;
        drawConnections();
      } else state.editorCallback?.invokeMethodAsync('MoveContentNode', d.node.dataset.eventId,
        parseFloat(d.node.style.left), parseFloat(d.node.style.top)).catch(console.error);
    }
    state.suppressClick = d.moved;
    if (d.moved) setTimeout(() => { state.suppressClick = false; }, 80);
    state.drag = null;
    viewport.classList.remove('dragging');
  };
  const onClick = e => {
    if (state.suppressClick) {
      e.preventDefault(); e.stopPropagation(); state.suppressClick = false;
      return;
    }
    if (!state.editor || !state.connectionEdit || e.target.closest('.event-route')) return;
    e.preventDefault(); e.stopPropagation();
    const rect = viewport.getBoundingClientRect();
    const cell = connectionCellAt(e.clientX, e.clientY, rect, state);
    if (!cell) return;
    state.editorCallback?.invokeMethodAsync('AddConnectionCell', state.connectionEdit.from, state.connectionEdit.to,
      cell.column, cell.row).catch(console.error);
  };
  const onWheel = e => {
    e.preventDefault();
    stopAnimation();
    const factor = e.deltaY < 0 ? 1.1 : 1 / 1.1;
    const next = clampScale(state.scale * factor);
    if (next === state.scale) return;
    const rect = viewport.getBoundingClientRect();
    const cx = e.clientX - rect.left, cy = e.clientY - rect.top;
    state.x = cx - (cx - state.x) * next / state.scale;
    state.y = cy - (cy - state.y) * next / state.scale;
    state.scale = next; scheduleApply();
  };
  const onLostCapture = () => { state.drag = null; viewport.classList.remove('dragging'); };
  viewport.addEventListener('pointerdown', onDown);
  viewport.addEventListener('pointermove', onMove);
  viewport.addEventListener('pointerup', onUp);
  viewport.addEventListener('pointercancel', onUp);
  viewport.addEventListener('lostpointercapture', onLostCapture);
  viewport.addEventListener('click', onClick, true);
  viewport.addEventListener('wheel', onWheel, { passive: false });
  viewport.addEventListener('dragstart', prevent);
  const resizeObserver = new ResizeObserver(drawConnections);
  const observedNodes = new Set();
  const refreshObservedNodes = () => {
    const liveNodes = new Set(world.querySelectorAll('.event-route'));
    for (const node of observedNodes) if (!liveNodes.has(node)) { resizeObserver.unobserve(node); observedNodes.delete(node); }
    for (const node of liveNodes) if (!observedNodes.has(node)) { resizeObserver.observe(node); observedNodes.add(node); }
    drawConnections();
  };
  const mutations = new MutationObserver(records => {
    // Only node-list changes or node connector metadata matter here. Updating
    // the SVG paths below must not trigger another connector redraw.
    const relevant = records.some(record =>
      (record.type === 'childList' && record.target === world &&
        [...record.addedNodes, ...record.removedNodes].some(node => node.nodeType === Node.ELEMENT_NODE && node.matches('.event-route'))) ||
      (record.type === 'childList' && record.target.matches?.('.event-route')) ||
      (record.type === 'attributes' && record.target.matches?.('.event-route')));
    if (relevant) refreshObservedNodes();
  });
  mutations.observe(world, { childList: true, subtree: true, attributes: true, attributeFilter: ['style', 'data-event-id', 'data-prerequisites', 'data-connection-routes', 'data-route-completed', 'data-route-unlocked'] });
  resizeObserver.observe(world);
  refreshObservedNodes();
  center(current, overviewScale());
  viewport.classList.add('map-ready');
  window.addEventListener('resize', onResize);
  window.addEventListener('scroll', onScroll, true);
  bindings.set(viewport, { world, state, stopAnimation, stopRendering, positionHover, resizeObserver, mutations, refreshConnections: drawConnections, refreshObservedNodes, handlers: [
    ['pointerdown', onDown], ['pointermove', onMove], ['pointerup', onUp], ['pointercancel', onUp],
    ['lostpointercapture', onLostCapture], ['click', onClick, true], ['wheel', onWheel], ['dragstart', prevent]
  ], windowHandlers: [
    ['resize', onResize], ['scroll', onScroll, true]
  ], center, apply, visibleRegion, overviewScale });
  return Math.round(state.scale * 100);
}

export function setEditor(viewport, enabled, callback) {
  const binding = bindings.get(viewport);
  if (!binding) return;
  binding.state.editor = enabled;
  binding.state.editorCallback = enabled ? callback : null;
  binding.state.gridSize = binding.world.querySelector('.event-node')?.offsetWidth || 112;
  binding.world.style.setProperty('--editor-grid-size', `${binding.state.gridSize}px`);
  viewport.classList.toggle('content-editing', enabled);
}

export function setConnectionEditor(viewport, edge) {
  const binding = bindings.get(viewport);
  if (!binding) return;
  const previous = binding.state.connectionEdit;
  binding.state.connectionEdit = binding.state.editor ? edge : null;
  if (previous?.from === binding.state.connectionEdit?.from && previous?.to === binding.state.connectionEdit?.to) return;
  viewport.classList.toggle('connection-drawing', !!binding.state.connectionEdit);
  binding.refreshConnections();
}

// Layout coordinates, not transformed screen bounds: camera movement never reroutes an edge.
function routeAnchorBounds(node, world) {
  const anchor = node.querySelector?.('[data-route-anchor]') ?? node;
  let left = 0, top = 0;
  for (let current = anchor; current && current !== world; current = current.offsetParent) {
    left += current.offsetLeft; top += current.offsetTop;
  }
  return { left, top, right: left + anchor.offsetWidth, bottom: top + anchor.offsetHeight };
}

export function connectionPath(a, b, cells = []) {
  const points = connectionPoints(a, b, cells);
  return points.map((point, index) => index === 0 ? `M ${point.x} ${point.y}`
    : points[index - 1].y === point.y ? `H ${point.x}` : `V ${point.y}`).join(' ');
}

export function connectionFishbonePath(a, b, cells = []) {
  const points = [];
  for (const point of connectionPoints(a, b, cells)) {
    const previous = points.at(-1), before = points.at(-2);
    // Auto routes can split a straight line in half; space bones across the
    // whole straight run, while preserving bends and authored reversals.
    if (before && ((before.y === previous.y && previous.y === point.y && (previous.x - before.x) * (point.x - previous.x) > 0)
      || (before.x === previous.x && previous.x === point.x && (previous.y - before.y) * (point.y - previous.y) > 0))) points.pop();
    points.push(point);
  }
  const bones = [];
  const number = value => Math.round(value * 100) / 100;
  const blockLength = 12, thickness = 4, slant = 3, halfGap = 2;
  const blockSpan = blockLength + slant;
  const spacing = blockSpan + thickness / 2;
  for (let i = 1; i < points.length; i++) {
    const from = points[i - 1], to = points[i];
    const length = Math.hypot(to.x - from.x, to.y - from.y);
    if (length < blockSpan + 8) continue;
    const dx = (to.x - from.x) / length, dy = (to.y - from.y) / length;
    const count = Math.max(1, Math.floor((length - 8 + thickness / 2) / spacing));
    for (let j = 0; j < count; j++) {
      // Keep a fixed half-thickness gap between pairs, centering the pattern
      // on each straight run with clearance from nodes and corners.
      const distance = (length - (count - 1) * spacing) / 2 + j * spacing;
      for (const side of [-1, 1]) {
        const corners = [
          [-blockSpan / 2, side * (halfGap + thickness)],
          [-(blockLength - slant) / 2, side * halfGap],
          [blockSpan / 2, side * halfGap],
          [(blockLength - slant) / 2, side * (halfGap + thickness)]
        ];
        bones.push(corners.map(([along, across], index) =>
          `${index === 0 ? 'M' : 'L'} ${number(from.x + dx * (distance + along) - dy * across)} ${number(from.y + dy * (distance + along) + dx * across)}`).join(' ') + ' Z');
      }
    }
  }
  return bones.join(' ');
}

function connectionPoints(a, b, cells) {
  const ac = { x: (a.left + a.right) / 2, y: (a.top + a.bottom) / 2 };
  const bc = { x: (b.left + b.right) / 2, y: (b.top + b.bottom) / 2 };
  const edge = (rect, center, toward) => {
    const horizontal = Math.abs(toward.x - center.x) >= Math.abs(toward.y - center.y);
    return horizontal ? { x: toward.x >= center.x ? rect.right : rect.left, y: center.y, horizontal }
      : { x: center.x, y: toward.y >= center.y ? rect.bottom : rect.top, horizontal };
  };
  if (cells.length === 0) {
    const p1 = edge(a, ac, bc), p2 = edge(b, bc, ac);
    return (p1.horizontal
      ? [p1, { x: (p1.x + p2.x) / 2, y: p1.y }, { x: (p1.x + p2.x) / 2, y: p2.y }, p2]
      : [p1, { x: p1.x, y: (p1.y + p2.y) / 2 }, { x: p2.x, y: (p1.y + p2.y) / 2 }, p2])
      .filter((point, index, route) => index === 0 || point.x !== route[index - 1].x || point.y !== route[index - 1].y);
  }
  const points = cells.map(cell => ({ x: (cell.column + .5) * 112, y: (cell.row + .5) * 112 }));
  const first = edge(a, ac, points[0]), last = edge(b, bc, points.at(-1));
  const route = [first];
  points.forEach((point, index) => {
    const previous = route.at(-1);
    route.push(index === 0 && !first.horizontal ? { x: previous.x, y: point.y } : { x: point.x, y: previous.y }, point);
  });
  const previous = route.at(-1);
  route.push(last.horizontal ? { x: previous.x, y: last.y } : { x: last.x, y: previous.y }, last);
  return route.filter((point, index) => index === 0 || point.x !== route[index - 1].x || point.y !== route[index - 1].y);
}

export function connectionCellAt(clientX, clientY, viewportRect, camera) {
  const column = Math.floor((clientX - viewportRect.left - camera.x) / camera.scale / 112);
  const row = Math.floor((clientY - viewportRect.top - camera.y) / camera.scale / 112);
  return column >= 0 && column <= 89 && row >= 0 && row <= 89 ? { column, row } : null;
}

export function draggedNodePosition(x, y, dx, dy, scale, gridSize = 112) {
  const snap = value => Math.max(0, Math.min(Math.floor(10000 / gridSize), Math.round(value / gridSize))) * gridSize;
  return { x: snap(x + dx / scale), y: snap(y + dy / scale) };
}

// Coordinates are local to the map stage; keep the card readable at viewport edges.
export function hoverCardPosition(anchor, card, bounds) {
  const margin = 12;
  return {
    left: Math.max(margin, Math.min(anchor.right - bounds.left + margin, bounds.width - card.width - margin)),
    top: Math.max(margin, Math.min(anchor.top - bounds.top - card.height - margin, bounds.height - card.height - margin))
  };
}

function prevent(e) { e.preventDefault(); }

export function detach(viewport) {
  const binding = bindings.get(viewport);
  if (!binding) return;
  binding.stopAnimation();
  binding.stopRendering();
  for (const [name, handler, capture] of binding.handlers) viewport.removeEventListener(name, handler, capture ?? false);
  for (const [name, handler, capture] of binding.windowHandlers) window.removeEventListener(name, handler, capture ?? false);
  binding.resizeObserver?.disconnect();
  binding.mutations?.disconnect();
  viewport.classList.remove('dragging');
  bindings.delete(viewport);
}

export function recenter(viewport, world, current) {
  const binding = bindings.get(viewport);
  if (!binding || binding.world !== world) return 100;
  binding.stopAnimation();
  const { state } = binding;
  const region = binding.visibleRegion();
  const cx = viewport.clientWidth / 2;
  const cy = region.height > 0 ? (region.top + region.bottom) / 2 - region.rect.top : viewport.clientHeight / 2;
  state.x = cx - (cx - state.x) / state.scale;
  state.y = cy - (cy - state.y) / state.scale;
  state.scale = 1;
  state.current = current;
  binding.apply();
  binding.center(current, 1, true, false);
  return 100;
}

export function zoom(viewport, world, direction) {
  const binding = bindings.get(viewport);
  if (!binding || binding.world !== world) return 100;
  binding.stopAnimation();
  const { state, apply } = binding;
  const next = clampScale(state.scale + direction * .1);
  if (next === state.scale) return Math.round(next * 100);
  const region = binding.visibleRegion();
  const cx = viewport.clientWidth / 2;
  const cy = region.height > 0 ? (region.top + region.bottom) / 2 - region.rect.top : viewport.clientHeight / 2;
  state.x = cx - (cx - state.x) * next / state.scale;
  state.y = cy - (cy - state.y) * next / state.scale;
  state.scale = next; apply();
  return Math.round(next * 100);
}
