import {
  canvasGraph, cardBounds, descendants, editNodes, extent, hitTest, intersection, removeNodes, sceneFrom,
  selectionIn, worldPoint, zoomAt,
} from './canvas-model.mjs';
import { createCanvasRenderer } from './canvas-render.mjs';

const ownId = () => crypto.randomUUID();
const distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
const rectangle = (a, b) => ({ x: Math.min(a.x, b.x), y: Math.min(a.y, b.y), width: Math.abs(a.x - b.x), height: Math.abs(a.y - b.y) });
const rounded = (value) => Math.round(value * 10) / 10;
const editableTarget = (target) => target instanceof Element && !!target.closest('input, textarea, select, [contenteditable=true]');

export function createCanvasEditor({ surface, gpuLayer, lineLayer, textLayer, text, canEdit, onChange, onSelection, onAdd, onEdit }) {
  const renderer = createCanvasRenderer(surface, lineLayer, gpuLayer, textLayer);
  const undoStack = [], redoStack = [];
  let graph = canvasGraph();
  let tasks = [], selected = [], assetMap = new Map(), context = null;
  let scene = sceneFrom(graph, tasks);
  let gesture, transientView, preview, box;
  let space = false;

  function announce() {
    onSelection(selected.map((id) => scene.nodes.get(id)).filter(Boolean), undoStack.length > 0, redoStack.length > 0);
  }

  function draw() {
    renderer.invalidate({ scene, viewport: transientView ?? graph.viewport, edges: graph.edgeFilter,
      selected, box, assetMap, text, preview });
  }

  function clearGesture() {
    gesture = transientView = preview = box = null;
    delete surface.dataset.mode;
  }

  function rebuild() {
    scene = sceneFrom(graph, tasks);
    selected = selected.filter((id) => scene.visibleIds.has(id));
    announce();
    draw();
  }

  function choose(ids) {
    selected = [...new Set(ids)].filter((id) => scene.visibleIds.has(id));
    announce();
    draw();
  }

  function commit(next, history = true) {
    if (next === graph) return;
    if (history) {
      undoStack.push(graph);
      if (undoStack.length > 60) undoStack.shift();
      redoStack.length = 0;
    }
    const changeScene = next.nodes !== graph.nodes || next.hiddenOutputIds !== graph.hiddenOutputIds;
    graph = next;
    if (changeScene) rebuild();
    else {
      if (history) announce();
      draw();
    }
    onChange(graph);
  }

  function historyStep(from, to) {
    if (!canEdit() || !from.length) return;
    to.push(graph);
    const previous = from.pop();
    commit(previous, false);
  }

  function bind(key, nextGraph, assets) {
    clearGesture();
    if (key !== context) {
      context = key;
      selected = [];
      tasks = [];
      undoStack.length = redoStack.length = 0;
      if (key) surface.scrollIntoView({ block: 'nearest' });
    }
    graph = nextGraph;
    assetMap = new Map(assets.map((asset) => [asset.assetId, asset]));
    rebuild();
  }

  function local(event) {
    const bounds = surface.getBoundingClientRect();
    return { x: event.clientX - bounds.left, y: event.clientY - bounds.top };
  }

  function center() {
    return { x: surface.clientWidth / 2, y: surface.clientHeight / 2 };
  }

  function addNodes(nodes, selectIds = nodes.map((node) => node.id)) {
    if (!canEdit()) return;
    commit({ ...graph, nodes: [...graph.nodes, ...nodes] });
    choose(selectIds);
  }

  function addNode(data, point = worldPoint(center(), graph.viewport)) {
    const origin = { x: rounded(point.x - 100), y: rounded(point.y - 60), width: 220, height: 148 };
    let placement = origin;
    const obstacles = scene.visible.filter((node) => node.kind !== 'group');
    for (let i = 0; i < 18; i++) {
      const candidate = { ...origin, x: origin.x + i % 3 * 242, y: origin.y + Math.floor(i / 3) * 170 };
      placement = candidate;
      if (!obstacles.some((node) => intersection(node, candidate))) break;
    }
    const node = {
      id: ownId(), ...placement, ...data,
    };
    addNodes([node]);
    return node;
  }

  function updateNode(id, patch) {
    if (!canEdit() || !scene.nodes.has(id)) return;
    commit(editNodes(graph, scene, new Map([[id, patch]])));
  }

  function erase(ids = selected) {
    if (!canEdit() || !ids.length) return;
    commit(removeNodes(graph, scene, ids));
  }

  function group(ids, title) {
    if (!canEdit() || ids.length < 2) return;
    const members = new Set(ids);
    const rootMembers = ids.map((id) => scene.nodes.get(id)).filter((node) => {
      let owner = node?.groupId;
      while (owner) {
        if (members.has(owner)) return false;
        owner = scene.nodes.get(owner)?.groupId;
      }
      return !!node;
    });
    if (rootMembers.length < 2) return;
    const bounds = extent(rootMembers);
    const groupId = ownId();
    const parentId = rootMembers.every((node) => node.groupId === rootMembers[0].groupId)
      ? rootMembers[0].groupId : null;
    const frame = { id: groupId, kind: 'group', title, groupId: parentId, x: bounds.x - 22, y: bounds.y - 62,
      width: bounds.width + 44, height: bounds.height + 84 };
    const next = editNodes(graph, scene, new Map(rootMembers.map(({ id }) => [id, { groupId }])));
    commit({ ...next, nodes: [frame, ...next.nodes] });
    choose([groupId]);
  }

  surface.addEventListener('pointerdown', (event) => {
    if (!context || !canEdit() || (event.button !== 0 && event.button !== 1)) return;
    event.preventDefault();
    surface.focus({ preventScroll: true });
    const start = local(event);
    const world = worldPoint(start, graph.viewport);
    if (event.button === 1 || space) {
      gesture = { mode: 'pan', pointer: event.pointerId, start, viewport: graph.viewport };
    } else {
      const node = hitTest(scene, world);
      const append = event.ctrlKey || event.metaKey;
      if (!node) {
        gesture = { mode: 'box', pointer: event.pointerId, start, world, before: selected, append };
        if (!append) choose([]);
      } else {
        const within = selected.includes(node.id);
        if (append) choose(within ? selected.filter((id) => id !== node.id) : [...selected, node.id]);
        else if (!within) choose([node.id]);
        const edge = 12 / graph.viewport.zoom;
        const resize = within && !append && ['asset', 'task-output'].includes(node.kind)
          && world.x >= node.x + node.width - edge && world.y >= node.y + node.height - edge;
        gesture = {
          mode: resize ? 'resize' : (selected.includes(node.id) ? 'move' : 'click'),
          pointer: event.pointerId, start, world, node, append, ids: descendants(scene, selected),
        };
      }
    }
    surface.setPointerCapture(event.pointerId);
    surface.dataset.mode = gesture.mode;
  });

  window.addEventListener('pointermove', (event) => {
    if (!gesture || gesture.pointer !== event.pointerId) return;
    const end = local(event);
    if (distance(gesture.start, end) < 3 && !gesture.moved) return;
    gesture.moved = true;
    const dx = (end.x - gesture.start.x) / graph.viewport.zoom;
    const dy = (end.y - gesture.start.y) / graph.viewport.zoom;
    switch (gesture.mode) {
      case 'pan':
        transientView = { ...gesture.viewport, x: gesture.viewport.x + end.x - gesture.start.x,
          y: gesture.viewport.y + end.y - gesture.start.y };
        break;
      case 'box':
        box = rectangle(gesture.start, end);
        break;
      case 'move':
        preview = new Map([...gesture.ids].map((id) => {
          const node = scene.nodes.get(id);
          return [id, { x: rounded(node.x + dx), y: rounded(node.y + dy) }];
        }));
        break;
      case 'resize': {
        const node = gesture.node;
        const scale = Math.min(20, Math.max(48 / Math.min(node.width, node.height), 1 + Math.max(dx / node.width, dy / node.height)));
        preview = new Map([[node.id, { width: rounded(node.width * scale), height: rounded(node.height * scale) }]]);
        break;
      }
    }
    draw();
  });

  window.addEventListener('pointerup', (event) => {
    if (!gesture || gesture.pointer !== event.pointerId) return;
    if (canEdit()) {
      if (transientView) commit({ ...graph, viewport: transientView }, false);
      else if (preview) commit(editNodes(graph, scene, preview));
      else if (box) {
        const rect = rectangle(gesture.world, worldPoint(local(event), graph.viewport));
        const hits = selectionIn(scene.visible.map(cardBounds), rect);
        choose(gesture.append ? [...gesture.before, ...hits] : hits);
      } else if (gesture.node && !gesture.append) choose([gesture.node.id]);
    }
    clearGesture();
    draw();
  });

  surface.addEventListener('pointercancel', () => { clearGesture(); draw(); });
  surface.addEventListener('lostpointercapture', () => {
    if (gesture) { clearGesture(); draw(); }
  });
  surface.addEventListener('wheel', (event) => {
    if (!context || !canEdit() || gesture) return;
    event.preventDefault();
    const delta = event.deltaY * (event.deltaMode === 1 ? 15 : event.deltaMode === 2 ? surface.clientHeight : 1);
    commit({ ...graph, viewport: zoomAt(graph.viewport, local(event), graph.viewport.zoom * Math.exp(-.00145 * delta)) }, false);
  }, { passive: false });
  surface.addEventListener('dblclick', (event) => {
    if (!canEdit()) return;
    const point = worldPoint(local(event), graph.viewport);
    const target = hitTest(scene, point);
    if (!target) onAdd(point);
    else if (target.kind === 'group') updateNode(target.id, { collapsed: !target.collapsed });
    else onEdit(target);
  });
  surface.addEventListener('keydown', (event) => {
    if (!context || editableTarget(event.target) || document.querySelector('dialog[open]')) return;
    const key = event.key.toLowerCase();
    if (event.code === 'Space') {
      space = true;
      event.preventDefault();
    } else if (key === 'tab' && !event.shiftKey && canEdit()) {
      event.preventDefault();
      onAdd(worldPoint(center(), graph.viewport));
    } else if (key === 'delete' || key === 'backspace') {
      event.preventDefault();
      erase();
    } else if ((event.ctrlKey || event.metaKey) && key === 'z') {
      event.preventDefault();
      if (event.shiftKey) historyStep(redoStack, undoStack);
      else historyStep(undoStack, redoStack);
    } else if ((event.ctrlKey || event.metaKey) && key === 'y') {
      event.preventDefault();
      historyStep(redoStack, undoStack);
    } else if (key === 'escape') {
      choose([]);
    } else if (key === 'enter' && selected.length === 1 && canEdit()) {
      const node = scene.nodes.get(selected[0]);
      if (node.kind === 'group') updateNode(node.id, { collapsed: !node.collapsed });
      else onEdit(node);
    }
  });
  window.addEventListener('keyup', (event) => { if (event.code === 'Space') space = false; });
  window.addEventListener('blur', () => { space = false; clearGesture(); draw(); });
  new ResizeObserver(draw).observe(surface);

  function fit(ids) {
    const bounds = extent((ids?.length ? ids.map((id) => scene.nodes.get(id)).filter(Boolean) : scene.visible).map(cardBounds));
    if (!bounds || !canEdit()) return;
    const midpoint = center();
    const zoom = Math.max(.08, Math.min(1, (surface.clientWidth - 90) / bounds.width, (surface.clientHeight - 120) / bounds.height));
    commit({ ...graph, viewport: { x: midpoint.x - (bounds.x + bounds.width / 2) * zoom,
      y: midpoint.y - (bounds.y + bounds.height / 2) * zoom, zoom } }, false);
  }

  return {
    bind, draw, addNode, addNodes, updateNode, erase, choose, fit, group,
    selection: () => [...selected],
    nodes: () => scene.nodes,
    center: () => worldPoint(center(), graph.viewport),
    setTasks: (next) => { tasks = next; rebuild(); },
    setEdges: (edgeFilter) => { if (canEdit()) commit({ ...graph, edgeFilter }); },
    undo: () => historyStep(undoStack, redoStack),
    redo: () => historyStep(redoStack, undoStack),
    zoom: (factor) => {
      if (canEdit()) commit({ ...graph, viewport: zoomAt(graph.viewport, center(), graph.viewport.zoom * factor) }, false);
    },
  };
}
