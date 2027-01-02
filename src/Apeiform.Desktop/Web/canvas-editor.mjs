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
const canvasControl = (target) => target instanceof Element && target.closest('[data-canvas-control]');
const cardTarget = (target) => target instanceof Element ? target.closest('[data-node-id]')?.dataset.nodeId : null;
const cardField = (target) => target instanceof Element && !!target.closest('input, textarea, select, option, label, button, summary, [data-node-control="model-viewport"], .node-history-fab, .mv-slot-clear, .kf-slot-clear, .mv-gen-panel, .video-card-controls, .audio-card-controls, .video-card-play-btn, .node-video-toolbar, .node-audio-toolbar');
const resizeHandle = (target) => target instanceof Element && !!target.closest('[data-node-control="resize"]');
const clearDomSelection = () => {
  const selection = window.getSelection?.();
  if (selection && selection.rangeCount > 0) selection.removeAllRanges();
};

function isCardScrollbar(event) {
  if (!(event.target instanceof Element) || !event.target.classList.contains('canvas-node-fields')) return false;
  const el = event.target;
  const rect = el.getBoundingClientRect();
  const scaleX = rect.width / (el.offsetWidth || 1);
  const scaleY = rect.height / (el.offsetHeight || 1);
  const hasVertical = el.scrollHeight > el.clientHeight && (el.offsetWidth - el.clientWidth) > 0;
  const hasHorizontal = el.scrollWidth > el.clientWidth && (el.offsetHeight - el.clientHeight) > 0;
  const localX = (event.clientX - rect.left) / (scaleX || 1);
  const localY = (event.clientY - rect.top) / (scaleY || 1);
  return (hasVertical && localX >= el.clientWidth) || (hasHorizontal && localY >= el.clientHeight);
}
const minSizes = { text: [160, 100], asset: [140, 110], 'task-output': [140, 110], generator: [180, 130], multiview: [280, 280], 'keyframe-pair': [260, 176], agent: [300, 320], manifest: [280, 200], stage: [216, 150], gate: [224, 170], group: [180, 90] };

