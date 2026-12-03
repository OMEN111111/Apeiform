import { desktopEvents, request } from './bridge.mjs';
import { createCanvasEditor } from './canvas-editor.mjs';
import { canvasGraph } from './canvas-model.mjs';
import { applyLanguage, translate } from './locale.mjs';
import { createProvidersPane } from './providers-pane.mjs';
import { createNodeEditor, newCanvasNode, nodeControlZoom } from './node-editor.mjs';
import { createTasksPane } from './tasks-pane.mjs';
import { createImageTools } from './image-tools.mjs';
import { createModelViewportEngine } from './model-viewport.mjs';
import { createModelTools } from './model-tools.mjs';
import { resolveWorkflowSlots } from './workflow-utils.mjs';

const byId = (id) => document.getElementById(id);
const state = {
  settings: { language: 'zh-CN', theme: 'dark', autoSaveSeconds: 30, createEditAuxNodes: false, modelKeymap: 'maya' },
  project: null, selectedCanvas: null, draft: null, recents: [], assetsById: new Map(),
  connected: null, working: false, conflict: false, timer: null,
};
const t = (key) => translate(state.settings.language, key);
const current = () => state.project?.canvases.find(({ canvasId }) => canvasId === state.selectedCanvas);
const panel = byId('asset-panel');
const assetTooltip = byId('asset-hover-tooltip');
const stage = byId('canvas-stage');
const nodePicker = byId('node-picker');
const contextMenu = byId('node-context-menu');
const projectMenu = byId('project-menu');
const workflowList = byId('registered-workflow-list');
const assetDimensions = new Map();
let newNodePosition = null;
let contextNodeId = null;
let hoveredAssetId = null;
let refreshNodeControls = false;
let chosenNodes = [], canUndo = false, canRedo = false;
const canEdit = () => !!state.draft && !state.working && !state.conflict;
const taskScope = () => state.project && state.selectedCanvas ? {
  manifestPath: state.project.manifestPath, canvasId: state.selectedCanvas,
} : null;

const editor = createCanvasEditor({
  surface: stage, gpuLayer: byId('canvas-gpu'), lineLayer: byId('canvas-lines'), textLayer: byId('canvas-labels'),
  text: t, canEdit, onAdd: chooseNodeType, onContextMenu: openNodeContextMenu,
  onChange: syncGraph, onFrame: (frame) => {
    const controls = nodeEditor.draw(frame, refreshNodeControls);
    refreshNodeControls = false;
    return controls;
  },
  onSelection: (nodes, undo, redo) => {
    chosenNodes = nodes;
    canUndo = undo;
    canRedo = redo;
    renderSelection();
    if ([...editor.nodes().values()].some((n) => n.kind === 'generator' && n.generator?.channel === 'provider')) {
      refreshNodes();
    }
  },
});
const tasks = createTasksPane({
  byId, text: t, element, call, run, scope: taskScope, busy: () => state.working,
  onTasks: (next) => { editor.setTasks(next); renderCanvasState(); },
  onShow: () => setAssetsVisible(false),
  onLocate: locateTask, onRestore: restoreTaskInputs, canRun: (task) => providers.canRun(task.provider), openDialog,
});
const providers = createProvidersPane({ byId, text: t, call, openDialog, onChange: () => { tasks.render(); refreshNodes(); } });
const modelViewport = createModelViewportEngine({
  call,
  getManifest: () => state.project?.manifestPath,
  getKeymap: () => state.settings.modelKeymap || 'maya',
  getAssets: () => state.assetsById,
  text: t,
  onOpenInspector: (asset, viewState) => modelTools.openInspector(asset, viewState),
});
const nodeEditor = createNodeEditor({ byId, stage, text: t, canEdit, profiles: providers.available,
  getNode: (id) => editor.nodes().get(id), updateNode: editor.updateNode,
  getSelection: () => chosenNodes, getAssets: () => state.assetsById, modelViewport });

function mergeImportedProject(project) {
  state.project = project;
  state.assetsById = new Map((project?.assets ?? []).map((asset) => [asset.assetId, asset]));
  const canvas = current();
  if (canvas && state.draft) {
    editor.bind(`${state.project.manifestPath}\n${canvas.canvasId}`, state.draft.graph, project.assets ?? []);
  }
  renderLibrary();
}

function programmaticAddNodes(items, projectOverride = null) {
  if (!state.draft || state.conflict) return [];
  if (projectOverride) mergeImportedProject(projectOverride);
  const nodes = items.map((item) => ({ id: item.id || crypto.randomUUID(), width: 224, height: 164, ...item }));
  editor.addNodes(nodes, nodes.map((node) => node.id), true);
  return nodes;
}

const imageTools = createImageTools({
  byId,
  call: async (method, payload) => {
    const res = await call(method, payload);
    if (method === 'assets.importBytes' || method === 'images.encodeRgba') {
      mergeImportedProject(res.project);
    }
    return res;
  },
  run,
  text: t,
  element,
  openDialog,
  profiles: providers.available,
  activeManifest: () => state.project?.manifestPath,
  getAssets: () => state.assetsById,
  addNodes: programmaticAddNodes,
  saveCanvas: save,
  submitNodes: async (ids) => {
    await save();
    const issued = await call('tasks.submit', { ...taskScope(), requestId: crypto.randomUUID(), selectedNodeIds: ids });
    tasks.ingest(issued);
    tasks.show(true);
  },
  getCreateAuxNodes: () => !!state.settings.createEditAuxNodes,
  showNotice: (msg) => {
    byId('notice').dataset.kind = 'info';
    byId('notice-message').textContent = msg;
    byId('notice').hidden = false;
  },
});

