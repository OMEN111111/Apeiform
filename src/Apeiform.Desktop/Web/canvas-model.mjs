export const minZoom = .08;
export const maxZoom = 6;

export function legacyGraph(assetIds = []) {
  return {
    viewport: { x: 0, y: 0, zoom: 1 },
    nodes: assetIds.map((assetId, i) => ({
      id: assetId, kind: 'asset', assetId, x: 40 + i % 4 * 252,
      y: 42 + Math.floor(i / 4) * 186, width: 224, height: 150,
    })),
    hiddenOutputIds: [],
    edgeFilter: 'all',
    edges: [],
  };
}

export function canvasGraph(canvas) {
  const graph = canvas?.graph ?? legacyGraph(canvas?.assetIds);
  return {
    ...graph,
    hiddenOutputIds: graph.hiddenOutputIds ?? [],
    edgeFilter: graph.edgeFilter ?? 'all',
    edges: Array.isArray(graph.edges) ? graph.edges : [],
  };
}

export function sceneFrom(graph, tasks) {
  const hidden = new Set(graph.hiddenOutputIds);
  const nodes = new Map(graph.nodes.filter((node) => !hidden.has(node.id)).map((node) => [node.id, node]));
  const edges = [];
  const edgeKeys = new Set();
  const pushEdge = (from, to, kind) => {
    const key = `${from}\n${to}\n${kind}`;
    if (!edgeKeys.has(key)) {
      edgeKeys.add(key);
      edges.push({ from, to, kind });
    }
  };
  for (const task of tasks) {
    const countsBySource = new Map();
    for (const output of task.outputs) {
      if (output.sourceNode) countsBySource.set(output.sourceNode, (countsBySource.get(output.sourceNode) ?? 0) + 1);
    }
    for (const output of task.outputs) {
      if (hidden.has(output.nodeId)) continue;
      if (output.targetNodeId && output.targetSlot) {
        if (nodes.has(output.targetNodeId)) {
          const inputIds = new Set();
          for (const input of task.inputs) {
            if (input.nodeId === output.targetNodeId) continue;
            inputIds.add(input.nodeId);
            pushEdge(input.nodeId, output.targetNodeId, input.kind === 'text' ? 'text' : 'reference');
          }
          if (task.generatorId && !inputIds.has(task.generatorId)) {
            pushEdge(task.generatorId, output.targetNodeId, 'generator');
          }
        }
        continue;
      }
      const existing = nodes.get(output.nodeId);
      const baseName = output.label || (output.sourceNode ? `#${output.sourceNode}` : null);
      const multiSuffix = output.sourceNode && (countsBySource.get(output.sourceNode) ?? 0) > 1 && output.outputIndex != null
        ? ` #${output.outputIndex + 1}` : '';
      const autoTitle = baseName ? `${baseName}${multiSuffix}` : null;
      nodes.set(output.nodeId, {
        id: output.nodeId, kind: 'task-output', x: output.x, y: output.y,
        width: output.width, height: output.height,
        ...(autoTitle ? { title: autoTitle } : {}),
        ...existing,
        assetId: output.assetId,
        sourceNode: output.sourceNode, label: output.label, outputIndex: output.outputIndex,
        outputStatus: output.status, taskStatus: task.status,
        taskId: task.taskId, category: task.settings.category, error: output.error ?? task.error,
      });
      const inputIds = new Set();
      for (const input of task.inputs) {
        inputIds.add(input.nodeId);
        pushEdge(input.nodeId, output.nodeId, input.kind === 'text' ? 'text' : 'reference');
      }
      if (task.generatorId && !inputIds.has(task.generatorId)) {
        pushEdge(task.generatorId, output.nodeId, 'generator');
      }
    }
  }
  for (const edge of graph.edges ?? []) {
    if (!edge || !edge.from || !edge.to || edge.from === edge.to) continue;
    if (nodes.has(edge.from) && nodes.has(edge.to)) {
      pushEdge(edge.from, edge.to, edge.kind || 'workflow');
    }
  }
  const memo = new Map();
  function isVisible(id) {
    if (memo.has(id)) return memo.get(id);
    const node = nodes.get(id);
    memo.set(id, false);
    const group = node && nodes.get(node.groupId);
    const visible = !!node && (!group || (!group.collapsed && isVisible(group.id)));
    memo.set(id, visible);
    return visible;
  }
  const visible = [...nodes.values()].filter(({ id }) => isVisible(id));
  visible.sort((a, b) => Number(b.kind === 'group') - Number(a.kind === 'group'));
  return { nodes, visible, visibleIds: new Set(visible.map(({ id }) => id)), edges };
}

export function worldPoint(point, viewport) {
  return { x: (point.x - viewport.x) / viewport.zoom, y: (point.y - viewport.y) / viewport.zoom };
}

export function zoomAt(viewport, point, zoom) {
  const target = worldPoint(point, viewport);
  const scale = Math.min(maxZoom, Math.max(minZoom, zoom));
  return { zoom: scale, x: point.x - target.x * scale, y: point.y - target.y * scale };
}