export function createCanvasEditor({ surface, gpuLayer, lineLayer, textLayer, text, canEdit, onChange, onSelection, onAdd, onFrame, onContextMenu, onDropAsset, onDropFiles, onAssignMultiViewSlot, onAssignKeyframeSlot, onNodesRemoved }) {
  const renderer = createCanvasRenderer(surface, lineLayer, gpuLayer, textLayer, onFrame);
  const undoStack = [], redoStack = [];
  let graph = canvasGraph();
  let tasks = [], selected = [], assetMap = new Map(), context = null;
  let agentHighlights = new Map();
  let scene = sceneFrom(graph, tasks);
  let gesture, transientView, preview, box;
  let space = false, lastEdit = null;
  let cursor = null, hovering = false;
  let clipboard = null;
  let dragDepth = 0;

  function announce() {
    onSelection(selected.map((id) => scene.nodes.get(id)).filter(Boolean), undoStack.length > 0, redoStack.length > 0);
  }

  function draw() {
    const frame = { scene, viewport: transientView ?? graph.viewport, edges: graph.edgeFilter,
      selected, box, assetMap, text, preview, agentHighlights };
    renderer.invalidate(frame);
  }

  function clearSlotDropHover() {
    if (gesture?.hoverEl) {
      delete gesture.hoverEl.dataset.dropHover;
      gesture.hoverEl = null;
    }
    if (gesture) gesture.dropSlot = null;
  }

  function clearGesture() {
    clearSlotDropHover();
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
    clearDomSelection();
    const next = [...new Set(ids)].filter((id) => scene.visibleIds.has(id));
    if (next.length !== selected.length || next.some((id, index) => selected[index] !== id)) lastEdit = null;
    selected = next;
    announce();
    draw();
  }

  function commit(next, history = true, edit = null) {
    if (next === graph) return;
    if (Array.isArray(next.edges) && next.edges.length) {
      const graphIds = new Set(next.nodes.map((node) => node.id));
      const additions = [];
      for (const edge of next.edges) {
        for (const id of [edge?.from, edge?.to]) {
          if (!id || graphIds.has(id)) continue;
          const dynamic = scene.nodes.get(id);
          if (dynamic?.kind !== 'task-output' || !dynamic.taskId) continue;
          additions.push({
            id: dynamic.id,
            kind: 'task-output',
            x: dynamic.x,
            y: dynamic.y,
            width: dynamic.width,
            height: dynamic.height,
            taskId: dynamic.taskId,
            ...(dynamic.title ? { title: dynamic.title } : {}),
            ...(dynamic.groupId ? { groupId: dynamic.groupId } : {}),
          });
          graphIds.add(id);
        }
      }
      if (additions.length) next = { ...next, nodes: [...next.nodes, ...additions] };
    }
    if (history) {
      if (!edit || lastEdit !== edit) {
        undoStack.push(graph);
        if (undoStack.length > 60) undoStack.shift();
      }
      redoStack.length = 0;
      lastEdit = edit;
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
    lastEdit = null;
    commit(previous, false);
  }

  function bind(key, nextGraph, assets) {
    clearGesture();
    if (key !== context) {
      context = key;
      selected = [];
      tasks = [];
      agentHighlights.clear();
      undoStack.length = redoStack.length = 0;
      lastEdit = null;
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

  function addNodes(nodes, selectIds = nodes.map((node) => node.id), force = false) {
    if (!force && !canEdit()) return;
    commit({ ...graph, nodes: [...graph.nodes, ...nodes] });
    choose(selectIds);
  }

  function addNodesWithEdges(nodes, edges = [], selectIds = nodes.map((node) => node.id), force = false) {
    if (!force && !canEdit()) return;
    const existingEdges = Array.isArray(graph.edges) ? graph.edges : [];
    commit({ ...graph, nodes: [...graph.nodes, ...nodes], edges: [...existingEdges, ...edges] });
    choose(selectIds);
  }

  function addNode(data, point = worldPoint(center(), graph.viewport)) {
    if (!canEdit()) return;
    const width = data.kind === 'multiview' ? 480
      : data.kind === 'agent' ? 340
      : data.kind === 'manifest' ? 336
      : data.kind === 'stage' ? 248
      : data.kind === 'gate' ? 256
      : data.kind === 'keyframe-pair' ? 300
      : data.kind === 'generator' ? (data.multiViewGen ? 368 : data.generator?.category === 'image' ? 316 : data.generator?.category === 'video' ? 336 : 296)
      : data.kind === 'text' ? 256 : 224;
    const height = data.kind === 'multiview' ? 372
      : data.kind === 'agent' ? 600
      : data.kind === 'manifest' ? 252
      : data.kind === 'stage' ? 186
      : data.kind === 'gate' ? 214
      : data.kind === 'keyframe-pair' ? 210
      : data.kind === 'generator' ? (data.multiViewGen ? 420 : data.generator?.category === 'image' ? 292 : data.generator?.category === 'video' ? 368 : 296)
      : data.kind === 'text' ? 156 : 164;
    const origin = { x: rounded(point.x - width / 2), y: rounded(point.y - height / 2), width, height };
    let placement = origin;
    const obstacles = scene.visible.filter((node) => node.kind !== 'group');
    for (let i = 0; i < 18; i++) {
      const candidate = { ...origin, x: origin.x + i % 3 * (width + 22), y: origin.y + Math.floor(i / 3) * (height + 22) };
      placement = candidate;
      if (!obstacles.some((node) => intersection(node, candidate))) break;
    }
    const node = {
      id: ownId(), ...placement, ...data,
    };
    addNodes([node]);
    return node;
  }

  function updateNode(id, patch, edit = null) {
    const current = scene.nodes.get(id);
    if (!canEdit() || !current || Object.entries(patch).every(([key, value]) => current[key] === value)) return;
    commit(editNodes(graph, scene, new Map([[id, patch]])), true, edit);
  }

  function erase(ids = selected, notify = true) {
    if (!canEdit() || !ids.length) return 0;
    const count = ids.filter((id) => scene.visibleIds.has(id)).length;
    if (!count) return 0;
    commit(removeNodes(graph, scene, ids));
    if (notify) onNodesRemoved?.(count);
    return count;
  }

  function cloneNodeForClipboard(node, validGroupIds) {
    if (node.kind === 'task-output') {
      if (!node.assetId) return null;
      return {
        sourceId: node.id,
        kind: 'asset',
        x: node.x, y: node.y, width: node.width, height: node.height,
        assetId: node.assetId,
        ...(node.title ? { title: node.title } : {}),
        ...(node.groupId && validGroupIds.has(node.groupId) ? { groupId: node.groupId } : {}),
      };
    }
    const copy = {
      sourceId: node.id,
      kind: node.kind,
      x: node.x, y: node.y, width: node.width, height: node.height,
      ...(node.title ? { title: node.title } : {}),
      ...(node.text !== undefined && node.text !== null ? { text: node.text } : {}),
      ...(node.textRole ? { textRole: node.textRole } : {}),
      ...(node.assetId ? { assetId: node.assetId } : {}),
      ...(node.groupId && validGroupIds.has(node.groupId) ? { groupId: node.groupId } : {}),
      ...(node.collapsed ? { collapsed: true } : {}),
      ...(node.generator ? { generator: JSON.parse(JSON.stringify(node.generator)) } : {}),
      ...(node.multiView ? { multiView: JSON.parse(JSON.stringify(node.multiView)) } : {}),
      ...(node.keyframes ? { keyframes: JSON.parse(JSON.stringify(node.keyframes)) } : {}),
      ...(node.multiViewGen ? { multiViewGen: JSON.parse(JSON.stringify(node.multiViewGen)) } : {}),
      ...(node.stageTag ? { stageTag: node.stageTag } : {}),
      ...(node.manifest ? { manifest: JSON.parse(JSON.stringify(node.manifest)) } : {}),
      ...(node.stage ? { stage: JSON.parse(JSON.stringify(node.stage)) } : {}),
      ...(node.gate ? { gate: JSON.parse(JSON.stringify(node.gate)) } : {}),
      ...(node.agent ? { agent: JSON.parse(JSON.stringify(node.agent)) } : {}),
      ...(node.agentResult ? { agentResult: JSON.parse(JSON.stringify(node.agentResult)) } : {}),
    };
    return copy;
  }

  function copySelection(ids = selected) {
    if (!ids.length) return 0;
    const allIds = descendants(scene, ids);
    const items = [];
    for (const id of allIds) {
      const node = scene.nodes.get(id);
      if (!node) continue;
      if (node.kind === 'manifest' || node.kind === 'stage' || node.kind === 'gate') continue;
      if (node.kind === 'task-output' && !node.assetId) continue;
      items.push(node);
    }
    if (!items.length) return 0;
    const validIds = new Set(items.map((n) => n.id));
    const cloned = items.map((n) => cloneNodeForClipboard(n, validIds)).filter(Boolean);
    if (!cloned.length) return 0;
    let minX = Infinity, minY = Infinity;
    for (const item of cloned) {
      minX = Math.min(minX, item.x);
      minY = Math.min(minY, item.y);
    }
    const copiedEdges = (graph.edges ?? [])
      .filter((e) => e && validIds.has(e.from) && validIds.has(e.to))
      .map((e) => ({ from: e.from, to: e.to, kind: e.kind || 'workflow' }));
    clipboard = { nodes: cloned, edges: copiedEdges, origin: { x: minX, y: minY }, pasteCount: 0 };
    return cloned.length;
  }

  function cutSelection(ids = selected) {
    if (!canEdit()) return 0;
    const count = copySelection(ids);
    if (count > 0) erase(ids, false);
    return count;
  }

  function pasteSelection(targetWorld = null) {
    if (!canEdit() || !clipboard?.nodes?.length) return [];
    let dx, dy;
    if (targetWorld) {
      dx = rounded(targetWorld.x - clipboard.origin.x);
      dy = rounded(targetWorld.y - clipboard.origin.y);
    } else {
      clipboard.pasteCount += 1;
      dx = 32 * clipboard.pasteCount;
      dy = 32 * clipboard.pasteCount;
    }
    const idMap = new Map(clipboard.nodes.map((n) => [n.sourceId, ownId()]));
    const created = clipboard.nodes.map(({ sourceId, groupId, multiViewGen, ...rest }) => {
      const clonedMvGen = multiViewGen ? JSON.parse(JSON.stringify(multiViewGen)) : null;
      if (clonedMvGen?.targetNodeId) {
        if (idMap.has(clonedMvGen.targetNodeId)) clonedMvGen.targetNodeId = idMap.get(clonedMvGen.targetNodeId);
        else delete clonedMvGen.targetNodeId;
      }
      return {
        ...rest,
        ...(rest.generator ? { generator: JSON.parse(JSON.stringify(rest.generator)) } : {}),
        ...(rest.multiView ? { multiView: JSON.parse(JSON.stringify(rest.multiView)) } : {}),
        ...(clonedMvGen ? { multiViewGen: clonedMvGen } : {}),
        ...(rest.manifest ? { manifest: JSON.parse(JSON.stringify(rest.manifest)) } : {}),
        ...(rest.stage ? { stage: JSON.parse(JSON.stringify(rest.stage)) } : {}),
        ...(rest.gate ? { gate: JSON.parse(JSON.stringify(rest.gate)) } : {}),
        ...(rest.agent ? { agent: JSON.parse(JSON.stringify(rest.agent)) } : {}),
        ...(rest.agentResult ? { agentResult: JSON.parse(JSON.stringify(rest.agentResult)) } : {}),
        id: idMap.get(sourceId),
        x: rounded(rest.x + dx),
        y: rounded(rest.y + dy),
        ...(groupId && idMap.has(groupId) ? { groupId: idMap.get(groupId) } : {}),
      };
    });
    const pastedEdges = (clipboard.edges ?? [])
      .filter((e) => idMap.has(e.from) && idMap.has(e.to))
      .map((e) => ({ from: idMap.get(e.from), to: idMap.get(e.to), kind: e.kind }));
    addNodesWithEdges(created, pastedEdges, created.map((n) => n.id));
    return created;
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
    clearDomSelection();
    if (!context || !canEdit() || (event.button !== 0 && event.button !== 1)) return;
    if (canvasControl(event.target)) return;
    const cardId = cardTarget(event.target);
    const append = event.ctrlKey || event.metaKey;
    if (cardId && event.button === 0 && !append && !space &&
        event.target instanceof Element && event.target.closest('[data-node-control="model-viewport"]')) {
      if (!selected.includes(cardId)) choose([cardId]);
    }
  }, true);

  surface.addEventListener('pointerdown', (event) => {
    clearDomSelection();
    if (!context || !canEdit() || (event.button !== 0 && event.button !== 1)) return;
    if (canvasControl(event.target)) return;
    const cardId = cardTarget(event.target);
    const append = event.ctrlKey || event.metaKey;
    if (event.button === 0 && !space && !append && cardId && resizeHandle(event.target)) {
      const node = scene.nodes.get(cardId);
      if (node && !(node.kind === 'group' && node.collapsed)) {
        event.preventDefault();
        surface.focus({ preventScroll: true });
        if (!selected.includes(node.id)) choose([node.id]);
        const start = local(event);
        gesture = {
          mode: 'resize', axes: 'se', pointer: event.pointerId, start,
          world: worldPoint(start, graph.viewport), node, append: false, ids: new Set([node.id]), button: 1,
        };
        try { surface.setPointerCapture(event.pointerId); } catch {}
        surface.dataset.mode = gesture.mode;
        return;
      }
    }
    if (cardId && (cardField(event.target) || isCardScrollbar(event)) && !append && event.button === 0 && !space) {
      if (!selected.includes(cardId)) choose([cardId]);
      return;
    }
    event.preventDefault();
    surface.focus({ preventScroll: true });
    const start = local(event);
    const world = worldPoint(start, graph.viewport);
    if (event.button === 1 || space) {
      gesture = { mode: 'pan', pointer: event.pointerId, start, viewport: graph.viewport };
    } else {
      const node = scene.nodes.get(cardId) ?? hitTest(scene, world);
      if (!node) {
        gesture = { mode: 'box', pointer: event.pointerId, start, world, before: selected, append };
        if (!append) choose([]);
      } else {
        const within = selected.includes(node.id);
        if (append) choose(within ? selected.filter((id) => id !== node.id) : [...selected, node.id]);
        else if (!within) choose([node.id]);
        const edge = 10 / graph.viewport.zoom;
        const canResize = !append && !(node.kind === 'group' && node.collapsed);
        const nearRight = canResize && world.x >= node.x + node.width - edge;
        const nearBottom = canResize && world.y >= node.y + node.height - edge;
        const axes = (nearRight && nearBottom) ? 'se' : nearRight ? 'e' : nearBottom ? 's' : null;
        gesture = {
          mode: axes ? 'resize' : (selected.includes(node.id) ? 'move' : 'click'),
          axes,
          pointer: event.pointerId, start, world, node, append, ids: descendants(scene, selected),
        };
      }
    }
    gesture.button = event.button === 1 ? 4 : 1;
    try { surface.setPointerCapture(event.pointerId); } catch {}
    surface.dataset.mode = gesture.mode;
  });

  function trackPointer(event) {
    hovering = true;
    cursor = local(event);
  }
  surface.addEventListener('pointerenter', trackPointer);
  surface.addEventListener('pointermove', trackPointer);
  surface.addEventListener('pointerleave', () => { hovering = false; });
  window.addEventListener('pointermove', (event) => {
    if (!gesture || gesture.pointer !== event.pointerId) return;
    if (!(event.buttons & gesture.button)) { clearGesture(); draw(); return; }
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
      case 'move': {
        preview = new Map([...gesture.ids].map((id) => {
          const node = scene.nodes.get(id);
          return [id, { x: rounded(node.x + dx), y: rounded(node.y + dy) }];
        }));
        clearSlotDropHover();
        if (gesture.ids.size === 1) {
          const movedId = [...gesture.ids][0];
          const movedNode = scene.nodes.get(movedId);
          const movedAsset = movedNode?.assetId ? assetMap.get(movedNode.assetId) : null;
          if (movedNode && (movedNode.kind === 'asset' || movedNode.kind === 'task-output') &&
              movedAsset && ['image', 'mask'].includes(movedAsset.kind)) {
            const under = document.elementsFromPoint(event.clientX, event.clientY);
            const slotEl = under.find((el) => el instanceof Element && el.classList.contains('mv-net-slot') && el.dataset.mvNodeId !== movedId);
            if (slotEl) {
              slotEl.dataset.dropHover = 'true';
              gesture.hoverEl = slotEl;
              gesture.dropSlot = { kind: 'mv', nodeId: slotEl.dataset.mvNodeId, view: slotEl.dataset.mvView, assetId: movedAsset.assetId };
            } else {
              const kfSlotEl = under.find((el) => el instanceof Element && el.classList.contains('kf-slot') && el.dataset.kfNodeId !== movedId);
              if (kfSlotEl) {
                kfSlotEl.dataset.dropHover = 'true';
                gesture.hoverEl = kfSlotEl;
                gesture.dropSlot = { kind: 'kf', nodeId: kfSlotEl.dataset.kfNodeId, slot: kfSlotEl.dataset.kfSlot, assetId: movedAsset.assetId };
              }
            }
          }
        }
        break;
      }
      case 'resize': {
        const node = gesture.node;
        const [minW, minH] = minSizes[node.kind] ?? [140, 100];
        const width = gesture.axes === 's' ? node.width : Math.min(2400, Math.max(minW, rounded(node.width + dx)));
        const height = gesture.axes === 'e' ? node.height : Math.min(2400, Math.max(minH, rounded(node.height + dy)));
        preview = new Map([[node.id, { width, height }]]);
        break;
      }
    }
    draw();
  });

  window.addEventListener('pointerup', (event) => {
    if (!gesture || gesture.pointer !== event.pointerId) return;
    const dropSlot = gesture.dropSlot;
    if (canEdit() && dropSlot) {
      clearGesture();
      draw();
      if (dropSlot.kind === 'kf') onAssignKeyframeSlot?.(dropSlot.nodeId, dropSlot.slot, dropSlot.assetId);
      else onAssignMultiViewSlot?.(dropSlot.nodeId, dropSlot.view, dropSlot.assetId);
      return;
    }
    if (canEdit()) {
      if (transientView) commit({ ...graph, viewport: transientView }, false);
      else if (preview) commit(editNodes(graph, scene, preview));
      else if (gesture.mode === 'box' && distance(gesture.start, local(event)) >= 3) {
        const rect = rectangle(gesture.world, worldPoint(local(event), graph.viewport));
        const hits = selectionIn(scene.visible.map(cardBounds), rect);
        choose(gesture.append ? [...gesture.before, ...hits] : hits);
      } else if (gesture.node && !gesture.append) choose([gesture.node.id]);
    }
    clearGesture();
    draw();
  });

  // Pointer events still reach the window if WebView2 releases capture during a drag.
  window.addEventListener('pointercancel', (event) => {
    if (gesture?.pointer === event.pointerId) { clearGesture(); draw(); }
  });
  surface.addEventListener('wheel', (event) => {
    if (!context || !canEdit() || gesture || canvasControl(event.target)) return;
    if (event.target instanceof Element && event.target.closest('[data-node-control="model-viewport"]')) return;
    const fields = event.target instanceof Element && event.target.closest('.canvas-node-fields');
    if (fields && fields.scrollHeight > fields.clientHeight && !event.ctrlKey && !event.metaKey) return;
    event.preventDefault();
    const delta = event.deltaY * (event.deltaMode === 1 ? 15 : event.deltaMode === 2 ? surface.clientHeight : 1);
    commit({ ...graph, viewport: zoomAt(graph.viewport, local(event), graph.viewport.zoom * Math.exp(-.00145 * delta)) }, false);
  }, { passive: false });
  surface.addEventListener('contextmenu', (event) => {
    if (!context || !canEdit() || canvasControl(event.target)) return;
    const point = local(event);
    const world = worldPoint(point, graph.viewport);
    const node = scene.nodes.get(cardTarget(event.target)) ?? hitTest(scene, world);
    if (!node && !clipboard?.nodes?.length) return;
    event.preventDefault();
    if (node && !selected.includes(node.id)) choose([node.id]);
    onContextMenu?.(node ?? null, point, world);
  });
  surface.addEventListener('dragenter', (event) => {
    if (!context || !canEdit()) return;
    const types = [...(event.dataTransfer?.types ?? [])];
    if (!types.includes('application/x-apeiform-asset') && !types.includes('Files')) return;
    event.preventDefault();
    dragDepth += 1;
    surface.classList.add('drop-active');
  });
  surface.addEventListener('dragover', (event) => {
    if (!context || !canEdit()) return;
    const types = [...(event.dataTransfer?.types ?? [])];
    if (!types.includes('application/x-apeiform-asset') && !types.includes('Files')) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
    surface.classList.add('drop-active');
  });
  surface.addEventListener('dragleave', (event) => {
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0 || (event.relatedTarget && !surface.contains(event.relatedTarget))) {
      dragDepth = 0;
      surface.classList.remove('drop-active');
    }
  });
  surface.addEventListener('drop', (event) => {
    dragDepth = 0;
    surface.classList.remove('drop-active');
    if (!context || !canEdit()) return;
    const assetId = event.dataTransfer?.getData('application/x-apeiform-asset');
    const files = [...(event.dataTransfer?.files ?? [])];
    if (!assetId && !files.length) return;
    event.preventDefault();
    const world = worldPoint(local(event), graph.viewport);
    if (assetId) {
      onDropAsset?.(assetId, world);
    } else if (files.length) {
      onDropFiles?.(files, world);
    }
  });
  surface.addEventListener('dblclick', (event) => {
    if (!canEdit() || canvasControl(event.target) || cardField(event.target)) return;
    const point = worldPoint(local(event), graph.viewport);
    const target = scene.nodes.get(cardTarget(event.target)) ?? hitTest(scene, point);
    if (!target) onAdd(point);
    else if (target.kind === 'group') updateNode(target.id, { collapsed: !target.collapsed });
  });
  document.addEventListener('keydown', (event) => {
    if (event.defaultPrevented || !context || !canEdit() || gesture || document.querySelector('dialog[open]')) return;
    if (event.key === 'Tab' && !event.shiftKey && !event.ctrlKey && !event.metaKey && !event.altKey &&
        (hovering || event.target === surface) && !editableTarget(event.target) && !canvasControl(event.target) &&
        !(cardField(event.target) && cardTarget(event.target))) {
      event.preventDefault();
      onAdd(worldPoint(cursor ?? center(), graph.viewport));
      return;
    }
    if (!(event.ctrlKey || event.metaKey) || event.altKey || editableTarget(event.target)) return;
    if (window.getSelection()?.toString()) return;
    const key = event.key.toLowerCase();
    if (key === 'c') {
      if (copySelection() > 0) event.preventDefault();
    } else if (key === 'x') {
      if (cutSelection() > 0) event.preventDefault();
    } else if (key === 'v') {
      if (clipboard?.nodes?.length) {
        event.preventDefault();
        pasteSelection();
      }
    }
  });
  surface.addEventListener('keydown', (event) => {
    if (event.defaultPrevented || !context || canvasControl(event.target) || cardField(event.target) || document.querySelector('dialog[open]')) return;
    const key = event.key.toLowerCase();
    if (event.code === 'Space') {
      space = true;
      event.preventDefault();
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

  function reveal(node, minimumZoom) {
    if (!canEdit()) return;
    const { x: fromX, y: fromY, zoom: fromZoom } = graph.viewport;
    const maxRevealZoom = Math.min((surface.clientWidth - 24) / node.width, (surface.clientHeight - 100) / node.height);
    const zoom = Math.max(minimumZoom, Math.min(fromZoom, maxRevealZoom));
    const x = node.x * fromZoom + fromX;
    const y = node.y * fromZoom + fromY;
    const right = Math.max(12, surface.clientWidth - node.width * zoom - 12);
    const bottom = Math.max(54, surface.clientHeight - node.height * zoom - 46);
    const dx = Math.min(right, Math.max(12, x)) - x;
    const dy = Math.min(bottom, Math.max(54, y)) - y;
    if (dx || dy || zoom !== fromZoom) {
      commit({ ...graph, viewport: { x: x + dx - node.x * zoom, y: y + dy - node.y * zoom, zoom } }, false);
    }
  }

  function setAgentHighlights(addedIds = [], modifiedIds = []) {
    for (const id of addedIds ?? []) {
      if (id) agentHighlights.set(id, 'added');
    }
    for (const id of modifiedIds ?? []) {
      if (id && !agentHighlights.has(id)) agentHighlights.set(id, 'modified');
    }
    draw();
  }

  function clearAgentHighlights(ids = null) {
    if (!ids) {
      agentHighlights.clear();
    } else {
      for (const id of ids) agentHighlights.delete(id);
    }
    draw();
  }

  return {
    bind, draw, addNode, addNodes, addNodesWithEdges, updateNode, erase, choose, fit, group, reveal,
    setAgentHighlights, clearAgentHighlights,
    copySelection, cutSelection, pasteSelection, hasClipboard: () => Boolean(clipboard?.nodes?.length),
    selection: () => [...selected],
    nodes: () => scene.nodes,
    center: () => worldPoint(center(), graph.viewport),
    screen: (point) => ({ x: point.x * graph.viewport.zoom + graph.viewport.x, y: point.y * graph.viewport.zoom + graph.viewport.y }),
    setTasks: (next) => { tasks = next; rebuild(); },
    setEdges: (edgeFilter) => { if (canEdit()) commit({ ...graph, edgeFilter }); },
    undo: () => historyStep(undoStack, redoStack),
    redo: () => historyStep(redoStack, undoStack),
    zoom: (factor) => {
      if (canEdit()) commit({ ...graph, viewport: zoomAt(graph.viewport, center(), graph.viewport.zoom * factor) }, false);
    },
  };
}