const modelTools = createModelTools({
  byId,
  call,
  run,
  text: t,
  element,
  openDialog,
  profiles: providers.available,
  activeManifest: () => state.project?.manifestPath,
  getAssets: () => state.assetsById,
  addNodes: programmaticAddNodes,
  selectNodes: (ids) => editor.choose(ids),
  saveCanvas: save,
  submitAndWait: async (ids) => {
    await save();
    const issued = await call('tasks.submit', { ...taskScope(), requestId: crypto.randomUUID(), selectedNodeIds: ids });
    tasks.ingest(issued);
    tasks.show(true);
    const targetIds = new Set(issued.map((task) => task.taskId));
    const deadline = performance.now() + 180000;
    while (performance.now() < deadline) {
      const queue = await call('tasks.list', taskScope());
      const relevant = queue.tasks.filter((task) => targetIds.has(task.taskId));
      if (relevant.length === targetIds.size && relevant.every((task) => !['queued', 'running', 'waiting'].includes(task.status))) {
        tasks.ingest(relevant);
        const refreshed = await call('projects.open', { manifestPath: state.project.manifestPath });
        mergeImportedProject(refreshed);
        return relevant;
      }
      await new Promise((r) => setTimeout(r, 350));
    }
    throw new Error(t('genericError'));
  },
  modelViewport,
  showNotice: (msg) => {
    byId('notice').dataset.kind = 'info';
    byId('notice-message').textContent = msg;
    byId('notice').hidden = false;
  },
});

function refreshNodes() {
  refreshNodeControls = true;
  editor.draw();
}

function isDirty() {
  const canvas = current();
  if (!canvas || !state.draft) return false;
  return state.draft.name.trim() !== canvas.name || state.draft.graph !== state.draft.baseGraph;
}

function updateStatus() {
  byId('connection-status').textContent = t(state.connected === null ? 'starting' : state.connected ? 'connected' : 'disconnected');
  document.querySelector('.status-dot').dataset.offline = state.connected === false;
  byId('save-status').textContent = t(state.working ? 'saving' : !state.project ? 'noProject' : isDirty() ? 'unsaved' : 'saved');
  byId('save-button').disabled = state.working || !isDirty() || state.conflict;
  byId('save-button').dataset.dirty = isDirty();
  byId('canvas-name').readOnly = state.working;
  byId('asset-import').disabled = !canEdit();
  byId('add-node').disabled = !canEdit();
  byId('generate').disabled = !canEdit();
  if (!canEdit()) { closeNodePicker(); closeNodeContextMenu(); }
  nodeEditor.setEditable();
  if (panel.dataset.working !== String(!canEdit())) {
    panel.dataset.working = String(!canEdit());
    for (const input of byId('asset-list').querySelectorAll('input[type=checkbox]')) input.disabled = !canEdit();
  }
  renderSelection();
}

function showError(error) {
  const conflictCodes = ['revision_conflict', 'project_conflict', 'outcome-unknown'];
  if (conflictCodes.includes(error.code)) state.conflict = true;
  const errors = {
    revision_conflict: 'conflict', project_conflict: 'conflict', 'outcome-unknown': 'conflict',
    local_io: 'localError', pending_jobs: 'closePending',
  };
  const message = errors[error.code] ? t(errors[error.code]) : error.message || t('genericError');
  delete byId('notice').dataset.kind;
  byId('notice-message').textContent = message;
  byId('notice').hidden = false;
  const dialog = document.querySelector('dialog[open]');
  if (dialog) {
    let line = dialog.querySelector('.dialog-error');
    if (!line) {
      line = element('p', 'issue dialog-error');
      line.setAttribute('role', 'alert');
      dialog.append(line);
    }
    line.textContent = message;
  }
  updateStatus();
}

function clearError() {
  byId('notice').hidden = true;
  for (const line of document.querySelectorAll('.dialog-error')) line.remove();
}

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

async function call(method, payload) {
  try {
    const result = await request(method, payload);
    if (!method.startsWith('desktop.')) state.connected = true;
    return result;
  } catch (error) {
    if (!method.startsWith('desktop.') && ['service-start-failed', 'service-unavailable', 'service-disconnected', 'local_io', 'outcome-unknown'].includes(error.code)) state.connected = false;
    throw error;
  }
}

async function run(action) {
  if (state.working) return false;
  clearError();
  state.working = true;
  updateStatus();
  try {
    await action();
    return true;
  } catch (error) {
    showError(error);
    return false;
  } finally {
    state.working = false;
    updateStatus();
    tasks.render();
  }
}