export function intersection(a, b) {
  return a.x < b.x + b.width && a.x + a.width > b.x && a.y < b.y + b.height && a.y + a.height > b.y;
}

export function extent(nodes) {
  if (!nodes.length) return null;
  let x = Infinity, y = Infinity, right = -Infinity, bottom = -Infinity;
  for (const node of nodes) {
    x = Math.min(x, node.x); y = Math.min(y, node.y);
    right = Math.max(right, node.x + node.width); bottom = Math.max(bottom, node.y + node.height);
  }
  return { x, y, width: right - x, height: bottom - y };
}

export function selectionIn(nodes, bounds) {
  return nodes.filter((node) => intersection(node, bounds)).sort(
    (a, b) => a.y - b.y || a.x - b.x || a.id.localeCompare(b.id),
  ).map(({ id }) => id);
}

export function hitTest(scene, point) {
  for (let i = scene.visible.length - 1; i >= 0; i--) {
    const node = scene.visible[i];
    const height = cardBounds(node).height;
    if (point.x >= node.x && point.x <= node.x + node.width &&
        point.y >= node.y && point.y <= node.y + height) return node;
  }
  return null;
}

export function cardBounds(node) {
  return node.kind === 'group' && node.collapsed ? { ...node, height: 44 } : node;
}

export function descendants(scene, ids) {
  const selected = new Set(ids);
  const children = new Map();
  for (const node of scene.nodes.values()) {
    if (!node.groupId) continue;
    if (!children.has(node.groupId)) children.set(node.groupId, []);
    children.get(node.groupId).push(node.id);
  }
  for (const id of selected) {
    for (const child of children.get(id) ?? []) selected.add(child);
  }
  return selected;
}

function persistent(node) {
  if (node.kind !== 'task-output') return node;
  const { id, x, y, width, height, taskId, groupId, title } = node;
  return { id, kind: 'task-output', x, y, width, height, taskId, groupId, title };
}

export function collectUpstreamNodeIds(scene, tasks, rootId, { recursive = false } = {}) {
  const visible = scene?.visibleIds ?? new Set(scene?.nodes?.keys() ?? []);
  if (!visible.has(rootId)) return [];
  const incoming = new Map();
  const link = (to, from) => {
    if (!from || !to || from === to || !visible.has(from) || !visible.has(to)) return;
    if (!incoming.has(to)) incoming.set(to, new Set());
    incoming.get(to).add(from);
  };
  for (const edge of scene?.edges ?? []) link(edge.to, edge.from);

  const assetProducers = new Map();
  for (const task of tasks ?? []) {
    if (task.status !== 'succeeded' && task.status !== 'partial') continue;
    for (const output of task.outputs ?? []) {
      if (output.assetId) assetProducers.set(output.assetId, task);
    }
  }
  for (const node of scene?.visible ?? []) {
    if (node.kind === 'asset' && node.assetId && !incoming.get(node.id)?.size) {
      const producer = assetProducers.get(node.assetId);
      if (producer) {
        for (const input of producer.inputs ?? []) link(node.id, input.nodeId);
        link(node.id, producer.generatorId);
      }
    }
  }

  const direct = incoming.get(rootId);
  if (!direct?.size) return [];
  if (!recursive) return [...direct];

  const visited = new Set();
  const queue = [...direct];
  while (queue.length) {
    const id = queue.shift();
    if (id === rootId || visited.has(id)) continue;
    visited.add(id);
    for (const parent of incoming.get(id) ?? []) {
      if (parent !== rootId && !visited.has(parent)) queue.push(parent);
    }
  }
  return [...visited];
}

export function editNodes(graph, scene, changes) {
  const remaining = new Map(changes);
  const nodes = graph.nodes.map((node) => {
    if (!remaining.has(node.id)) return node;
    const updated = persistent({ ...scene.nodes.get(node.id), ...remaining.get(node.id) });
    remaining.delete(node.id);
    return updated;
  });
  for (const [id, patch] of remaining) nodes.push(persistent({ ...scene.nodes.get(id), ...patch }));
  return { ...graph, nodes };
}

export function removeNodes(graph, scene, ids) {
  const removed = new Set(ids);
  const hidden = new Set(graph.hiddenOutputIds);
  for (const id of removed) {
    if (scene.nodes.get(id)?.kind === 'task-output') hidden.add(id);
  }
  const changes = new Map();
  for (const node of scene.nodes.values()) {
    if (!removed.has(node.id) && removed.has(node.groupId)) {
      let parent = node.groupId;
      while (removed.has(parent)) parent = scene.nodes.get(parent)?.groupId;
      changes.set(node.id, { groupId: parent ?? null });
    }
  }
  const updated = editNodes(graph, scene, changes);
  const nextEdges = (updated.edges ?? []).filter((edge) => edge && !removed.has(edge.from) && !removed.has(edge.to));
  return {
    ...updated,
    nodes: updated.nodes.filter(({ id }) => !removed.has(id)),
    hiddenOutputIds: [...hidden],
    edges: nextEdges,
  };
}