function selectCanvas(id) {
  state.selectedCanvas = id;
  const canvas = current();
  const graph = canvasGraph(canvas);
  state.draft = canvas ? { name: canvas.name, graph, baseGraph: graph, assetIds: linkedAssets(graph) } : null;
  byId('canvas-name').value = state.draft?.name ?? '';
  const key = canvas ? `${state.project.manifestPath}\n${canvas.canvasId}` : null;
  editor.bind(key, graph, state.project?.assets ?? []);
  tasks.bind(key);
  renderProject();
}

function loadProject(project, preferredCanvas) {
  state.project = project;
  state.assetsById = new Map((project?.assets ?? []).map((asset) => [asset.assetId, asset]));
  state.conflict = false;
  const exists = project?.canvases.some(({ canvasId }) => canvasId === preferredCanvas);
  selectCanvas(exists ? preferredCanvas : project?.canvases[0]?.canvasId ?? null);
}

function renderProject() {
  const { project, selectedCanvas } = state;
  byId('welcome').hidden = !!project;
  byId('canvas-view').hidden = !project;
  byId('tabs').hidden = !project;
  byId('assets-button').disabled = !project;
  for (const id of ['add-node', 'queue-button', 'generate']) byId(id).hidden = !project;
  const projectPath = byId('project-path');
  projectPath.textContent = project ? `${project.name} · ${project.manifestPath}` : '';
  projectPath.title = project?.manifestPath ?? '';
  if (!project) setAssetsVisible(false);
  const tabs = [];
  if (project) {
    for (const canvas of project.canvases) {
      const tab = element('button', 'tab', canvas.name);
      tab.type = 'button';
      tab.title = canvas.name;
      if (canvas.canvasId === selectedCanvas) tab.setAttribute('aria-current', 'page');
      tab.addEventListener('click', () => run(async () => {
        if (canvas.canvasId === state.selectedCanvas) return;
        await save();
        selectCanvas(canvas.canvasId);
      }));
      tabs.push(tab);
    }
    const add = element('button', 'tab tab-new', '+');
    add.type = 'button';
    add.title = t('newCanvas');
    add.setAttribute('aria-label', t('newCanvas'));
    add.addEventListener('click', () => {
      byId('new-canvas-name').value = '';
      openDialog('canvas-dialog');
    });
    tabs.push(add);
  }
  byId('tabs').replaceChildren(...tabs);
  renderCanvasState();
  renderLibrary();
  updateStatus();
}

const kindKey = { image: 'kindImage', model: 'kindModel', video: 'kindVideo', audio: 'kindAudio', mask: 'kindMask' };

function formatFileSize(bytes) {
  if (!Number.isFinite(bytes) || bytes < 0) return '—';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}

function showAssetTooltip(asset, anchor) {
  hoveredAssetId = asset.assetId;
  const rows = [
    [t('kind'), t(kindKey[asset.kind] ?? asset.kind)],
    ...(assetDimensions.has(asset.assetId) ? [[t('assetDimensions'), assetDimensions.get(asset.assetId)]] : []),
    [t('assetFileSize'), formatFileSize(asset.sizeBytes)],
    [t('assetPath'), asset.relativePath],
    [t('assetStatus'), [
      asset.missing ? t('missing') : asset.changedOnDisk ? t('changed') : t('assetNormal'),
      state.draft?.assetIds.has(asset.assetId) ? t('assetInCanvas') : '',
    ].filter(Boolean).join(' · ')],
    ['SHA-256', (asset.sha256 ?? '').slice(0, 12)],
  ];
  const title = element('strong', 'asset-tooltip-title', asset.name);
  const meta = element('dl', 'asset-tooltip-meta');
  for (const [label, value] of rows) {
    meta.append(element('dt', '', label), element('dd', '', value));
  }
  assetTooltip.replaceChildren(title, meta);
  assetTooltip.hidden = false;
  const box = anchor.getBoundingClientRect();
  const panelBox = panel.getBoundingClientRect();
  const tipW = assetTooltip.offsetWidth || 250;
  const tipH = assetTooltip.offsetHeight || 160;
  const left = Math.max(8, panelBox.left - tipW - 10);
  const top = Math.min(Math.max(40, box.top), Math.max(40, window.innerHeight - tipH - 40));
  assetTooltip.style.left = `${left}px`;
  assetTooltip.style.top = `${top}px`;
}

function hideAssetTooltip() {
  hoveredAssetId = null;
  assetTooltip.hidden = true;
}

function linkedAssets(graph) {
  return new Set(graph.nodes.filter((node) => node.kind === 'asset' && node.assetId).map(({ assetId }) => assetId));
}

function syncGraph(graph) {
  if (!state.draft) return;
  if (graph.nodes !== state.draft.graph.nodes) {
    const next = linkedAssets(graph);
    if (next.size !== state.draft.assetIds.size || [...next].some((id) => !state.draft.assetIds.has(id))) {
      state.draft.assetIds = next;
      if (!panel.hidden) renderLibrary();
    }
  }
  state.draft.graph = graph;
  renderCanvasState();
  draftChanged();
}

function renderCanvasState() {
  const graph = state.draft?.graph;
  if (!graph) return;
  byId('canvas-empty').hidden = editor.nodes().size > 0;
  byId('edge-filter').value = graph.edgeFilter;
  byId('zoom-value').textContent = `${Math.round(graph.viewport.zoom * 100)}%`;
}

function renderSelection() {
  const count = chosenNodes.length;
  const sole = count === 1 ? chosenNodes[0] : null;
  const selectedGroup = sole?.kind === 'group' ? sole : null;
  byId('selection-tools').hidden = !count;
  byId('selection-count').textContent = count ? `${t('nodeSelected')} ${count}` : '';
  byId('group-nodes').hidden = count < 2;
  byId('multiview-nodes').hidden = count < 1 || !chosenNodes.every(
    (node) => node.category === 'image' || state.assetsById.get(node.assetId)?.kind === 'image',
  );
  const imagePair = count === 2 && chosenNodes.every((node) => imageTools.isImageNode(node));
  byId('compare-images').hidden = !imagePair;
  byId('collapse-group').hidden = !selectedGroup;
  byId('collapse-group').textContent = t(selectedGroup?.collapsed ? 'expandGroup' : 'collapseGroup');
  for (const button of byId('selection-tools').querySelectorAll('button')) button.disabled = !canEdit();
  byId('undo-canvas').disabled = !canEdit() || !canUndo;
  byId('redo-canvas').disabled = !canEdit() || !canRedo;
}

function renderLibrary() {
  hideAssetTooltip();
  const search = byId('asset-search').value.trim().toLocaleLowerCase(state.settings.language);
  const assets = (state.project?.assets ?? []).filter(({ name, relativePath }) =>
    `${name} ${relativePath}`.toLocaleLowerCase(state.settings.language).includes(search));
  const entries = assets.map((asset) => {
    const entry = element('li', 'asset-entry');
    const thumbBox = element('div', 'asset-thumb-box');
    thumbBox.tabIndex = 0;

    const checkbox = element('input', 'asset-check');
    checkbox.type = 'checkbox';
    checkbox.id = `asset-${asset.assetId}`;
    checkbox.checked = state.draft?.assetIds.has(asset.assetId) ?? false;
    checkbox.disabled = !canEdit();
    checkbox.setAttribute('aria-label', asset.name);
    checkbox.addEventListener('change', () => {
      if (!canEdit()) return;
      if (checkbox.checked) editor.addNode({ kind: 'asset', assetId: asset.assetId });
      else editor.erase(state.draft.graph.nodes.filter((node) => node.kind === 'asset' && node.assetId === asset.assetId).map(({ id }) => id));
    });

    const fallback = () => {
      const badge = element('div', 'asset-thumb-fallback');
      badge.append(element('span', 'asset-kind', t(kindKey[asset.kind] ?? asset.kind)));
      if (asset.missing) badge.append(element('span', 'issue', t('missing')));
      return badge;
    };

    let preview;
    if (['image', 'mask'].includes(asset.kind) && !asset.missing) {
      preview = element('img', 'asset-thumb');
      preview.alt = asset.name;
      preview.crossOrigin = 'anonymous';
      preview.decoding = 'async';
      preview.draggable = false;
      preview.src = `https://media.apeiform.local.invalid/${asset.assetId}${asset.sha256 ? `?v=${encodeURIComponent(asset.sha256)}` : ''}`;
      preview.addEventListener('load', () => {
        if (preview.naturalWidth && preview.naturalHeight) {
          assetDimensions.set(asset.assetId, `${preview.naturalWidth} × ${preview.naturalHeight}`);
          if (hoveredAssetId === asset.assetId && !assetTooltip.hidden) showAssetTooltip(asset, thumbBox);
        }
      }, { once: true });
      preview.addEventListener('error', () => preview.replaceWith(fallback()), { once: true });
    } else {
      preview = fallback();
    }

    const label = element('label', 'asset-caption');
    label.htmlFor = checkbox.id;
    label.append(element('strong', '', asset.name));
    if (asset.missing || asset.changedOnDisk) label.append(element('span', 'issue', t(asset.missing ? 'missing' : 'changed')));

    thumbBox.addEventListener('pointerenter', () => showAssetTooltip(asset, thumbBox));
    thumbBox.addEventListener('pointerleave', () => { if (hoveredAssetId === asset.assetId) hideAssetTooltip(); });
    thumbBox.addEventListener('focusin', () => showAssetTooltip(asset, thumbBox));
    thumbBox.addEventListener('focusout', (event) => {
      if (!thumbBox.contains(event.relatedTarget) && hoveredAssetId === asset.assetId) hideAssetTooltip();
    });

    thumbBox.append(preview, checkbox);
    entry.append(thumbBox, label);
    return entry;
  });
  byId('asset-list').replaceChildren(...entries);
  byId('asset-empty').hidden = !!entries.length;
}

function renderRecents() {
  const rows = state.recents.map((recent) => {
    const button = element('button', 'recent-item');
    button.type = 'button';
    button.title = recent.manifestPath;
    button.append(element('strong', '', recent.name), element('span', 'path', recent.manifestPath));
    button.addEventListener('click', () => run(() => openProject(recent.manifestPath)));
    return button;
  });
  byId('recent-list').replaceChildren(...(rows.length ? rows : [element('p', 'subtle', t('noRecent'))]));
}

function setSettings(settings) {
  state.settings = settings;
  applyLanguage(settings.language);
  document.documentElement.dataset.theme = settings.theme;
  renderProject();
  renderRecents();
  refreshNodes();
  tasks.render();
  draftChanged();
}

async function save() {
  if (!isDirty()) return;
  if (state.conflict) throw new Error(t('conflict'));
  const canvas = current();
  const name = state.draft.name.trim();
  if (!name) throw new Error(t('unnamed'));
  const payload = {
    manifestPath: state.project.manifestPath,
    canvasId: canvas.canvasId,
    expectedRevision: canvas.revision,
    name,
    assetIds: [...state.draft.assetIds],
    graph: state.draft.graph,
  };
  for (let delay = 50; ; delay *= 2) {
    try {
      const project = await call('canvases.save', payload);
      loadProject(project, canvas.canvasId);
      return;
    } catch (error) {
      if (error.code !== 'project_busy' || delay > 200) throw error;
      // Preview reads can briefly hold the project lock. Keep the original revision on retry.
      await new Promise((resolve) => setTimeout(resolve, delay));
    }
  }
}

function draftChanged() {
  clearTimeout(state.timer);
  updateStatus();
  if (state.settings.autoSaveSeconds && isDirty() && !state.conflict) {
    state.timer = setTimeout(function autoSave() {
      if (state.working || nodeEditor.isComposing()) state.timer = setTimeout(autoSave, 500);
      else run(save);
    }, state.settings.autoSaveSeconds * 1000);
  }
}

function openDialog(id) {
  clearError();
  const dialog = byId(id);
  if (!dialog.open) dialog.showModal();
}

async function openProject(path) {
  await save();
  const project = await call('projects.open', { manifestPath: path });
  loadProject(project);
}

async function chooseProject() {
  const selected = await request('desktop.pickProject');
  if (selected) await openProject(selected);
}

function createProjectDialog() {
  byId('project-name').value = '';
  byId('project-folder').value = '';
  openDialog('create-dialog');
}

async function home() {
  await save();
  const recents = await call('projects.recent');
  loadProject(null);
  state.recents = recents;
  renderRecents();
}

function setAssetsVisible(show) {
  panel.hidden = !show;
  byId('assets-button').setAttribute('aria-expanded', String(show));
  if (!show) hideAssetTooltip();
}

function toggleAssets(show = panel.hidden) {
  setAssetsVisible(show);
  if (show) {
    tasks.show(false);
    renderLibrary();
    byId('asset-search').focus();
  }
  else byId('assets-button').focus();
}

async function reload() {
  const project = await call('projects.open', { manifestPath: state.project.manifestPath });
  loadProject(project, state.selectedCanvas);
}

function chooseNodeType(point = editor.center(), toolbar = false) {
  if (!canEdit()) return;
  if (!nodePicker.hidden && toolbar) { closeNodePicker(); return; }
  newNodePosition = point;
  const button = byId('add-node').getBoundingClientRect();
  const canvasBounds = stage.getBoundingClientRect();
  const anchor = toolbar ? { x: button.left - canvasBounds.left, y: button.bottom - canvasBounds.top + 4 } : editor.screen(point);
  const items = providers.localWorkflows().map(({ profile, model }) => {
    const generator = element('button', 'quiet workflow-entry');
    generator.type = 'button';
    generator.append(element('strong', '', model.name),
      element('span', 'subtle', `${t(`generator-${profile.category}`)} · ${profile.name}`));
    generator.addEventListener('click', () => {
      const data = newCanvasNode(profile.category);
      const count = Math.min(8, Math.max(1, model.outputEndpoints?.length ?? model.outputs?.length ?? 1));
      const title = model.name.slice(0, 100).replace(/[\uD800-\uDBFF]$/u, '');
      insertNode({ ...data, title, generator: { ...data.generator, channel: 'provider', providerId: profile.id, model: model.id, count } });
    });
    return generator;
  });
  workflowList.replaceChildren(...items);
  byId('registered-workflows').hidden = !items.length;
  nodePicker.hidden = false;
  byId('add-node').setAttribute('aria-expanded', 'true');
  nodePicker.style.left = `${Math.min(Math.max(10, anchor.x), Math.max(10, stage.clientWidth - nodePicker.offsetWidth - 10))}px`;
  nodePicker.style.top = `${Math.min(Math.max(8, anchor.y), Math.max(8, stage.clientHeight - nodePicker.offsetHeight - 10))}px`;
  nodePicker.querySelector('button')?.focus({ preventScroll: true });
}

function insertNode(data) {
  if (nodePicker.hidden || !canEdit()) return;
  const point = newNodePosition ?? editor.center();
  closeNodePicker();
  const node = editor.addNode(data, point);
  if (node) {
    editor.reveal(node, nodeControlZoom);
    requestAnimationFrame(() => {
      if (editor.selection()[0] === node.id) nodeEditor.focus(node.id);
    });
  }
}

function closeNodePicker() {
  if (nodePicker.hidden) return;
  nodePicker.hidden = true;
  newNodePosition = null;
  byId('add-node').setAttribute('aria-expanded', 'false');
}

function openNodeContextMenu(node, point) {
  if (!canEdit()) return;
  closeNodePicker();
  contextNodeId = node.id;
  const toggleCollapse = contextMenu.querySelector('[data-node-action="toggle-collapse"]');
  toggleCollapse.hidden = node.kind !== 'group';
  if (node.kind === 'group') toggleCollapse.textContent = t(node.collapsed ? 'expandGroup' : 'collapseGroup');
  const isImg = imageTools.isImageNode(node);
  for (const el of contextMenu.querySelectorAll('[data-image-menu-divider], [data-node-action^="img-"]')) {
    el.hidden = !isImg;
  }
  const isModel = modelTools.isModelNode(node);
  for (const el of contextMenu.querySelectorAll('[data-model-menu-divider], [data-node-action^="model-"]')) {
    el.hidden = !isModel;
  }
  contextMenu.hidden = false;
  contextMenu.style.left = `${Math.min(Math.max(8, point.x), Math.max(8, stage.clientWidth - contextMenu.offsetWidth - 8))}px`;
  contextMenu.style.top = `${Math.min(Math.max(8, point.y), Math.max(8, stage.clientHeight - contextMenu.offsetHeight - 8))}px`;
  contextMenu.querySelector('button:not([hidden])')?.focus({ preventScroll: true });
}

function closeNodeContextMenu() {
  if (contextMenu.hidden) return;
  contextMenu.hidden = true;
  contextNodeId = null;
}

function setProjectMenu(open, focus = false) {
  const trigger = byId('project-button');
  projectMenu.hidden = !open;
  trigger.setAttribute('aria-expanded', String(open));
  if (open) projectMenu.querySelector('button').focus({ preventScroll: true });
  else if (focus) trigger.focus({ preventScroll: true });
}

function renderWindowState(maximized) {
  const button = byId('window-maximize');
  const key = maximized ? 'restoreWindow' : 'maximizeWindow';
  button.dataset.maximized = String(!!maximized);
  button.dataset.label = button.dataset.title = key;
  button.setAttribute('aria-label', t(key));
  button.title = t(key);
}

function locateTask(task) {
  const ids = task.outputs.map(({ nodeId }) => nodeId).filter((id) => editor.nodes().has(id));
  if (!ids.length) { showError(new Error(t('missingOutput'))); return; }
  editor.choose(ids);
  editor.fit(ids);
}

function restoreTaskInputs(task) {
  if (!canEdit()) return;
  const position = editor.center();
  const created = [], selection = [];
  let unavailable = false;
  function stageCopy(data) {
    const node = {
      id: crypto.randomUUID(), x: Math.round(position.x + created.length % 3 * 250),
      y: Math.round(position.y + Math.floor(created.length / 3) * 180), width: 220, height: 148, ...data,
    };
    created.push(node);
    selection.push(node.id);
  }
  for (const input of task.inputs) {
    if (input.kind === 'text') stageCopy({ kind: 'text', text: input.text ?? '', ...(input.textRole ? { textRole: input.textRole } : {}) });
    else if (input.assetId && state.assetsById.has(input.assetId) && !state.assetsById.get(input.assetId).missing) {
      stageCopy({ kind: 'asset', assetId: input.assetId });
    } else if (input.dependencyTaskId && editor.nodes().has(input.nodeId)) selection.push(input.nodeId);
    else unavailable = true;
  }
  stageCopy({ kind: 'generator', generator: { ...task.settings } });
  editor.addNodes(created, selection);
  editor.fit(selection);
  if (unavailable) showError(new Error(t('inputsUnavailable')));
}

async function submitSelection() {
  const ids = editor.selection();
  const nodes = ids.map((id) => editor.nodes().get(id));
  const generators = nodes.filter((node) => node?.kind === 'generator');
  if (!generators.length) throw new Error(t('generatorNeeded'));
  if (new Set(generators.map((node) => node.generator?.category)).size > 1) throw new Error(t('mismatchGenerators'));
  if (generators.some((node) => !node.generator?.model)) throw new Error(t('modelNeeded'));
  if (nodes.some((node) => node?.kind === 'asset' && !node.assetId)) throw new Error(t('chooseProjectAsset'));
  for (const gen of generators) {
    if (gen.generator.channel !== 'provider' || !gen.generator.providerId) continue;
    const prof = providers.available(gen.generator.category).find((p) => p.id === gen.generator.providerId);
    const model = prof?.models?.find((m) => m.id === gen.generator.model);
    if (!model?.workflow) continue;
    const plan = resolveWorkflowSlots(model, nodes, state.assetsById);
    if (plan.errors.length) {
      const first = plan.errors[0];
      if (first.status === 'unmapped') {
        throw new Error(`${t('wfUnmappedInput')}: ${first.inputNode.label}`);
      }
      const kindKey = first.status === 'type-mismatch' ? 'wfSlotMismatch' : 'wfSlotMissing';
      throw new Error(`${t(kindKey)}: #${first.node}.${first.input} (${first.source} #${first.index + 1})`);
    }
  }
  await save();
  const issued = await call('tasks.submit', { ...taskScope(), requestId: crypto.randomUUID(), selectedNodeIds: ids });
  tasks.ingest(issued);
  tasks.show(true);
}

byId('project-button').addEventListener('click', () => setProjectMenu(projectMenu.hidden));
byId('menu-new').addEventListener('click', () => { setProjectMenu(false, true); createProjectDialog(); });
byId('menu-open').addEventListener('click', () => { setProjectMenu(false, true); run(chooseProject); });
byId('menu-home').addEventListener('click', () => { setProjectMenu(false, true); run(home); });
byId('menu-exit').addEventListener('click', () => {
  setProjectMenu(false, true);
  request('desktop.requestClose', { exit: true }).catch(showError);
});
byId('save-button').addEventListener('click', () => { setProjectMenu(false, true); run(save); });
for (const [id, action] of [['minimize', 'minimize'], ['maximize', 'toggleMaximize'], ['close', 'close']]) {
  byId(`window-${id}`).addEventListener('click', () => request('desktop.windowAction', { action }).catch(showError));
}
desktopEvents.addEventListener('windowChanged', ({ detail }) => renderWindowState(detail.maximized));
byId('assets-button').addEventListener('click', () => toggleAssets());
byId('add-node').addEventListener('click', () => chooseNodeType(editor.center(), true));
byId('generate').addEventListener('click', () => run(submitSelection));
byId('edge-filter').addEventListener('change', (event) => editor.setEdges(event.target.value));
byId('zoom-in').addEventListener('click', () => editor.zoom(1.2));
byId('zoom-out').addEventListener('click', () => editor.zoom(1 / 1.2));
byId('fit-canvas').addEventListener('click', () => editor.fit());
byId('undo-canvas').addEventListener('click', editor.undo);
byId('redo-canvas').addEventListener('click', editor.redo);
byId('group-nodes').addEventListener('click', () => editor.group(editor.selection(), t('node-group')));
byId('multiview-nodes').addEventListener('click', () => modelTools.openMultiView(chosenNodes));
byId('compare-images').addEventListener('click', () => {
  if (chosenNodes.length === 2) imageTools.openCompare(chosenNodes[0], chosenNodes[1]);
});
byId('delete-nodes').addEventListener('click', () => editor.erase());
byId('collapse-group').addEventListener('click', () => {
  const node = chosenNodes[0];
  if (node) editor.updateNode(node.id, { collapsed: !node.collapsed });
});
for (const option of document.querySelectorAll('[data-add-kind]')) {
  option.addEventListener('click', () => insertNode(newCanvasNode(option.dataset.addKind)));
}
nodePicker.addEventListener('keydown', (event) => {
  if (event.key !== 'Escape') return;
  event.preventDefault();
  closeNodePicker();
  stage.focus({ preventScroll: true });
});
document.addEventListener('pointerdown', (event) => {
  if (!(event.target instanceof Element)) return;
  if (!event.target.closest('#node-picker, #add-node')) closeNodePicker();
  if (!event.target.closest('#node-context-menu')) closeNodeContextMenu();
  if (!event.target.closest('#project-control')) setProjectMenu(false);
}, true);
contextMenu.addEventListener('click', (event) => {
  const button = event.target instanceof Element ? event.target.closest('[data-node-action]') : null;
  if (!button || !contextNodeId) return;
  const targetId = contextNodeId;
  const action = button.dataset.nodeAction;
  closeNodeContextMenu();
  const node = editor.nodes().get(targetId);
  if (!node) return;
  if (action === 'rename') {
    editor.reveal(node, nodeControlZoom);
    requestAnimationFrame(() => nodeEditor.beginRename(targetId));
  } else if (action === 'toggle-collapse') {
    editor.updateNode(targetId, { collapsed: !node.collapsed });
  } else if (action === 'delete') {
    editor.erase();
  } else if (action === 'img-preview') {
    imageTools.openPreview(node);
  } else if (action === 'img-edit') {
    imageTools.openEdit(node);
  } else if (action === 'img-mask') {
    imageTools.openMaskEditor(node);
  } else if (action === 'img-upscale') {
    imageTools.openUpscale(node);
  } else if (action === 'img-outpaint') {
    imageTools.openOutpaint(node);
  } else if (action === 'img-bgremove') {
    imageTools.openBgRemove(node);
  } else if (action === 'img-convert') {
    imageTools.openConvert(node);
  } else if (action === 'model-inspect') {
    modelTools.openInspector(node);
  } else if (action === 'model-convert') {
    modelTools.openConvert(node);
  } else if (action === 'model-highpoly') {
    modelTools.createModelOperationNode(node, 'highpoly');
  } else if (action === 'model-retopo') {
    modelTools.createModelOperationNode(node, 'retopo');
  } else if (action === 'model-rig') {
    modelTools.createModelOperationNode(node, 'rig');
  }
});
contextMenu.addEventListener('keydown', (event) => {
  if (event.key !== 'Escape') return;
  event.preventDefault();
  closeNodeContextMenu();
  stage.focus({ preventScroll: true });
});
panel.addEventListener('scroll', hideAssetTooltip);
document.addEventListener('focusin', (event) => {
  if (!projectMenu.hidden && !byId('project-control').contains(event.target)) setProjectMenu(false);
});
document.addEventListener('keydown', (event) => {
  if (event.key !== 'Escape' || event.defaultPrevented || document.querySelector('dialog[open]')) return;
  if (!contextMenu.hidden) closeNodeContextMenu();
  else if (!projectMenu.hidden) setProjectMenu(false, true);
  else if (!panel.hidden) toggleAssets(false);
  else if (!byId('task-panel').hidden) { tasks.show(false); byId('queue-button').focus(); }
});
byId('notice-close').addEventListener('click', clearError);
byId('asset-search').addEventListener('input', renderLibrary);
byId('refresh-button').addEventListener('click', () => isDirty() ? openDialog('reload-dialog') : run(reload));
byId('reload-dialog').addEventListener('close', (event) => {
  if (event.currentTarget.returnValue === 'reload') run(reload);
  event.currentTarget.returnValue = '';
});
byId('canvas-name').addEventListener('input', (event) => {
  if (!state.draft) return;
  state.draft.name = event.target.value;
  draftChanged();
});
byId('pick-folder').addEventListener('click', () => run(async () => {
  byId('project-folder').value = await request('desktop.pickFolder') ?? '';
}));
byId('project-create-form').addEventListener('submit', (event) => {
  event.preventDefault();
  run(async () => {
    const directory = byId('project-folder').value;
    const name = byId('project-name').value.trim();
    if (!directory) throw new Error(t('pickEmptyFolder'));
    if (!name) throw new Error(t('unnamed'));
    await save();
    const project = await call('projects.create', { directory, name });
    loadProject(project);
    byId('create-dialog').close();
  });
});
byId('canvas-create-form').addEventListener('submit', (event) => {
  event.preventDefault();
  run(async () => {
    const name = byId('new-canvas-name').value.trim();
    if (!name) throw new Error(t('unnamed'));
    await save();
    const old = new Set(state.project.canvases.map(({ canvasId }) => canvasId));
    const project = await call('canvases.create', { manifestPath: state.project.manifestPath, name });
    loadProject(project, project.canvases.find(({ canvasId }) => !old.has(canvasId))?.canvasId);
    byId('canvas-dialog').close();
  });
});
byId('asset-import').addEventListener('click', () => run(async () => {
  const kind = byId('asset-kind').value;
  const sourcePath = await request('desktop.pickAsset', { kind });
  if (!sourcePath) return;
  await save();
  const project = await call('assets.import', { manifestPath: state.project.manifestPath, sourcePath, kind });
  loadProject(project, state.selectedCanvas);
}));
byId('preferences-button').addEventListener('click', () => {
  byId('setting-language').value = state.settings.language;
  byId('setting-theme').value = state.settings.theme;
  byId('setting-auto-save').value = state.settings.autoSaveSeconds;
  byId('setting-edit-aux-nodes').checked = !!state.settings.createEditAuxNodes;
  byId('setting-model-keymap').value = state.settings.modelKeymap || 'maya';
  openDialog('settings-dialog');
});
byId('settings-providers').addEventListener('click', () => {
  byId('settings-dialog').close();
  void providers.open().catch(showError);
});
byId('settings-form').addEventListener('submit', (event) => {
  event.preventDefault();
  run(async () => {
    const autoSaveSeconds = Number(byId('setting-auto-save').value);
    if (autoSaveSeconds > 0 && autoSaveSeconds < 5) throw new Error(t('autoSaveHint'));
    setSettings(await request('desktop.savePreferences', {
      language: byId('setting-language').value,
      theme: byId('setting-theme').value,
      autoSaveSeconds,
      createEditAuxNodes: byId('setting-edit-aux-nodes').checked,
      modelKeymap: byId('setting-model-keymap').value,
    }));
    byId('settings-dialog').close();
  });
});
for (const dismiss of document.querySelectorAll('[data-dismiss]')) {
  dismiss.addEventListener('click', () => byId(dismiss.dataset.dismiss).close());
}

document.addEventListener('keydown', (event) => {
  if (!event.ctrlKey || event.altKey || event.metaKey || event.isComposing || document.querySelector('dialog[open]')) return;
  const key = event.key.toLowerCase();
  if (!['s', 'n', 'o'].includes(key)) return;
  event.preventDefault();
  if (key === 's') run(save);
  if (key === 'n') createProjectDialog();
  if (key === 'o') run(chooseProject);
});

desktopEvents.addEventListener('prepareClose', async ({ detail }) => {
  const approved = await run(save);
  try {
    await request('desktop.finishClose', { exit: detail.exit, approved });
  } catch (error) {
    showError(error);
  }
});

desktopEvents.addEventListener('locateTask', ({ detail }) => {
  run(async () => {
    const scope = taskScope();
    if (scope?.manifestPath !== detail.manifestPath || scope.canvasId !== detail.canvasId) {
      await save();
      if (scope?.manifestPath !== detail.manifestPath) {
        const project = await call('projects.open', { manifestPath: detail.manifestPath });
        loadProject(project, detail.canvasId);
      } else selectCanvas(detail.canvasId);
    }
    await tasks.refresh();
  }).then((ok) => {
    if (!ok) return;
    tasks.show(true);
    const task = tasks.tasks().find((candidate) => candidate.taskId === detail.taskId);
    if (task) locateTask(task);
  });
});

setSettings(state.settings);
run(async () => {
  const { initialProject, settings, maximized } = await request('desktop.ready');
  setSettings(settings);
  renderWindowState(maximized);
  state.recents = await call('projects.recent');
  void providers.refresh().catch(showError);
  renderRecents();
  if (initialProject) await openProject(initialProject);
}).then((ok) => {
  if (!ok && state.connected === null) {
    state.connected = false;
    updateStatus();
  }
});
