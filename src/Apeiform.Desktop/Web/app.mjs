import { desktopEvents, request, requestWithFiles } from './bridge.mjs';
import { createCanvasEditor } from './canvas-editor.mjs';
import { canvasGraph, collectUpstreamNodeIds, sceneFrom } from './canvas-model.mjs';
import { applyLanguage, translate } from './locale.mjs';
import {
  clearMultiViewSlotData, defaultMultiViewData, filledMultiViewSlots,
  setMultiViewSlot, viewPromptFor, viewsForMode,
} from './multiview-config.mjs';
import { createProvidersPane } from './providers-pane.mjs';
import { createNodeEditor, newCanvasNode, nodeControlZoom } from './node-editor.mjs';
import { createTasksPane } from './tasks-pane.mjs';
import { createImageTools } from './image-tools.mjs';
import { createModelViewportEngine } from './model-viewport.mjs';
import { createModelTools } from './model-tools.mjs';
import { createVideoTools } from './video-tools.mjs';
import { resolveWorkflowSlots } from './workflow-utils.mjs';
import { initDialogWindows, prepareDialogWindow } from './dialog-window.mjs';
import { createAgentPane } from './agent-pane.mjs';
import { createSettingsPane } from './settings-pane.mjs';
import { createManifestPane } from './manifest-pane.mjs';
import {
  buildAgentPrompt, channelNodeAvailability, nextModelingItemCode, normalizeAgentTaskData,
  parseBatchModelingInstructions, parseModelingInstructions, resultNodePlan,
} from './agent-node.mjs';

const byId = (id) => document.getElementById(id);
const state = {
  settings: {
    language: 'zh-CN', theme: 'dark', autoSaveSeconds: 30, createEditAuxNodes: false,
    modelKeymap: 'maya', videoPlayback: 'manual', ffmpegPath: null, agentPanelWidth: 420,
  },
  project: null, selectedCanvas: null, draft: null, recents: [], assetsById: new Map(),
  appInfo: { appVersion: '0.7.5', dataDirectory: '' },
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
let contextWorldPoint = null;
let hoveredAssetId = null;
let refreshNodeControls = false;
let chosenNodes = [], canUndo = false, canRedo = false;
const syncedMultiViewOutputs = new Set();
let syncingMvQueue = false;
const canEdit = () => !!state.draft && !state.working && !state.conflict;
const taskScope = () => state.project && state.selectedCanvas ? {
  manifestPath: state.project.manifestPath, canvasId: state.selectedCanvas,
} : null;

const editor = createCanvasEditor({
  surface: stage, gpuLayer: byId('canvas-gpu'), lineLayer: byId('canvas-lines'), textLayer: byId('canvas-labels'),
  text: t, canEdit, onAdd: chooseNodeType, onContextMenu: openNodeContextMenu,
  onDropAsset: handleDropAsset,
  onDropFiles: (files, world) => {
    if (!canEdit()) return;
    let firstNode = null;
    void run(async () => { firstNode = await handleDropFiles(files, world); }).then((ok) => {
      if (ok && firstNode) editor.reveal(firstNode, nodeControlZoom);
    });
  },
  onAssignMultiViewSlot: assignMultiViewSlot,
  onAssignKeyframeSlot: assignKeyframeSlot,
  onNodesRemoved: (count) => {
    const notice = byId('notice');
    notice.dataset.kind = 'info';
    byId('notice-message').textContent = t('nodesRemovedUndoable').replace('{count}', String(count));
    notice.hidden = false;
  },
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
    agentPane?.onSelectionChanged(nodes);
    syncSelectionToBackend(nodes);
    if ([...editor.nodes().values()].some((n) => n.kind === 'generator' && n.generator?.channel === 'provider')) {
      refreshNodes();
    }
  },
});
const tasks = createTasksPane({
  byId, text: t, element, call, run, scope: taskScope, busy: () => state.working,
  onTasks: (next) => {
    editor.setTasks(next);
    renderCanvasState();
    void syncMultiViewOutputs(next);
  },
  onShow: () => setAssetsVisible(false),
  onLocate: locateTask, onRestore: restoreTaskInputs, onOpenGenerator: openGeneratorForTasks,
  canRun: (task) => providers.canRun(task.provider), openDialog,
});
let settingsPane = null;
const providers = createProvidersPane({
  byId,
  text: t,
  call,
  openDialog,
  onChange: () => {
    tasks.render();
    refreshNodes();
    settingsPane?.refreshProviderSummary?.();
  },
  onBalanceChange: () => { refreshNodes(); },
});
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
  getSelection: () => chosenNodes, getAssets: () => state.assetsById,
  getTasks: () => tasks.tasks(),
  getProviderBalance: providers.getBalanceState,
  ensureProviderBalance: providers.ensureBalance,
  modelViewport, onOpenNodeHistory: openNodeHistory,
  getVideoPlayback: () => state.settings.videoPlayback || 'manual',
  onInspectAudioWave: inspectAudioWave,
  onImageTool: handleImageToolAction,
  onModelTool: handleModelToolAction,
  onVideoTool: handleVideoToolAction,
  onAudioTool: handleAudioToolAction,
  onAssignMultiViewSlot: assignMultiViewSlot,
  onDropFileToMultiViewSlot: (mvNodeId, viewKey, files) => {
    if (!canEdit()) return;
    void run(() => handleDropFilesToMultiViewSlot(mvNodeId, viewKey, files));
  },
  onClearMultiViewSlot: clearMultiViewSlot,
  onAssignKeyframeSlot: assignKeyframeSlot,
  onDropFileToKeyframeSlot: (kfNodeId, slotKey, files) => {
    if (!canEdit()) return;
    void run(() => handleDropFilesToKeyframeSlot(kfNodeId, slotKey, files));
  },
  onClearKeyframeSlot: clearKeyframeSlot,
  onImportAssetNode: (nodeId, kind) => {
    if (canEdit()) void importAssetIntoNode(nodeId, kind).catch(showError);
  },
  onRetryTask: (task) => void tasks.retryTask(task.taskId),
  onEditTask: (task) => editTaskParameters(task),
  onViewTask: (task) => tasks.focusTask(task.taskId),
  canRunTask: (task) => providers.canRun(task.provider),
  onClearSelection: () => editor.choose([]),
  getManifestOverview: (manifestId) => manifestPane.getOverview(manifestId),
  getAgentChannels: () => agentPane?.getChannels?.() ?? [],
  getCurrentAgentChannel: () => agentPane?.getCurrentChannelId?.() ?? '',
  getCurrentAgentModel: () => agentPane?.getCurrentModelId?.() ?? '',
  onRunAgentNode: (node) => void handleRunAgentNode(node),
  onStopAgentNode: (node) => void handleStopAgentNode(node),
});

const manifestPane = createManifestPane({
  byId,
  text: t,
  element,
  call,
  getProject: () => state.project,
  getCanvasId: () => state.selectedCanvas,
  getAssets: () => state.assetsById,
  openDialog,
  showNotice: (msg, kind = 'info') => {
    if (kind === 'error') delete byId('notice').dataset.kind;
    else byId('notice').dataset.kind = kind;
    byId('notice-message').textContent = msg;
    byId('notice').hidden = false;
  },
  onManifestChanged: () => refreshNodes(),
  onAttachItemsToAgent: (items, manifestName) => agentPane.attachManifestItems(items, manifestName),
});

const agentPane = createAgentPane({
  byId,
  text: t,
  element,
  call,
  getProject: () => state.project,
  getCanvasId: () => state.selectedCanvas,
  getAssets: () => state.assetsById,
  getSelectedNodes: () => chosenNodes,
  getCanvasNode: (id) => editor.nodes().get(id) ?? null,
  getManifestOverview: (manifestId) => manifestPane.getOverview(manifestId),
  getPanelWidth: () => state.settings.agentPanelWidth,
  savePanelWidth: async (width) => {
    state.settings = { ...state.settings, agentPanelWidth: width };
    try {
      const saved = await request('desktop.savePreferences', {
        ...state.settings,
        theme: 'dark',
        agentPanelWidth: width,
      });
      state.settings = { ...saved, theme: 'dark' };
    } catch {
      // Non-fatal if preference save fails during resize
    }
  },
  openDialog,
  onOpenAgentSettings: () => settingsPane.open('agents'),
  onAgentCanvasMutated: (change) => void handleAgentCanvasMutated(change),
  onAgentCanvasUndone: (result) => handleAgentCanvasUndone(result),
  onLocateCanvasNode: (nodeId) => locateCanvasNodeById(nodeId),
  showNotice: (msg, kind = 'info') => {
    if (kind === 'error') delete byId('notice').dataset.kind;
    else byId('notice').dataset.kind = kind;
    byId('notice-message').textContent = msg;
    byId('notice').hidden = false;
  },
});

let selectionSyncTimer = null;
function syncSelectionToBackend(nodes) {
  if (!state.project?.manifestPath || !state.selectedCanvas) return;
  clearTimeout(selectionSyncTimer);
  const manifestPath = state.project.manifestPath;
  const canvasId = state.selectedCanvas;
  const selectedNodeIds = (nodes ?? []).map((n) => n.id).filter(Boolean);
  selectionSyncTimer = setTimeout(() => {
    if (state.project?.manifestPath !== manifestPath || state.selectedCanvas !== canvasId) return;
    void call('agents.canvas.selection', { manifestPath, canvasId, selectedNodeIds }).catch(() => {});
  }, 180);
}

let agentRefreshInFlight = false;
let pendingAgentHighlight = null;
async function handleAgentCanvasMutated(change) {
  if (!state.project?.manifestPath || !change) return;
  pendingAgentHighlight = {
    added: [...(pendingAgentHighlight?.added ?? []), ...(change.addedNodeIds ?? [])],
    modified: [...(pendingAgentHighlight?.modified ?? []), ...(change.modifiedNodeIds ?? [])],
    manifestChanged: Boolean(pendingAgentHighlight?.manifestChanged || (change.manifestItemsChanged ?? 0) > 0),
    targetCanvasId: change.canvasId || state.selectedCanvas,
  };
  if (agentRefreshInFlight) return;
  agentRefreshInFlight = true;
  try {
    while (pendingAgentHighlight) {
      const batch = pendingAgentHighlight;
      pendingAgentHighlight = null;
      if (isDirty()) {
        byId('notice').dataset.kind = 'info';
        byId('notice-message').textContent = t('agentCanvasExternalChangeDirty');
        byId('notice').hidden = false;
        continue;
      }
      const prevViewport = state.draft?.graph?.viewport ? { ...state.draft.graph.viewport } : null;
      const refreshed = await call('projects.open', { manifestPath: state.project.manifestPath });
      if (!state.project || state.project.manifestPath !== refreshed.manifestPath) break;
      loadProject(refreshed, batch.targetCanvasId || state.selectedCanvas);
      if (prevViewport && state.draft?.graph) {
        const preserved = { ...state.draft.graph, viewport: prevViewport };
        state.draft.graph = preserved;
        state.draft.baseGraph = preserved;
        editor.bind(`${state.project.manifestPath}\n${state.selectedCanvas}`, preserved, state.project.assets ?? []);
        renderCanvasState();
      }
      if (batch.added.length || batch.modified.length) {
        editor.setAgentHighlights(batch.added, batch.modified);
      }
      void manifestPane.refreshAll();
    }
  } catch {
    // Non-fatal transient refresh error
  } finally {
    agentRefreshInFlight = false;
  }
}

function handleAgentCanvasUndone(result) {
  if (!result?.project) return;
  const prevViewport = state.draft?.graph?.viewport ? { ...state.draft.graph.viewport } : null;
  loadProject(result.project, result.canvasId || state.selectedCanvas);
  if (prevViewport && state.draft?.graph) {
    const preserved = { ...state.draft.graph, viewport: prevViewport };
    state.draft.graph = preserved;
    state.draft.baseGraph = preserved;
    editor.bind(`${state.project.manifestPath}\n${state.selectedCanvas}`, preserved, state.project.assets ?? []);
    renderCanvasState();
  }
  const undoneIds = [
    ...(result.turnSummary?.createdNodeIds ?? []),
    ...(result.turnSummary?.modifiedNodeIds ?? []),
  ];
  editor.clearAgentHighlights(undoneIds.length ? undoneIds : null);
  void manifestPane.refreshAll();
}

function locateCanvasNodeById(nodeId) {
  const node = editor.nodes().get(nodeId);
  if (!node) return;
  editor.choose([nodeId]);
  editor.reveal(node, nodeControlZoom);
}

settingsPane = createSettingsPane({
  byId,
  text: t,
  element,
  call,
  request,
  openDialog,
  getSettings: () => state.settings,
  saveSettings: async (next) => run(async () => {
    const autoSaveSeconds = Number(next.autoSaveSeconds);
    if (autoSaveSeconds > 0 && autoSaveSeconds < 5) throw new Error(t('autoSaveHint'));
    setSettings(await request('desktop.savePreferences', {
      language: next.language,
      theme: 'dark',
      autoSaveSeconds,
      createEditAuxNodes: Boolean(next.createEditAuxNodes),
      modelKeymap: next.modelKeymap || 'maya',
      videoPlayback: next.videoPlayback || 'manual',
      ffmpegPath: next.ffmpegPath || null,
      agentPanelWidth: state.settings.agentPanelWidth || 420,
    }));
  }),
  getAppInfo: () => state.appInfo,
  getProject: () => state.project,
  getProviderSummary: () => ({
    image: providers.available('image').length,
    model: providers.available('model').length,
    video: providers.available('video').length,
  }),
  onProvidersTabOpened: () => void providers.refresh().catch(showError),
  onTabChanged: () => providers.clearFeedback?.(),
  showNotice: (msg, kind = 'info') => {
    if (kind === 'error') delete byId('notice').dataset.kind;
    else byId('notice').dataset.kind = kind;
    byId('notice-message').textContent = msg;
    byId('notice').hidden = false;
  },
  onChannelsChanged: (list) => {
    agentPane.setChannels(list);
    refreshNodes();
  },
});

function handleImageToolAction(action, node) {
  if (!node) return;
  if (action === 'img-preview') imageTools.openPreview(node);
  else if (action === 'img-edit') { if (canEdit()) imageTools.openEdit(node); }
  else if (action === 'img-mask') { if (canEdit()) imageTools.openMaskEditor(node); }
  else if (action === 'img-upscale') { if (canEdit()) imageTools.openUpscale(node); }
  else if (action === 'img-outpaint') { if (canEdit()) imageTools.openOutpaint(node); }
  else if (action === 'img-bgremove') { if (canEdit()) imageTools.openBgRemove(node); }
  else if (action === 'img-convert') { if (canEdit()) imageTools.openConvert(node); }
}

function handleModelToolAction(action, node) {
  if (!node) return;
  if (action === 'model-inspect') modelTools.openInspector(node);
  else if (action === 'model-convert') { if (canEdit()) modelTools.openConvert(node); }
  else if (action === 'model-texture') { if (canEdit()) modelTools.createModelOperationNode(node, 'texture'); }
  else if (action === 'model-highpoly') { if (canEdit()) modelTools.createModelOperationNode(node, 'highpoly'); }
  else if (action === 'model-retopo') { if (canEdit()) modelTools.createModelOperationNode(node, 'retopo'); }
  else if (action === 'model-rig') { if (canEdit()) modelTools.createModelOperationNode(node, 'rig'); }
  else if (action === 'model-animate') { if (canEdit()) modelTools.createModelOperationNode(node, 'animate'); }
  else if (action === 'model-segment') { if (canEdit()) modelTools.createModelOperationNode(node, 'segment'); }
  else if (action === 'model-smart-uv') { if (canEdit()) modelTools.createModelOperationNode(node, 'smart_uv'); }
}

const audioWaveCache = new Map();
function inspectAudioWave(assetId, sha) {
  const manifestPath = state.project?.manifestPath;
  if (!manifestPath || !assetId) return Promise.resolve(null);
  const key = `${assetId}:${sha ?? ''}`;
  if (audioWaveCache.has(key)) return audioWaveCache.get(key);
  const promise = call('media.inspect', { manifestPath, assetId })
    .then((res) => (Array.isArray(res?.waveformPeaks) ? res.waveformPeaks : null))
    .catch(() => null);
  audioWaveCache.set(key, promise);
  return promise;
}

function handleVideoToolAction(action, node) {
  if (!node) return;
  if (action === 'vid-inspect') void videoTools.openVideoPlayer(node);
  else if (action === 'vid-edit') { if (canEdit()) void videoTools.openVideoEdit(node); }
  else if (action === 'vid-extend') { if (canEdit()) videoTools.openVideoExtend(node); }
  else if (action === 'vid-enhance') { if (canEdit()) videoTools.openVideoEnhance(node); }
  else if (action === 'vid-roughcut') { if (canEdit()) void videoTools.openRoughCut([node]); }
  else if (action === 'vid-audio') { if (canEdit()) videoTools.openMediaConvert(node, null, 'extract_audio'); }
  else if (action === 'vid-convert') { if (canEdit()) videoTools.openMediaConvert(node, null, 'convert'); }
  else if (action === 'vid-op-edit') { if (canEdit()) videoTools.createIndependentVideoNode('video_edit', node, state.assetsById.get(node.assetId)); }
  else if (action === 'vid-op-extend') { if (canEdit()) videoTools.createIndependentVideoNode('video_extend', node, state.assetsById.get(node.assetId)); }
}

function handleAudioToolAction(action, node) {
  if (!node) return;
  if (action === 'aud-inspect') void videoTools.openAudioInspector(node);
  else if (action === 'aud-convert') { if (canEdit()) videoTools.openMediaConvert(node, null, 'convert'); }
}

function detachDeletedAsset(assetId) {
  if (!state.draft?.graph || !state.project) return;
  const oldNodes = state.draft.graph.nodes ?? [];
  const nextNodes = [];
  for (const n of oldNodes) {
    if ((n.kind === 'asset' || n.kind === 'task-output') && n.assetId === assetId) continue;
    let nextNode = n;
    if (n.kind === 'multiview' && n.multiView?.slots) {
      const nextSlots = n.multiView.slots.filter((s) => s?.assetId !== assetId);
      if (nextSlots.length !== n.multiView.slots.length) {
        nextNode = { ...nextNode, multiView: { ...n.multiView, slots: nextSlots } };
      }
    }
    if (n.kind === 'keyframe-pair' && n.keyframes &&
        (n.keyframes.firstAssetId === assetId || n.keyframes.lastAssetId === assetId)) {
      nextNode = {
        ...nextNode,
        keyframes: {
          firstAssetId: n.keyframes.firstAssetId === assetId ? null : n.keyframes.firstAssetId,
          lastAssetId: n.keyframes.lastAssetId === assetId ? null : n.keyframes.lastAssetId,
        },
      };
    }
    nextNodes.push(nextNode);
  }
  const nextGraph = { ...state.draft.graph, nodes: nextNodes };
  state.draft.graph = nextGraph;
  state.draft.assetIds = linkedAssets(nextGraph);
  const storedCanvas = current();
  if (storedCanvas?.graph) {
    state.draft.baseGraph = JSON.stringify(storedCanvas.graph);
  }
  editor.bind(`${state.project.manifestPath}\n${state.selectedCanvas}`, nextGraph, state.project.assets ?? []);
  renderCanvasState();
  draftChanged();
}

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

const videoTools = createVideoTools({
  byId,
  call,
  run,
  text: t,
  element,
  openDialog,
  profiles: providers.available,
  activeManifest: () => state.project?.manifestPath,
  getAssets: () => state.assetsById,
  getScene: () => (state.draft ? sceneFrom(state.draft.graph, tasks.tasks()) : null),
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
  applyProjectSnapshot: mergeImportedProject,
  detachDeletedAsset,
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
  }
  renderSelection();
}

function showError(error) {
  const conflictCodes = ['revision_conflict', 'project_conflict', 'outcome-unknown'];
  if (conflictCodes.includes(error.code)) state.conflict = true;
  const errors = {
    revision_conflict: 'conflict', project_conflict: 'conflict', 'outcome-unknown': 'conflict',
    local_io: 'localError', pending_jobs: 'closePending',
    'ui-auth-required': 'uiAuthRequired', 'ui-auth-mismatch': 'uiAuthMismatch', 'ui-auth-unavailable': 'uiAuthUnavailable',
  };
  const message = errors[error.code] ? t(errors[error.code]) : error.message || t('genericError');
  const resolved = error.code === 'missing-prompt' ? (error.message || t('failedMissingPrompt')) : message;
  delete byId('notice').dataset.kind;
  const reopen = byId('notice-reopen');
  if (reopen) reopen.hidden = true;
  byId('notice-message').textContent = resolved;
  byId('notice').hidden = false;
  const dialog = document.querySelector('dialog[open]');
  if (dialog) {
    let line = dialog.querySelector('.dialog-error');
    if (!line) {
      line = element('p', 'issue dialog-error');
      line.setAttribute('role', 'alert');
      dialog.append(line);
    }
    line.textContent = resolved;
  }
  updateStatus();
}

function clearError() {
  clearTimeout(noticeHideTimer);
  byId('notice').hidden = true;
  const reopen = byId('notice-reopen');
  if (reopen) reopen.hidden = true;
  lastNoticeText = '';
  for (const line of document.querySelectorAll('.dialog-error')) line.remove();
}

const noticeEl = byId('notice');
const noticeMessageEl = byId('notice-message');
const noticeReopenEl = byId('notice-reopen');
let noticeHideTimer = null;
let lastNoticeText = '';
const noticeAutoHideMs = 8000;
function scheduleNoticeAutoHide() {
  clearTimeout(noticeHideTimer);
  if (!noticeEl || noticeEl.hidden) return;
  const message = (noticeMessageEl?.textContent || '').trim();
  const isError = !noticeEl.dataset.kind || noticeEl.dataset.kind === 'error';
  if (isError && message) lastNoticeText = message;
  if (noticeReopenEl) noticeReopenEl.hidden = true;
  noticeHideTimer = setTimeout(() => {
    if (noticeEl.hidden) return;
    noticeEl.hidden = true;
    if (isError && noticeReopenEl && lastNoticeText) {
      noticeReopenEl.hidden = false;
      noticeReopenEl.title = lastNoticeText;
      noticeReopenEl.setAttribute('aria-label', `${t('errorDetails')}: ${lastNoticeText}`);
    }
  }, noticeAutoHideMs);
}
const noticeObserver = new MutationObserver(scheduleNoticeAutoHide);
if (noticeEl) noticeObserver.observe(noticeEl, { attributes: true, attributeFilter: ['hidden', 'data-kind'] });
if (noticeMessageEl) noticeObserver.observe(noticeMessageEl, { childList: true, characterData: true, subtree: true });
noticeReopenEl?.addEventListener('click', () => {
  if (!lastNoticeText) return;
  if (noticeReopenEl) noticeReopenEl.hidden = true;
  if (noticeEl) delete noticeEl.dataset.kind;
  if (noticeMessageEl) noticeMessageEl.textContent = lastNoticeText;
  if (noticeEl) noticeEl.hidden = false;
});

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
  syncedMultiViewOutputs.clear();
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
  const prevManifest = state.project?.manifestPath ?? null;
  state.project = project;
  state.assetsById = new Map((project?.assets ?? []).map((asset) => [asset.assetId, asset]));
  state.conflict = false;
  const exists = project?.canvases.some(({ canvasId }) => canvasId === preferredCanvas);
  selectCanvas(exists ? preferredCanvas : project?.canvases[0]?.canvasId ?? null);
  if ((project?.manifestPath ?? null) !== prevManifest) {
    agentPane.onProjectChanged();
    void manifestPane.refreshAll();
  }
}

function agentSourceNodes(agentNode) {
  const graph = current()?.graph ?? state.draft?.graph;
  const incomingIds = new Set((graph?.edges ?? []).filter((edge) => edge.to === agentNode.id).map((edge) => edge.from));
  for (const node of chosenNodes ?? []) {
    if (node?.id && node.id !== agentNode.id) incomingIds.add(node.id);
  }
  const allowed = new Set(['text', 'asset', 'task-output', 'multiview']);
  return [...incomingIds]
    .map((id) => editor.nodes().get(id))
    .filter((node) => node && node.id !== agentNode.id && allowed.has(node.kind));
}

function reserveFreeNodePosition(occupied, preferredX, preferredY, width, height) {
  const gap = 24;
  const overlaps = (x, y) => occupied.some((node) =>
    x + width + gap > node.x && node.x + node.width + gap > x &&
    y + height + gap > node.y && node.y + node.height + gap > y);
  let position = null;
  for (let row = 0; row < 24 && !position; row++) {
    for (let column = 0; column < 8; column++) {
      const x = Math.round(preferredX + column * (width + gap));
      const y = Math.round(preferredY + row * (height + gap));
      if (overlaps(x, y)) continue;
      position = { x, y };
      break;
    }
  }
  if (!position) {
    position = {
      x: Math.round(preferredX + 8 * (width + gap)),
      y: Math.round(preferredY + 24 * (height + gap)),
    };
  }
  occupied.push({ x: position.x, y: position.y, width, height });
  return position;
}

function ensureAgentEdges(agentNodeId, sourceNodes, targetIds = []) {
  const existing = state.draft?.graph?.edges ?? [];
  const seen = new Set(existing.map((edge) => `${edge.from}\n${edge.to}\n${edge.kind}`));
  const next = [];
  for (const source of sourceNodes) {
    const kind = source.kind === 'text' ? 'text' : 'reference';
    const key = `${source.id}\n${agentNodeId}\n${kind}`;
    if (!seen.has(key)) {
      seen.add(key);
      next.push({ from: source.id, to: agentNodeId, kind });
    }
  }
  for (const targetId of targetIds) {
    if (!targetId || targetId === agentNodeId) continue;
    const key = `${agentNodeId}\n${targetId}\nworkflow`;
    if (!seen.has(key)) {
      seen.add(key);
      next.push({ from: agentNodeId, to: targetId, kind: 'workflow' });
    }
  }
  if (next.length) editor.addNodesWithEdges([], next, [agentNodeId]);
}

async function ensureInternalManifest(task) {
  const manifestPath = state.project.manifestPath;
  let manifestId = task.internalManifestId;
  if (manifestId) {
    try {
      await call('manifest.get', { manifestPath, manifestId });
    } catch {
      manifestId = null;
    }
  }
  if (!manifestId) {
    const manifest = await call('manifest.create', {
      manifestPath,
      name: `内部建模数据 · ${new Date().toLocaleString()}`,
      canvasId: state.selectedCanvas,
      gridUnitMeters: 0.25,
      coordinatePreset: 'blender',
      notes: '由 Agent 节点自动维护，仅用于保存 Blender 建模参数与结果，不对应画布节点。',
      source: 'agent',
    });
    manifestId = manifest.manifestId;
  }
  return manifestId;
}

async function ensureInternalModelingData(task, sources, agentNode, modeling) {
  const manifestPath = state.project.manifestPath;
  const manifestId = await ensureInternalManifest(task);
  const item = await call('manifest.item.create', {
    manifestPath,
    manifestId,
    source: 'agent',
    changeNote: 'Agent 节点发起 Blender 建模',
    item: {
      code: nextModelingItemCode(task.runCount),
      name: modeling.name,
      category: 'A',
      subCategory: modeling.templateType,
      dimensions: { length: modeling.length, width: modeling.width, height: modeling.height, unit: 'm' },
      pivot: { convention: 'bottom_center' },
      source: { route: 'custom_modeling', originNote: 'Agent 节点 Blender 参数化建模' },
      status: 'modeling',
      linkedNodeIds: sources.map((source) => source.id),
      notes: task.instructions || '',
    },
  });
  return { manifestId, itemId: item.itemId };
}

async function ensureInternalModelingBatchData(task, items) {
  const manifestPath = state.project.manifestPath;
  const manifestId = await ensureInternalManifest({ ...task, internalManifestId: null });
  const prepared = [];
  for (const item of items) {
    const created = await call('manifest.item.create', {
      manifestPath,
      manifestId,
      source: 'agent',
      changeNote: '批量 Agent 节点排队建模',
      item: {
        code: item.code,
        name: item.name,
        category: 'A',
        subCategory: item.templateType,
        dimensions: { length: item.length, width: item.width, height: item.height, unit: 'm' },
        pivot: { convention: 'bottom_center' },
        source: { route: 'custom_modeling', originNote: 'Agent 批量 Blender 参数化建模' },
        status: 'modeling',
        notes: item.instructions || '',
      },
    });
    prepared.push({ ...item, itemId: created.itemId, status: 'pending', attempts: 0, error: null });
  }
  return { manifestId, items: prepared };
}

async function waitForAgentTurn(sessionId, turnId, scope, timeoutMs = 15 * 60 * 1000) {
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    if (state.project?.manifestPath !== scope.manifestPath || state.selectedCanvas !== scope.canvasId) {
      return { status: 'error', errorCode: 'project_changed', errorMessage: t('agentNodeProjectChanged'), contentMarkdown: '' };
    }
    const history = await call('agents.sessions.history', {
      manifestPath: scope.manifestPath,
      sessionId,
    });
    const message = (history.messages ?? []).find((item) => item.turnId === turnId && item.role === 'assistant');
    if (message && !['streaming', 'waiting'].includes(message.status)) return message;
    await new Promise((resolve) => setTimeout(resolve, 800));
  }
  return { status: 'error', errorMessage: t('agentNodeTimeout'), contentMarkdown: '' };
}

async function syncBatchAgentItems(agentId, manifestId) {
  if (state.project?.manifestPath == null || !manifestId) return null;
  const latest = editor.nodes().get(agentId);
  if (!latest) return null;
  const task = normalizeAgentTaskData(latest.agent);
  if (!Array.isArray(task.batchItems) || !task.batchItems.length) return task.batchItems ?? null;
  const listed = await call('blender.tasks.list', {
    manifestPath: state.project.manifestPath,
    canvasId: state.selectedCanvas,
    manifestId,
    limit: 100,
  });
  const blenderTasks = Array.isArray(listed?.tasks) ? listed.tasks : [];
  const items = task.batchItems.map((item) => {
    const matches = blenderTasks
      .filter((entry) => entry && (entry.manifestItemId === item.itemId || (!entry.manifestItemId && entry.itemCode === item.code)))
      .sort((left, right) => new Date(right.createdAt).getTime() - new Date(left.createdAt).getTime());
    const succeeded = matches.find((entry) => entry.status === 'succeeded' && entry.exportedAssetId);
    const latestTask = succeeded ?? matches[0] ?? null;
    let status = 'pending';
    if (succeeded) status = 'succeeded';
    else if (latestTask) {
      status = latestTask.status === 'running' ? 'running'
        : latestTask.status === 'cancelled' ? 'cancelled'
          : latestTask.status === 'queued' || latestTask.status === 'waiting' ? 'queued'
            : 'failed';
    }
    return {
      ...item,
      status,
      attempts: matches.length,
      taskId: latestTask?.taskId ?? null,
      exportedAssetId: succeeded?.exportedAssetId ?? null,
      previewAssetId: succeeded?.previewAssetId ?? null,
      exportRelativePath: succeeded?.exportRelativePath ?? null,
      error: status === 'failed' ? (latestTask?.errorMessage || t('genericError')) : null,
    };
  });
  const current = editor.nodes().get(agentId);
  if (current) {
    const currentTask = normalizeAgentTaskData(current.agent);
    editor.updateNode(agentId, { agent: { ...currentTask, batchItems: items } });
  }
  return items;
}

async function handleStopAgentNode(node) {
  const latest = editor.nodes().get(node.id) ?? node;
  if (!latest) return;
  const scope = { manifestPath: state.project?.manifestPath, canvasId: state.selectedCanvas };
  const task = normalizeAgentTaskData(latest.agent);
  if (task.sessionId) {
    await agentPane.stopNodeTask(task.sessionId, task.turnId || null);
  }
  if (state.project?.manifestPath !== scope.manifestPath || state.selectedCanvas !== scope.canvasId) return;
  editor.updateNode(latest.id, {
    agent: { ...task, status: 'cancelled', progress: task.progress, error: null, summary: t('agentTaskStopped') },
  });
}

async function handleRunAgentNode(node) {
  if (!state.project?.manifestPath || !canEdit()) return;
  const agentId = node.id;
  const runProjectPath = state.project.manifestPath;
  const runCanvasId = state.selectedCanvas;
  const runScope = { manifestPath: runProjectPath, canvasId: runCanvasId };
  let nextTask = null;
  let batchManifestId = null;
  try {
    let latest = editor.nodes().get(agentId) ?? node;
    const task = normalizeAgentTaskData(latest.agent);
    const channels = agentPane.getChannels?.() ?? [];
    const channelId = task.channelId || agentPane.getCurrentChannelId?.() || channels.find((item) => item.isDefault)?.id || '';
    const channel = channels.find((item) => item.id === channelId) ?? null;
    const availability = channelNodeAvailability(channel);
    if (!availability.available) throw new Error(availability.reason || t('agentCannotRunChannel'));
    const modelId = task.modelId || agentPane.getCurrentModelId?.() || channel.defaultModelId
      || channel.models?.find((item) => item.isDefault)?.modelId || channel.models?.[0]?.modelId || '';
    if ((channel.models?.length ?? 0) > 0 && !modelId) throw new Error(t('agentNodeModelRequired'));
    const sources = agentSourceNodes(latest);
    const textSources = sources.filter((source) => source.kind === 'text').map((source) => source.text || '');
    const instructions = [task.instructions, ...textSources].filter((value) => String(value || '').trim()).join('\n');
    const hasImageSource = sources.some((source) => {
      if (source.kind === 'multiview') return filledMultiViewSlots(source.multiView).length > 0;
      return state.assetsById.get(source.assetId)?.kind === 'image';
    });
    if ((task.taskType === 'blender_model' || task.taskType === 'blender_model_batch') && !hasImageSource) {
      throw new Error(t('agentNodeImageRequired'));
    }

    const runId = crypto.randomUUID();
    ensureAgentEdges(agentId, sources);
    nextTask = {
      ...task,
      status: 'running',
      progress: 5,
      summary: null,
      error: null,
      sessionId: null,
      turnId: null,
      runId,
      runCount: task.runCount + 1,
    };
    editor.updateNode(agentId, { agent: nextTask });

    let modeling = null;
    let internal = null;
    if (task.taskType === 'blender_model') {
      modeling = parseModelingInstructions(instructions, latest.title || '模块');
      internal = await ensureInternalModelingData(nextTask, sources, latest, modeling);
      nextTask = { ...nextTask, internalManifestId: internal.manifestId, progress: 10 };
      editor.updateNode(agentId, { agent: nextTask });
    } else if (task.taskType === 'blender_model_batch') {
      const primaryBatch = parseBatchModelingInstructions(task.instructions);
      const parsed = primaryBatch.items.length && !primaryBatch.errors.length
        ? primaryBatch
        : parseBatchModelingInstructions(instructions);
      if (parsed.errors.length) {
        throw new Error(t('agentBatchParseError').replace('{detail}', parsed.errors[0]));
      }
      const prepared = await ensureInternalModelingBatchData(nextTask, parsed.items);
      batchManifestId = prepared.manifestId;
      internal = { manifestId: prepared.manifestId, itemId: null };
      nextTask = { ...nextTask, internalManifestId: prepared.manifestId, batchItems: prepared.items, progress: 10 };
      editor.updateNode(agentId, { agent: nextTask });
    }

    await save();
    if (state.project?.manifestPath !== runProjectPath || state.selectedCanvas !== runCanvasId) {
      throw new Error(t('agentNodeProjectChanged'));
    }
    latest = editor.nodes().get(agentId) ?? latest;
    const prompt = buildAgentPrompt({
      taskType: task.taskType,
      instructions,
      agentNodeId: agentId,
      agentRunId: runId,
      manifestId: internal?.manifestId,
      itemId: internal?.itemId,
      modeling,
      batchItems: nextTask.batchItems ?? [],
      sources: sources.map((source) => ({
        id: source.id,
        kind: source.kind,
        title: source.title,
        assetId: source.assetId,
        assetKind: state.assetsById.get(source.assetId)?.kind || null,
      })),
    });
    const runStartedAt = Date.now();
    const started = await agentPane.runNodeTask({
      channelId,
      modelId,
      reasoningEffort: task.reasoningEffort || '',
      prompt,
      title: `${latest.title || t('node-agent')} · ${t(`agentTask_${task.taskType}`)}`,
    });
    if (!started) throw new Error(t('agentNodeStartFailed'));
    nextTask = { ...nextTask, sessionId: started.sessionId, turnId: started.turnId, progress: 20 };
    editor.updateNode(agentId, { agent: nextTask });

    const message = await waitForAgentTurn(started.sessionId, started.turnId, runScope);
    if (message.errorCode === 'project_changed') return;
    if (message.status === 'cancelled') {
      if (state.project?.manifestPath === runProjectPath && state.selectedCanvas === runCanvasId && editor.nodes().has(agentId)) {
        let syncedBatchItems = null;
        if (task.taskType === 'blender_model_batch' && batchManifestId) {
          try { syncedBatchItems = await syncBatchAgentItems(agentId, batchManifestId); } catch { syncedBatchItems = null; }
        }
        editor.updateNode(agentId, {
          agent: {
            ...nextTask,
            ...(syncedBatchItems ? { batchItems: syncedBatchItems } : {}),
            status: 'cancelled',
            summary: t('agentTaskStopped'),
          },
        });
      }
      return;
    }
    if (message.status !== 'completed') {
      throw new Error(message.errorMessage || t('agentNodeTaskFailed'));
    }

    const canvasHistory = await call('agents.canvas.history', {
      manifestPath: runProjectPath,
      sessionId: started.sessionId,
      turnId: started.turnId,
      limit: 5,
    });
    const turn = (canvasHistory.turns ?? []).find((item) => item.turnId === started.turnId);
    let resultIds = (turn?.createdNodeIds ?? []).filter(Boolean);
    await reload();
    if (state.project?.manifestPath !== runProjectPath || state.selectedCanvas !== runCanvasId) return;

    const outputKinds = new Set(['asset', 'task-output', 'multiview', 'text', 'video']);
    resultIds = resultIds.filter((id) => {
      const resultNode = editor.nodes().get(id);
      return resultNode && outputKinds.has(resultNode.kind);
    });
    let batchItemsAfter = null;
    if (task.taskType === 'blender_model_batch' && batchManifestId) {
      batchItemsAfter = await syncBatchAgentItems(agentId, batchManifestId);
    }
    const runIdCompact = runId.replaceAll('-', '');
    const completedAfterRun = (item) => new Date(item.createdAt).getTime() >= runStartedAt;

    if (!resultIds.length && task.taskType === 'blender_model' && internal?.manifestId) {
      const listed = await call('blender.tasks.list', {
        manifestPath: runProjectPath,
        canvasId: runCanvasId,
        manifestId: internal.manifestId,
        limit: 50,
      });
      const blenderTask = (listed.tasks ?? []).find((item) =>
        item.exportedAssetId && item.status === 'succeeded' &&
        item.manifestItemId === internal.itemId && completedAfterRun(item));
      const plans = resultNodePlan({
        taskType: 'blender_model',
        title: `${latest.title || t('node-agent')} · 模型`,
        exportedAssetId: blenderTask?.exportedAssetId,
        previewAssetId: blenderTask?.previewAssetId,
        exportRelativePath: blenderTask?.exportRelativePath,
        measuredLength: blenderTask?.measuredLength,
        measuredWidth: blenderTask?.measuredWidth,
        measuredHeight: blenderTask?.measuredHeight,
        summary: blenderTask?.itemName || message.contentMarkdown || '',
      });
      if (plans.length) {
        const currentAgent = editor.nodes().get(agentId) ?? latest;
        const position = reserveFreeNodePosition([...editor.nodes().values()],
          currentAgent.x + currentAgent.width + 72, currentAgent.y, 260, 360);
        const outputId = crypto.randomUUID();
        editor.addNodesWithEdges([
          {
            id: outputId,
            x: position.x,
            y: position.y,
            width: 260,
            height: 360,
            ...plans[0],
          },
        ], [{ from: agentId, to: outputId, kind: 'workflow' }], [outputId]);
        resultIds = [outputId];
      }
    }

    if (!resultIds.length && task.taskType === 'assembly') {
      const listed = await call('blender.tasks.list', {
        manifestPath: runProjectPath,
        canvasId: runCanvasId,
        limit: 50,
      });
      const blenderTask = (listed.tasks ?? []).find((item) =>
        item.exportedAssetId && item.status === 'succeeded' && item.templateType === 'assembly' &&
        item.itemCode === runIdCompact && completedAfterRun(item));
      const plans = resultNodePlan({
        taskType: 'assembly',
        title: `${latest.title || t('node-agent')} · 组装模型`,
        exportedAssetId: blenderTask?.exportedAssetId,
        previewAssetId: blenderTask?.previewAssetId,
        exportRelativePath: blenderTask?.exportRelativePath,
        measuredLength: blenderTask?.measuredLength,
        measuredWidth: blenderTask?.measuredWidth,
        measuredHeight: blenderTask?.measuredHeight,
        summary: blenderTask?.itemName || message.contentMarkdown || '',
      });
      if (plans.length) {
        const currentAgent = editor.nodes().get(agentId) ?? latest;
        const position = reserveFreeNodePosition([...editor.nodes().values()],
          currentAgent.x + currentAgent.width + 72, currentAgent.y, 260, 360);
        const outputId = crypto.randomUUID();
        editor.addNodesWithEdges([
          {
            id: outputId,
            x: position.x,
            y: position.y,
            width: 260,
            height: 360,
            ...plans[0],
          },
        ], [{ from: agentId, to: outputId, kind: 'workflow' }], [outputId]);
        resultIds = [outputId];
      }
    }

    if (!resultIds.length && task.taskType === 'material') {
      const listed = await call('blender.tasks.list', {
        manifestPath: runProjectPath,
        canvasId: runCanvasId,
        limit: 50,
      });
      const blenderTask = (listed.tasks ?? []).find((item) =>
        item.exportedAssetId && item.status === 'succeeded' && item.templateType === 'material' &&
        item.itemCode === runIdCompact && completedAfterRun(item));
      if (blenderTask) {
        let textureAssets = [];
        try {
          textureAssets = JSON.parse(blenderTask.parametersJson || '{}').textureAssets ?? [];
        } catch {
          textureAssets = [];
        }
        const currentAgent = editor.nodes().get(agentId) ?? latest;
        const modelId = crypto.randomUUID();
        const occupied = [...editor.nodes().values()];
        const textureNodes = textureAssets
          .filter((item) => item?.assetId && state.assetsById.has(item.assetId))
          .map((item, index) => {
            const position = reserveFreeNodePosition(occupied,
              currentAgent.x, currentAgent.y + currentAgent.height + 64 + index * 190, 220, 170);
            return {
              id: crypto.randomUUID(),
              kind: 'asset',
              x: position.x,
              y: position.y,
              width: 220,
              height: 170,
              title: `${item.kind === 'baseColor' ? 'BaseColor' : item.kind === 'normal' ? 'Normal' : item.kind === 'roughness' ? 'Roughness' : item.kind} 贴图`,
              assetId: item.assetId,
            };
          });
        const modelPosition = reserveFreeNodePosition(occupied,
          currentAgent.x + currentAgent.width + 72, currentAgent.y, 260, 360);
        const modelNode = {
          id: modelId,
          kind: 'asset',
          x: modelPosition.x,
          y: modelPosition.y,
          width: 260,
          height: 360,
          title: `${latest.title || t('node-agent')} · 材质模型`,
          assetId: blenderTask.exportedAssetId,
          agentResult: {
            taskType: 'material',
            previewAssetId: blenderTask.previewAssetId || null,
            exportRelativePath: blenderTask.exportRelativePath || null,
            measuredLength: blenderTask.measuredLength ?? null,
            measuredWidth: blenderTask.measuredWidth ?? null,
            measuredHeight: blenderTask.measuredHeight ?? null,
            summary: blenderTask.itemName || message.contentMarkdown || '',
          },
        };
        const nodes = [...textureNodes, modelNode];
        const edges = [
          ...textureNodes.map((node) => ({ from: agentId, to: node.id, kind: 'workflow' })),
          { from: agentId, to: modelId, kind: 'workflow' },
          ...textureNodes.map((node) => ({ from: node.id, to: modelId, kind: 'reference' })),
        ];
        editor.addNodesWithEdges(nodes, edges, [modelId]);
        resultIds = nodes.map((item) => item.id);
      }
    }

    if (!resultIds.length && task.taskType === 'acceptance') {
      const listed = await call('blender.tasks.list', {
        manifestPath: runProjectPath,
        canvasId: runCanvasId,
        limit: 50,
      });
      const blenderTask = (listed.tasks ?? []).find((item) =>
        item.exportedAssetId && item.status === 'succeeded' && item.templateType === 'acceptance' &&
        item.itemCode === runIdCompact && completedAfterRun(item));
      if (blenderTask) {
        let exports = {};
        try { exports = JSON.parse(blenderTask.parametersJson || '{}') ?? {}; } catch { exports = {}; }
        const currentAgent = editor.nodes().get(agentId) ?? latest;
        const position = reserveFreeNodePosition([...editor.nodes().values()],
          currentAgent.x + currentAgent.width + 72, currentAgent.y, 276, 400);
        const outputId = crypto.randomUUID();
        editor.addNodesWithEdges([
          {
            id: outputId,
            kind: 'asset',
            x: position.x,
            y: position.y,
            width: 276,
            height: 400,
            title: `${latest.title || t('node-agent')} · 验收导出`,
            assetId: blenderTask.exportedAssetId,
            agentResult: {
              taskType: 'acceptance',
              previewAssetId: blenderTask.previewAssetId || null,
              exportRelativePath: blenderTask.exportRelativePath || exports.glbRelativePath || null,
              measuredLength: blenderTask.measuredLength ?? null,
              measuredWidth: blenderTask.measuredWidth ?? null,
              measuredHeight: blenderTask.measuredHeight ?? null,
              summary: blenderTask.itemName || message.contentMarkdown || '',
              blendRelativePath: exports.blendRelativePath || blenderTask.blendRelativePath || null,
              glbRelativePath: exports.glbRelativePath || blenderTask.exportRelativePath || null,
              fbxRelativePath: exports.fbxRelativePath || null,
            },
          },
        ], [{ from: agentId, to: outputId, kind: 'workflow' }], [outputId]);
        resultIds = [outputId];
      }
    }

    if (!resultIds.length && task.taskType === 'free' && (message.contentMarkdown || '').trim()) {
      const currentAgent = editor.nodes().get(agentId) ?? latest;
      const position = reserveFreeNodePosition([...editor.nodes().values()],
        currentAgent.x + currentAgent.width + 72, currentAgent.y, 280, 190);
      const outputId = crypto.randomUUID();
      editor.addNodesWithEdges([
        {
          id: outputId,
          kind: 'text',
          x: position.x,
          y: position.y,
          width: 280,
          height: 190,
          title: `${latest.title || t('node-agent')} · 结果`,
          text: message.contentMarkdown.trim().slice(0, 12000),
        },
      ], [{ from: agentId, to: outputId, kind: 'workflow' }], [outputId]);
      resultIds = [outputId];
    }

    if (!resultIds.length && task.taskType === 'blender_model_batch' && batchItemsAfter?.length) {
      const currentAgent = editor.nodes().get(agentId) ?? latest;
      const existingAssets = new Set([...editor.nodes().values()]
        .filter((candidate) => candidate.kind === 'asset' && candidate.assetId)
        .map((candidate) => candidate.assetId));
      const occupied = [...editor.nodes().values()];
      const created = [];
      for (const item of batchItemsAfter) {
        if (item.status !== 'succeeded' || !item.exportedAssetId || existingAssets.has(item.exportedAssetId)) continue;
        const outputId = crypto.randomUUID();
        const position = reserveFreeNodePosition(occupied,
          currentAgent.x + currentAgent.width + 72, currentAgent.y, 260, 360);
        created.push({
          id: outputId,
          kind: 'asset',
          x: position.x,
          y: position.y,
          width: 260,
          height: 360,
          title: `${item.code} · ${item.name}`,
          assetId: item.exportedAssetId,
          agentResult: {
            taskType: 'blender_model',
            previewAssetId: item.previewAssetId || null,
            exportRelativePath: item.exportRelativePath || null,
            summary: item.instructions || item.name,
          },
        });
      }
      if (created.length) {
        editor.addNodesWithEdges(
          created,
          created.map((node) => ({ from: agentId, to: node.id, kind: 'workflow' })),
          created.map((node) => node.id),
        );
        resultIds = [...resultIds, ...created.map((node) => node.id)];
      }
    }

    if (task.taskType === 'blender_model_batch' && batchItemsAfter?.length) {
      const succeeded = batchItemsAfter.filter((item) => item.status === 'succeeded').length;
      const failed = batchItemsAfter.filter((item) => item.status === 'failed').length;
      if (succeeded > 0) ensureAgentEdges(agentId, [], resultIds);
      if (failed > 0 || succeeded < batchItemsAfter.length) {
        if (state.project?.manifestPath !== runProjectPath || state.selectedCanvas !== runCanvasId || !editor.nodes().has(agentId)) return;
        const summary = t('agentBatchPartial').replace('{success}', String(succeeded)).replace('{total}', String(batchItemsAfter.length));
        editor.updateNode(agentId, {
          agent: {
            ...nextTask,
            batchItems: batchItemsAfter,
            status: 'failed',
            progress: 100,
            summary,
            error: batchItemsAfter.find((item) => item.error)?.error || summary,
          },
        });
        byId('notice').dataset.kind = 'error';
        byId('notice-message').textContent = summary;
        byId('notice').hidden = false;
        await save();
        return;
      }
    }

    if (!resultIds.length) throw new Error(t('agentNodeNoResult'));
    ensureAgentEdges(agentId, [], resultIds);
    if (state.project?.manifestPath !== runProjectPath || state.selectedCanvas !== runCanvasId || !editor.nodes().has(agentId)) return;
    const summary = (message.contentMarkdown || t('agentNodeCompleted')).trim().slice(0, 1200);
    editor.updateNode(agentId, {
      agent: {
        ...nextTask,
        ...(batchItemsAfter ? { batchItems: batchItemsAfter } : {}),
        status: 'succeeded',
        progress: 100,
        summary,
        error: null,
      },
    });
    byId('notice').dataset.kind = 'success';
    byId('notice-message').textContent = t('agentNodeCompletedNotice');
    byId('notice').hidden = false;
    await save();
  } catch (error) {
    if (state.project?.manifestPath === runProjectPath && state.selectedCanvas === runCanvasId) {
      const latest = editor.nodes().get(agentId);
      if (latest) {
        const task = normalizeAgentTaskData(latest.agent);
        let syncedBatchItems = null;
        if (task.taskType === 'blender_model_batch' && batchManifestId) {
          try { syncedBatchItems = await syncBatchAgentItems(agentId, batchManifestId); } catch { syncedBatchItems = null; }
        }
        editor.updateNode(agentId, {
          agent: {
            ...task,
            ...(syncedBatchItems ? { batchItems: syncedBatchItems } : {}),
            status: 'failed',
            error: error?.message || t('genericError'),
            progress: task.progress,
          },
        });
      }
      showError(error);
    }
  }
}

function renderProject() {
  const { project, selectedCanvas } = state;
  byId('welcome').hidden = !!project;
  byId('canvas-view').hidden = !project;
  byId('tabs').hidden = !project;
  byId('assets-button').disabled = !project;
  for (const id of ['assets-button', 'add-node', 'queue-button', 'generate']) byId(id).hidden = !project;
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
    [t('historyStorage'), asset.storageMode === 'reference' ? t('storageReferenceFull') : t('storageCloneFull')],
    [t('assetPath'), asset.externalPath || asset.relativePath],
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
  const ids = new Set();
  for (const node of graph.nodes) {
    if (node.kind === 'asset' && node.assetId) ids.add(node.assetId);
    if (node.agentResult?.previewAssetId) ids.add(node.agentResult.previewAssetId);
    if (node.kind === 'multiview') {
      for (const slot of node.multiView?.slots ?? []) {
        if (slot?.assetId) ids.add(slot.assetId);
      }
    }
    if (node.kind === 'keyframe-pair' && node.keyframes) {
      if (node.keyframes.firstAssetId) ids.add(node.keyframes.firstAssetId);
      if (node.keyframes.lastAssetId) ids.add(node.keyframes.lastAssetId);
    }
  }
  return ids;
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
  const zoomHint = byId('zoom-hint');
  if (zoomHint) zoomHint.hidden = graph.viewport.zoom >= nodeControlZoom;
}

function renderSelection() {
  const count = chosenNodes.length;
  const locateSelected = byId('locate-selected');
  if (locateSelected) locateSelected.disabled = !count;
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
  const isReadyAsset = (node, kind) => {
    const asset = node?.assetId ? state.assetsById.get(node.assetId) : null;
    return !!asset && !asset.missing && asset.kind === kind;
  };
  const videoPair = count === 2 && chosenNodes.every((node) => isReadyAsset(node, 'video'));
  const allVideos = count >= 1 && chosenNodes.every((node) => isReadyAsset(node, 'video'));
  byId('compare-videos').hidden = !videoPair;
  byId('roughcut-videos').hidden = !allVideos;
  byId('collapse-group').hidden = !selectedGroup;
  byId('collapse-group').textContent = t(selectedGroup?.collapsed ? 'expandGroup' : 'collapseGroup');
  for (const button of byId('selection-tools').querySelectorAll('button')) button.disabled = !canEdit();
  byId('undo-canvas').disabled = !canEdit() || !canUndo;
  byId('redo-canvas').disabled = !canEdit() || !canRedo;
}

function renderLibrary() {
  hideAssetTooltip();
  const search = byId('asset-search').value.trim().toLocaleLowerCase(state.settings.language);
  const kindFilter = byId('asset-kind').value || 'all';
  const assets = (state.project?.assets ?? []).filter(({ kind, name, relativePath, externalPath }) =>
    (kindFilter === 'all' || kind === kindFilter) &&
    `${name} ${externalPath ?? ''} ${relativePath}`.toLocaleLowerCase(state.settings.language).includes(search));
  const entries = assets.map((asset) => {
    const entry = element('li', 'asset-entry');
    entry.draggable = canEdit();
    entry.title = t('assetDragHint');
    entry.dataset.assetId = asset.assetId;
    const thumbBox = element('div', 'asset-thumb-box');
    thumbBox.tabIndex = 0;

    const fallback = (badgeLabel = '') => {
      const box = element('div', 'asset-thumb-fallback');
      if (badgeLabel) box.append(element('span', 'asset-thumb-badge', badgeLabel));
      box.append(element('span', 'asset-kind', t(kindKey[asset.kind] ?? asset.kind)));
      if (asset.missing) box.append(element('span', 'issue', t('missing')));
      return box;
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
    } else if (asset.kind === 'model' && !asset.missing) {
      const ext = (asset.name.split('.').pop() || '3D').toUpperCase();
      preview = fallback(ext);
      void modelViewport.renderThumbnail(asset, 192).then((dataUrl) => {
        if (!dataUrl || !preview.isConnected) return;
        const img = element('img', 'asset-thumb');
        img.alt = asset.name;
        img.decoding = 'async';
        img.draggable = false;
        img.src = dataUrl;
        preview.replaceWith(img);
      });
    } else if (asset.kind === 'video' && !asset.missing) {
      const ext = (asset.name.split('.').pop() || 'VID').toUpperCase();
      preview = element('img', 'asset-thumb');
      preview.alt = asset.name;
      preview.crossOrigin = 'anonymous';
      preview.decoding = 'async';
      preview.draggable = false;
      preview.src = `https://media.apeiform.local.invalid/${asset.assetId}?poster=1${asset.sha256 ? `&v=${encodeURIComponent(asset.sha256)}` : ''}`;
      preview.addEventListener('error', () => preview.replaceWith(fallback(ext)), { once: true });
    } else {
      const ext = asset.name.includes('.') ? asset.name.split('.').pop().toUpperCase() : '';
      preview = fallback(ext);
    }

    const caption = element('div', 'asset-caption');
    const metaRow = element('div', 'asset-meta-row');
    metaRow.append(element('span', 'asset-kind', t(kindKey[asset.kind] ?? asset.kind)));
    if (asset.storageMode === 'reference') {
      metaRow.append(element('span', 'asset-storage-tag', t('storageReference')));
    }
    caption.append(element('strong', '', asset.name), metaRow);
    if (asset.missing || asset.changedOnDisk) caption.append(element('span', 'issue', t(asset.missing ? 'missing' : 'changed')));

    entry.addEventListener('dragstart', (event) => {
      if (!canEdit() || !event.dataTransfer) { event.preventDefault(); return; }
      event.dataTransfer.effectAllowed = 'copy';
      event.dataTransfer.setData('application/x-apeiform-asset', asset.assetId);
      event.dataTransfer.setData('text/plain', asset.name);
      entry.classList.add('dragging');
      hideAssetTooltip();
    });
    entry.addEventListener('dragend', () => entry.classList.remove('dragging'));

    thumbBox.addEventListener('pointerenter', () => showAssetTooltip(asset, thumbBox));
    thumbBox.addEventListener('pointerleave', () => { if (hoveredAssetId === asset.assetId) hideAssetTooltip(); });
    thumbBox.addEventListener('focusin', () => showAssetTooltip(asset, thumbBox));
    thumbBox.addEventListener('focusout', (event) => {
      if (!thumbBox.contains(event.relatedTarget) && hoveredAssetId === asset.assetId) hideAssetTooltip();
    });

    thumbBox.append(preview);
    entry.append(thumbBox, caption);
    return entry;
  });
  byId('asset-list').replaceChildren(...entries);
  byId('asset-empty').hidden = !!entries.length;
}

function renderRecents() {
  const rows = state.recents.map((recent) => {
    const row = element('div', 'recent-row');
    const button = element('button', 'recent-item');
    button.type = 'button';
    button.title = recent.manifestPath;
    button.append(element('strong', '', recent.name), element('span', 'path', recent.manifestPath));
    button.addEventListener('click', () => run(() => openProject(recent.manifestPath)));
    const removeBtn = element('button', 'quiet recent-remove', '×');
    removeBtn.type = 'button';
    removeBtn.title = t('removeRecentProject');
    removeBtn.setAttribute('aria-label', `${t('removeRecentProject')}: ${recent.name}`);
    removeBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      void run(async () => {
        state.recents = await call('projects.removeRecent', { manifestPath: recent.manifestPath });
        renderRecents();
      });
    });
    row.append(button, removeBtn);
    return row;
  });
  byId('recent-list').replaceChildren(...(rows.length ? rows : [element('p', 'subtle', t('noRecent'))]));
}

function setSettings(settings) {
  state.settings = { agentPanelWidth: 420, ...settings, theme: 'dark' };
  applyLanguage(state.settings.language);
  document.documentElement.dataset.theme = 'dark';
  agentPane.applyWidth(state.settings.agentPanelWidth);
  agentPane.onLanguageChanged();
  settingsPane.onLanguageChanged();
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
  const dialog = typeof id === 'string' ? byId(id) : id;
  prepareDialogWindow(dialog);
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

function setActiveMenuButton(menuEl, targetBtn) {
  for (const btn of menuEl.querySelectorAll('button')) {
    btn.dataset.active = btn === targetBtn ? 'true' : 'false';
  }
}

function visibleMenuButtons(menuEl) {
  return [...menuEl.querySelectorAll('button')].filter((btn) => !btn.hidden && !btn.disabled && !btn.closest('[hidden]'));
}

function bindMenuHighlight(menuEl, onClose) {
  menuEl.addEventListener('pointermove', (event) => {
    const btn = event.target instanceof Element ? event.target.closest('button') : null;
    if (!btn || !menuEl.contains(btn) || btn.disabled || btn.hidden) return;
    if (btn.dataset.active !== 'true') {
      setActiveMenuButton(menuEl, btn);
      btn.focus({ preventScroll: true });
    }
  });
  menuEl.addEventListener('pointerleave', () => {
    setActiveMenuButton(menuEl, null);
  });
  menuEl.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      onClose();
      stage.focus({ preventScroll: true });
      return;
    }
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
    const buttons = visibleMenuButtons(menuEl);
    if (!buttons.length) return;
    event.preventDefault();
    const curIdx = buttons.findIndex((b) => b.dataset.active === 'true' || b === document.activeElement);
    const delta = event.key === 'ArrowDown' ? 1 : -1;
    const nextIdx = curIdx === -1 ? (delta > 0 ? 0 : buttons.length - 1) : (curIdx + delta + buttons.length) % buttons.length;
    setActiveMenuButton(menuEl, buttons[nextIdx]);
    buttons[nextIdx].focus({ preventScroll: true });
  });
}

bindMenuHighlight(nodePicker, closeNodePicker);
bindMenuHighlight(contextMenu, closeNodeContextMenu);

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
      const data = newCanvasNode(profile.category, t);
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
  const firstVisible = visibleMenuButtons(nodePicker)[0] ?? null;
  setActiveMenuButton(nodePicker, firstVisible);
  firstVisible?.focus({ preventScroll: true });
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
  setActiveMenuButton(nodePicker, null);
  byId('add-node').setAttribute('aria-expanded', 'false');
}

function openNodeContextMenu(node, point, world = null) {
  if (!canEdit()) return;
  const hasClipboard = editor.hasClipboard();
  if (!node && !hasClipboard) return;
  closeNodePicker();
  contextNodeId = node?.id ?? null;
  contextWorldPoint = world;
  const hasNode = !!node;
  const legacyNode = hasNode && ['manifest', 'stage', 'gate'].includes(node.kind);
  contextMenu.querySelector('[data-node-action="copy"]').hidden = !hasNode || legacyNode;
  contextMenu.querySelector('[data-node-action="cut"]').hidden = !hasNode || legacyNode;
  const pasteBtn = contextMenu.querySelector('[data-node-action="paste"]');
  pasteBtn.hidden = false;
  pasteBtn.disabled = !hasClipboard;
  contextMenu.querySelector('[data-clipboard-divider]').hidden = !hasNode || legacyNode;
  contextMenu.querySelector('[data-node-action="rename"]').hidden = !hasNode || legacyNode;
  contextMenu.querySelector('[data-node-action="delete"]').hidden = !hasNode;
  contextMenu.querySelector('.image-menu-divider:last-of-type').hidden = !hasNode;
  const toggleCollapse = contextMenu.querySelector('[data-node-action="toggle-collapse"]');
  toggleCollapse.hidden = !node || node.kind !== 'group';
  if (node?.kind === 'group') toggleCollapse.textContent = t(node.collapsed ? 'expandGroup' : 'collapseGroup');
  const asset = hasNode && node.assetId ? state.assetsById.get(node.assetId) : null;
  const directUpstream = hasNode
    ? collectUpstreamNodeIds(sceneFrom(state.draft.graph, tasks.tasks()), tasks.tasks(), node.id, { recursive: false })
    : [];
  contextMenu.querySelector('[data-nav-menu-divider]').hidden = !hasNode;
  const revealBtn = contextMenu.querySelector('[data-node-action="reveal-file"]');
  revealBtn.hidden = !(hasNode && !!asset && !asset.missing);
  const deleteFileBtn = contextMenu.querySelector('[data-node-action="delete-file"]');
  if (deleteFileBtn) deleteFileBtn.hidden = !(hasNode && !!asset);
  const relatedBtn = contextMenu.querySelector('[data-node-action="select-related"]');
  relatedBtn.hidden = !hasNode;
  relatedBtn.disabled = directUpstream.length === 0;
  const treeBtn = contextMenu.querySelector('[data-node-action="select-tree"]');
  treeBtn.hidden = !hasNode;
  treeBtn.disabled = directUpstream.length === 0;
  contextMenu.hidden = false;
  contextMenu.style.left = `${Math.min(Math.max(8, point.x), Math.max(8, stage.clientWidth - contextMenu.offsetWidth - 8))}px`;
  contextMenu.style.top = `${Math.min(Math.max(8, point.y), Math.max(8, stage.clientHeight - contextMenu.offsetHeight - 8))}px`;
  const firstVisible = visibleMenuButtons(contextMenu)[0] ?? null;
  setActiveMenuButton(contextMenu, firstVisible);
  firstVisible?.focus({ preventScroll: true });
}

function closeNodeContextMenu() {
  if (contextMenu.hidden) return;
  contextMenu.hidden = true;
  contextNodeId = null;
  contextWorldPoint = null;
  setActiveMenuButton(contextMenu, null);
}

function handleDropAsset(assetId, world) {
  if (!canEdit() || !state.assetsById.has(assetId)) return;
  editor.addNode({ kind: 'asset', assetId }, world);
}

function chooseDropImportMode(externalItems) {
  const list = byId('drop-mode-files');
  list.replaceChildren(...externalItems.map((item) => {
    const row = element('div', 'drop-mode-file');
    row.append(
      element('span', '', item.name),
      element('span', 'asset-kind', t(kindKey[item.kind] ?? item.kind)),
    );
    return row;
  }));
  const dialog = byId('drop-mode-dialog');
  return new Promise((resolve) => {
    const cleanup = () => {
      byId('drop-mode-reference').removeEventListener('click', onRef);
      byId('drop-mode-clone').removeEventListener('click', onClone);
      byId('drop-mode-cancel').removeEventListener('click', onCancel);
      byId('drop-mode-close').removeEventListener('click', onCancel);
      dialog.removeEventListener('cancel', onCancel);
    };
    const finish = (choice) => {
      cleanup();
      if (dialog.open) dialog.close();
      resolve(choice);
    };
    const onRef = () => finish('reference');
    const onClone = () => finish('clone');
    const onCancel = () => finish(null);
    byId('drop-mode-reference').addEventListener('click', onRef);
    byId('drop-mode-clone').addEventListener('click', onClone);
    byId('drop-mode-cancel').addEventListener('click', onCancel);
    byId('drop-mode-close').addEventListener('click', onCancel);
    dialog.addEventListener('cancel', onCancel);
    openDialog('drop-mode-dialog');
  });
}

async function resolveAndImportFiles(files, kindFilter = null) {
  if (!state.project || !state.draft || state.conflict) return [];
  const resolved = await requestWithFiles('desktop.resolveDroppedFiles', null, files);
  const supported = (resolved ?? []).filter((item) => item?.supported && item?.kind && (!kindFilter || kindFilter(item.kind)));
  if (!supported.length) {
    throw new Error(kindFilter ? t('mvNeedImageOnly') : t('dropUnsupported'));
  }

  const projectRoot = state.project.manifestPath.replace(/[\\/][^\\/]+$/, '').toLowerCase();
  const findExisting = (item) => {
    const norm = item.path.toLowerCase();
    for (const asset of state.project.assets ?? []) {
      if (asset.kind !== item.kind) continue;
      if (asset.externalPath && asset.externalPath.toLowerCase() === norm) return asset;
      if (!asset.externalPath && `${projectRoot}\\${asset.relativePath.replace(/\//g, '\\').toLowerCase()}` === norm) return asset;
    }
    return null;
  };

  const pending = supported.filter((item) => !findExisting(item));
  let externalMode = 'clone';
  const externalItems = pending.filter((item) => !item.insideProject);
  if (externalItems.length) {
    externalMode = await chooseDropImportMode(externalItems);
    if (!externalMode) return null;
  }

  await save();
  const resultAssets = [];
  for (const item of supported) {
    const existing = findExisting(item);
    if (existing) {
      resultAssets.push(existing);
      continue;
    }
    const mode = item.insideProject ? 'reference' : externalMode;
    const imported = await call('assets.importFile', {
      manifestPath: state.project.manifestPath,
      sourcePath: item.path,
      kind: item.kind,
      mode,
    });
    mergeImportedProject(imported.project);
    resultAssets.push(imported.asset);
  }
  return resultAssets;
}

async function handleDropFiles(files, world) {
  const assetsToPlace = await resolveAndImportFiles(files);
  if (!assetsToPlace?.length) return null;
  const created = assetsToPlace.map((asset, idx) => ({
    id: crypto.randomUUID(),
    kind: 'asset',
    assetId: asset.assetId,
    x: Math.round(world.x - 112 + (idx % 3) * 246),
    y: Math.round(world.y - 82 + Math.floor(idx / 3) * 186),
    width: 224,
    height: 164,
  }));
  editor.addNodes(created, created.map((n) => n.id), true);
  return created[0] ?? null;
}

function openGeneratorForTasks() {
  const generator = [...editor.nodes().values()].find((node) => node.kind === 'generator');
  if (generator) {
    editor.choose([generator.id]);
    editor.reveal(generator, nodeControlZoom);
  } else {
    chooseNodeType(editor.center(), true);
  }
}

async function importAssetIntoNode(nodeId, kind = 'all') {
  if (!canEdit()) return;
  const node = editor.nodes().get(nodeId);
  if (!node || node.kind !== 'asset') return;
  const requestedKind = kind && kind !== 'all' ? kind : 'all';
  const picked = await request('desktop.pickAsset', { kind: requestedKind });
  if (!picked) return;
  const sourcePath = typeof picked === 'string' ? picked : picked.path;
  if (!sourcePath) return;
  const pickedKind = typeof picked === 'object' && picked?.kind
    ? picked.kind
    : (requestedKind !== 'all' ? requestedKind : (node.assetKind || 'image'));
  let imported = null;
  const ok = await run(async () => {
    await save();
    imported = await call('assets.importFile', {
      manifestPath: state.project.manifestPath,
      sourcePath,
      kind: pickedKind,
    });
    if (imported.project) {
      state.project = imported.project;
      state.assetsById = new Map((imported.project.assets ?? []).map((asset) => [asset.assetId, asset]));
    } else if (imported.asset) {
      state.assetsById.set(imported.asset.assetId, imported.asset);
    }
    renderLibrary();
  });
  if (!ok || !imported?.asset) return;
  if (!editor.nodes().has(nodeId)) return;
  editor.updateNode(nodeId, { assetId: imported.asset.assetId, assetKind: imported.asset.kind });
  await run(save);
}

function assignMultiViewSlot(mvNodeId, viewKey, assetId, taskId = null) {
  if (!canEdit()) return false;
  const node = editor.nodes().get(mvNodeId);
  const asset = state.assetsById.get(assetId);
  if (!node || node.kind !== 'multiview' || !asset || asset.missing) return false;
  if (!['image', 'mask'].includes(asset.kind)) {
    showError(new Error(t('mvNeedImageOnly')));
    return false;
  }
  const nextMv = setMultiViewSlot(node.multiView, viewKey, assetId, taskId);
  const patch = { multiView: nextMv };
  if (nextMv.mode === 'mode2') {
    if (node.width < 480) patch.width = 480;
    if (node.height < 360) patch.height = 360;
  }
  editor.updateNode(mvNodeId, patch);
  return true;
}

function clearMultiViewSlot(mvNodeId, viewKey) {
  if (!canEdit()) return;
  const node = editor.nodes().get(mvNodeId);
  if (!node || node.kind !== 'multiview') return;
  editor.updateNode(mvNodeId, { multiView: clearMultiViewSlotData(node.multiView, viewKey) });
}

async function handleDropFilesToMultiViewSlot(mvNodeId, viewKey, files) {
  const assetsToAssign = await resolveAndImportFiles(files, (kind) => ['image', 'mask'].includes(kind));
  if (!assetsToAssign?.length) return;
  const node = editor.nodes().get(mvNodeId);
  if (!node || node.kind !== 'multiview') return;
  const nextMv = setMultiViewSlot(node.multiView, viewKey, assetsToAssign[0].assetId, null);
  const patch = { multiView: nextMv };
  if (nextMv.mode === 'mode2') {
    if (node.width < 480) patch.width = 480;
    if (node.height < 360) patch.height = 360;
  }
  const latest = editor.nodes().get(mvNodeId);
  if (latest) {
    // Update via commit if run() lock is active during import
    const { nodes } = state.draft.graph;
    const idx = nodes.findIndex((n) => n.id === mvNodeId);
    if (idx >= 0) {
      const updatedNodes = nodes.map((n) => (n.id === mvNodeId ? { ...n, ...patch } : n));
      const nextGraph = { ...state.draft.graph, nodes: updatedNodes };
      state.draft.graph = nextGraph;
      state.draft.assetIds = linkedAssets(nextGraph);
      editor.bind(`${state.project.manifestPath}\n${current().canvasId}`, nextGraph, state.project.assets ?? []);
      renderCanvasState();
      draftChanged();
    }
  }
}

function assignKeyframeSlot(kfNodeId, slotKey, assetId) {
  if (!canEdit()) return false;
  const node = editor.nodes().get(kfNodeId);
  const asset = state.assetsById.get(assetId);
  if (!node || node.kind !== 'keyframe-pair' || !asset || asset.missing) return false;
  if (!['image', 'mask'].includes(asset.kind)) {
    showError(new Error(t('mvNeedImageOnly')));
    return false;
  }
  const cur = node.keyframes ?? { firstAssetId: null, lastAssetId: null };
  const key = slotKey === 'last' ? 'lastAssetId' : 'firstAssetId';
  editor.updateNode(kfNodeId, { keyframes: { ...cur, [key]: assetId } });
  return true;
}

function clearKeyframeSlot(kfNodeId, slotKey) {
  if (!canEdit()) return;
  const node = editor.nodes().get(kfNodeId);
  if (!node || node.kind !== 'keyframe-pair') return;
  const cur = node.keyframes ?? { firstAssetId: null, lastAssetId: null };
  const key = slotKey === 'last' ? 'lastAssetId' : 'firstAssetId';
  editor.updateNode(kfNodeId, { keyframes: { ...cur, [key]: null } });
}

async function handleDropFilesToKeyframeSlot(kfNodeId, slotKey, files) {
  const assetsToAssign = await resolveAndImportFiles(files, (kind) => ['image', 'mask'].includes(kind));
  if (!assetsToAssign?.length) return;
  const node = editor.nodes().get(kfNodeId);
  if (!node || node.kind !== 'keyframe-pair') return;
  const cur = node.keyframes ?? { firstAssetId: null, lastAssetId: null };
  const key = slotKey === 'last' ? 'lastAssetId' : 'firstAssetId';
  const patch = { keyframes: { ...cur, [key]: assetsToAssign[0].assetId } };
  const { nodes } = state.draft.graph;
  const updatedNodes = nodes.map((n) => (n.id === kfNodeId ? { ...n, ...patch } : n));
  const nextGraph = { ...state.draft.graph, nodes: updatedNodes };
  state.draft.graph = nextGraph;
  state.draft.assetIds = linkedAssets(nextGraph);
  editor.bind(`${state.project.manifestPath}\n${current().canvasId}`, nextGraph, state.project.assets ?? []);
  renderCanvasState();
  draftChanged();
}

async function syncMultiViewOutputs(taskList) {
  if (!state.project || !state.draft || syncingMvQueue) return;
  const pendingAssigns = [];
  for (const task of taskList ?? []) {
    if (task.status !== 'succeeded' && task.status !== 'partial') continue;
    if ((task.outputs ?? []).length !== 1) continue;
    for (const out of task.outputs ?? []) {
      if (!out.targetNodeId || !out.targetSlot || !out.assetId) continue;
      if (out.label && String(out.label) !== String(out.targetSlot)) continue;
      const sig = `${task.taskId}:${out.targetSlot}`;
      if (syncedMultiViewOutputs.has(sig)) continue;
      const target = editor.nodes().get(out.targetNodeId);
      if (!target || target.kind !== 'multiview') continue;
      pendingAssigns.push({ sig, targetNodeId: out.targetNodeId, targetSlot: out.targetSlot, assetId: out.assetId, taskId: task.taskId });
    }
  }
  if (!pendingAssigns.length) return;
  syncingMvQueue = true;
  try {
    const needsRefresh = pendingAssigns.some((p) => !state.assetsById.has(p.assetId));
    if (needsRefresh) {
      const refreshed = await call('projects.open', { manifestPath: state.project.manifestPath });
      mergeImportedProject(refreshed);
    }
    if (!canEdit()) return;
    for (const item of pendingAssigns) {
      if (assignMultiViewSlot(item.targetNodeId, item.targetSlot, item.assetId, item.taskId)) {
        syncedMultiViewOutputs.add(item.sig);
      }
    }
  } finally {
    syncingMvQueue = false;
  }
}

function openMultiViewNodeHistory(node) {
  const body = byId('node-history-body');
  const filled = filledMultiViewSlots(node.multiView);
  const taskById = new Map((tasks.tasks() ?? []).map((task) => [task.taskId, task]));
  const expSec = element('section', 'history-section');
  expSec.append(element('h3', '', `${t('mvHistoryViews')} (${filled.length})`));
  const expList = element('div', 'history-export-list');
  const exportables = [];

  const exportImagesToCanvas = (items) => {
    if (!canEdit() || !items.length) return;
    const baseX = Math.round(node.x + node.width + 32);
    let cursorY = Math.round(node.y);
    const created = [];
    for (const payload of items) {
      created.push({ id: crypto.randomUUID(), x: baseX, y: cursorY, width: 224, height: 164, ...payload });
      cursorY += 186;
    }
    editor.addNodes(created, created.map((n) => n.id));
    if (created[0]) editor.reveal(created[0], nodeControlZoom);
    byId('notice').dataset.kind = 'info';
    byId('notice-message').textContent = `${t('historyExportedCount')} (${created.length})`;
    byId('notice').hidden = false;
  };

  for (const slot of filled) {
    const asset = state.assetsById.get(slot.assetId);
    const available = !!asset && !asset.missing;
    const slotTask = slot.taskId ? taskById.get(slot.taskId) : null;
    const viewLabel = t(`mvSlot_${slot.view}`);
    const payload = { kind: 'asset', assetId: slot.assetId, title: `${viewLabel}${asset ? ` · ${asset.name}` : ''}` };

    const row = element('div', 'history-export-item');
    const cb = element('input');
    cb.type = 'checkbox';
    cb.checked = available;
    cb.disabled = !available;

    const main = element('div', 'history-export-main');
    const head = element('div', 'history-export-head');
    if (available) {
      const thumb = element('img', 'history-export-thumb');
      thumb.alt = viewLabel;
      thumb.crossOrigin = 'anonymous';
      thumb.src = `https://media.apeiform.local.invalid/${asset.assetId}${asset.sha256 ? `?v=${encodeURIComponent(asset.sha256)}` : ''}`;
      head.append(thumb);
    }
    head.append(element('strong', '', `${viewLabel} · ${asset?.name ?? t('historyAssetUnavailable')}`));
    main.append(head);

    if (asset || slotTask) {
      const infoParts = [];
      if (asset) {
        if (assetDimensions.has(asset.assetId)) infoParts.push(assetDimensions.get(asset.assetId));
        infoParts.push(formatFileSize(asset.sizeBytes));
        infoParts.push(asset.storageMode === 'reference' ? t('storageReferenceFull') : t('storageCloneFull'));
      }
      if (slotTask) {
        const s = slotTask.settings ?? {};
        const ch = s.channel === 'provider' ? (s.providerId || '') : t('legacyChannelRemoved');
        if (ch || s.model) infoParts.push(`${ch}${s.model ? ` / ${s.model}` : ''}`);
      }
      if (infoParts.length) main.append(element('div', 'history-export-snippet', infoParts.join(' · ')));
    }

    const singleBtn = element('button', 'secondary', t('mvExtractImage'));
    singleBtn.type = 'button';
    singleBtn.disabled = !canEdit() || !available;
    singleBtn.addEventListener('click', () => exportImagesToCanvas([payload]));

    row.append(cb, main, singleBtn);
    expList.append(row);
    exportables.push({ cb, payload });
  }

  expSec.append(expList);
  body.replaceChildren(expSec);
  byId('history-select-all').onclick = () => { for (const item of exportables) { if (!item.cb.disabled) item.cb.checked = true; } };
  byId('history-select-none').onclick = () => { for (const item of exportables) item.cb.checked = false; };
  const exportBtn = byId('history-export-selected');
  exportBtn.disabled = !canEdit();
  exportBtn.onclick = () => {
    const chosen = exportables.filter((item) => item.cb.checked && !item.cb.disabled).map((item) => item.payload);
    if (!chosen.length) return;
    exportImagesToCanvas(chosen);
    byId('node-history-dialog').close();
  };
  openDialog('node-history-dialog');
}

function openNodeHistory(node, task, asset) {
  if (node?.kind === 'multiview') {
    openMultiViewNodeHistory(node);
    return;
  }
  if (!task) return;
  const body = byId('node-history-body');
  const sections = [];

  // 1. File Properties section
  const fileSec = element('section', 'history-section');
  fileSec.append(element('h3', '', t('historyFileProps')));
  const fileDl = element('dl', 'history-kv');
  const resolvedKind = asset?.kind ?? node.category ?? task.settings?.category;
  const ext = asset?.name?.includes('.') ? asset.name.split('.').pop().toUpperCase() : '—';
  const dimCell = element('dd', '', (asset && assetDimensions.get(asset.assetId)) || '—');
  const addRow = (dl, labelText, value) => {
    dl.append(element('dt', '', labelText), value instanceof Node ? value : element('dd', '', String(value ?? '—')));
  };
  if (asset) {
    addRow(fileDl, t('nodeTitle'), asset.name);
    addRow(fileDl, t('kind'), t(kindKey[resolvedKind] ?? resolvedKind));
    addRow(fileDl, t('outputFormat'), ext);
    addRow(fileDl, t('assetDimensions'), dimCell);
    addRow(fileDl, t('assetFileSize'), formatFileSize(asset.sizeBytes));
    addRow(fileDl, t('historyStorage'), asset.storageMode === 'reference' ? t('storageReferenceFull') : t('storageCloneFull'));
    addRow(fileDl, t('assetPath'), asset.externalPath || asset.relativePath);
    addRow(fileDl, t('assetStatus'), asset.missing ? t('missing') : asset.changedOnDisk ? t('changed') : t('assetNormal'));
    addRow(fileDl, t('historySha'), asset.sha256 || '—');
  } else {
    addRow(fileDl, t('kind'), t(kindKey[resolvedKind] ?? resolvedKind));
    addRow(fileDl, t('assetStatus'), t(`status-${node.outputStatus ?? task.status}`));
  }
  fileSec.append(fileDl);
  sections.push(fileSec);

  // Async populate image dimensions or 3D mesh stats without blocking dialog
  if (asset && !asset.missing) {
    if (['image', 'mask'].includes(asset.kind) && !assetDimensions.has(asset.assetId)) {
      const probe = new Image();
      probe.crossOrigin = 'anonymous';
      probe.src = `https://media.apeiform.local.invalid/${asset.assetId}${asset.sha256 ? `?v=${encodeURIComponent(asset.sha256)}` : ''}`;
      probe.onload = () => {
        if (probe.naturalWidth && probe.naturalHeight) {
          const textVal = `${probe.naturalWidth} × ${probe.naturalHeight}`;
          assetDimensions.set(asset.assetId, textVal);
          if (dimCell.isConnected) dimCell.textContent = textVal;
        }
      };
    } else if (asset.kind === 'model' && state.project?.manifestPath) {
      void call('models.inspect', { manifestPath: state.project.manifestPath, assetId: asset.assetId }).then((info) => {
        if (!info || !dimCell.isConnected) return;
        const summary = `${info.meshCount ?? 0} ${t('modelMeshCounts')} · ${info.vertexCount ?? 0} V / ${info.faceCount ?? 0} F`;
        assetDimensions.set(asset.assetId, summary);
        dimCell.textContent = summary;
      }).catch(() => {});
    }
  }

  // 2. Generation Info section
  const genSec = element('section', 'history-section');
  genSec.append(element('h3', '', t('historyGenInfo')));
  const genDl = element('dl', 'history-kv');
  const settings = task.settings ?? {};
  const availableProviders = providers.available(settings.category ?? 'image') ?? [];
  const prof = settings.providerId ? availableProviders.find((p) => p.id === settings.providerId) : null;
  const channelName = settings.channel === 'provider'
    ? (prof?.name || settings.providerName || settings.providerId || '—')
    : t('legacyChannelRemoved');
  const modelObj = prof?.models?.find((m) => m.id === settings.model);
  const modelLabel = modelObj ? `${modelObj.name} (${modelObj.id})` : (settings.model || '—');
  const costText = task.actualCost != null
    ? `${task.actualCost} ${task.currency ?? ''} (${t('actualCost')})`
    : task.estimatedCost != null
      ? `${task.estimatedCost} ${task.currency ?? ''} (${t('estimatedCost')})`
      : '—';
  addRow(genDl, t('providerCategory'), t(kindKey[settings.category] ?? settings.category ?? 'image'));
  addRow(genDl, t('historyChannel'), channelName);
  addRow(genDl, t('historyModel'), modelLabel);
  addRow(genDl, t('assetStatus'), t(`status-${task.status}`));
  addRow(genDl, t('count'), String(settings.count ?? 1));
  addRow(genDl, t('costSummary'), costText);
  if (task.createdAt) addRow(genDl, t('historyCreated'), new Date(task.createdAt).toLocaleString());
  if (task.completedAt) addRow(genDl, t('historyCompleted'), new Date(task.completedAt).toLocaleString());
  if (task.remoteTaskId) addRow(genDl, t('historyRemoteId'), task.remoteTaskId);
  genSec.append(genDl);
  sections.push(genSec);

  // 3. Exportable Inputs & Generator section
  const expSec = element('section', 'history-section');
  expSec.append(element('h3', '', t('historyInputs')));
  const expList = element('div', 'history-export-list');
  const exportables = [];

  const exportNodesToCanvas = (items) => {
    if (!canEdit() || !items.length) return;
    const baseX = Math.round(node.x + node.width + 32);
    let cursorY = Math.round(node.y);
    const created = [];
    for (const payload of items) {
      const w = payload.kind === 'generator' ? (payload.generator?.category === 'image' ? 316 : 296) : payload.kind === 'text' ? 256 : 224;
      const h = payload.kind === 'generator' ? (payload.generator?.category === 'image' ? 252 : 204) : payload.kind === 'text' ? 156 : 164;
      created.push({ id: crypto.randomUUID(), x: baseX, y: cursorY, width: w, height: h, ...payload });
      cursorY += h + 22;
    }
    editor.addNodes(created, created.map((n) => n.id));
    if (created[0]) editor.reveal(created[0], nodeControlZoom);
    byId('notice').dataset.kind = 'info';
    byId('notice-message').textContent = `${t('historyExportedCount')} (${created.length})`;
    byId('notice').hidden = false;
  };

  for (const input of task.inputs ?? []) {
    if (input.kind === 'text') {
      const role = input.textRole ?? 'normal';
      const roleLabel = t(role === 'positive' ? 'textRolePositive' : role === 'negative' ? 'textRoleNegative' : 'textRoleNormal');
      const payload = { kind: 'text', text: input.text ?? '', ...(role !== 'normal' ? { textRole: role } : {}) };
      const row = element('div', 'history-export-item');
      const cb = element('input');
      cb.type = 'checkbox';
      cb.checked = true;
      const main = element('div', 'history-export-main');
      main.append(
        element('div', 'history-export-head', `${t('historyPrompt')} · ${roleLabel}`),
        element('div', 'history-export-snippet', input.text || '—'),
      );
      const singleBtn = element('button', 'secondary', t('historyExportNode'));
      singleBtn.type = 'button';
      singleBtn.disabled = !canEdit();
      singleBtn.addEventListener('click', () => exportNodesToCanvas([payload]));
      row.append(cb, main, singleBtn);
      expList.append(row);
      exportables.push({ cb, payload });
    } else if (input.assetId) {
      const refAsset = state.assetsById.get(input.assetId);
      const available = !!refAsset && !refAsset.missing;
      const payload = { kind: 'asset', assetId: input.assetId };
      const row = element('div', 'history-export-item');
      const cb = element('input');
      cb.type = 'checkbox';
      cb.checked = available;
      cb.disabled = !available;
      const main = element('div', 'history-export-main');
      const head = element('div', 'history-export-head');
      if (available && ['image', 'mask'].includes(refAsset.kind)) {
        const thumb = element('img', 'history-export-thumb');
        thumb.alt = refAsset.name;
        thumb.crossOrigin = 'anonymous';
        thumb.src = `https://media.apeiform.local.invalid/${refAsset.assetId}${refAsset.sha256 ? `?v=${encodeURIComponent(refAsset.sha256)}` : ''}`;
        head.append(thumb);
      }
      const refKindLabel = t(kindKey[refAsset?.kind] ?? 'kindImage');
      const slotSuffix = input.slot && ['front', 'top', 'bottom', 'left', 'right', 'back', 'left45', 'right45', 'top45', 'bottom45'].includes(input.slot)
        ? ` (${t(`mvSlot_${input.slot}`)})` : '';
      head.append(element('strong', '', `${t('historyRefAsset')} · ${refKindLabel}${slotSuffix}: ${refAsset?.name ?? t('historyAssetUnavailable')}`));
      main.append(head);
      const singleBtn = element('button', 'secondary', t('historyExportNode'));
      singleBtn.type = 'button';
      singleBtn.disabled = !canEdit() || !available;
      singleBtn.addEventListener('click', () => exportNodesToCanvas([payload]));
      row.append(cb, main, singleBtn);
      expList.append(row);
      exportables.push({ cb, payload });
    }
  }

  // Exportable generator settings row
  {
    const payload = { kind: 'generator', generator: JSON.parse(JSON.stringify(settings)) };
    const row = element('div', 'history-export-item');
    const cb = element('input');
    cb.type = 'checkbox';
    cb.checked = false;
    const main = element('div', 'history-export-main');
    main.append(element('div', 'history-export-head', `${t('historyGeneratorNode')} · ${channelName} · ${modelLabel}`));
    const singleBtn = element('button', 'secondary', t('historyExportNode'));
    singleBtn.type = 'button';
    singleBtn.disabled = !canEdit();
    singleBtn.addEventListener('click', () => exportNodesToCanvas([payload]));
    row.append(cb, main, singleBtn);
    expList.append(row);
    exportables.push({ cb, payload });
  }
  expSec.append(expList);
  sections.push(expSec);

  // 4. Parameters section
  const paramSec = element('section', 'history-section');
  paramSec.append(element('h3', '', t('historyParams')));
  let parsedParams = null;
  try { parsedParams = settings.parameters ? JSON.parse(settings.parameters) : null; } catch { parsedParams = settings.parameters; }
  if (parsedParams && typeof parsedParams === 'object' && Object.keys(parsedParams).length) {
    const paramDl = element('dl', 'history-kv');
    for (const [k, v] of Object.entries(parsedParams)) {
      if (k === 'taskType' && typeof v === 'string') {
        const key = `modelOp_${v}`;
        const labelVal = t(key);
        addRow(paramDl, t('modelTaskType'), labelVal !== key ? labelVal : v);
      } else if (k === 'multiView' && typeof v === 'boolean') {
        addRow(paramDl, t('modelMultiViewGen'), t(v ? 'paramOn' : 'paramOff'));
      } else if (k === 'textureSize') {
        addRow(paramDl, t('modelTextureSize'), `${v}px`);
      } else if (k === 'hdTexture' && typeof v === 'boolean') {
        addRow(paramDl, t('modelHdTexture'), t(v ? 'paramOn' : 'paramOff'));
      } else if (k === 'rigType' && typeof v === 'string') {
        addRow(paramDl, t('modelRigType'), t(`rigType_${v}`));
      } else if (k === 'rigSpec' && typeof v === 'string') {
        addRow(paramDl, t('modelRigSpec'), t(`rigSpec_${v}`));
      } else if (k === 'animation' && typeof v === 'string') {
        addRow(paramDl, t('modelAnimation'), t(`anim_${v}`));
      } else if (k === 'bakeUv' && typeof v === 'boolean') {
        addRow(paramDl, t('modelBakeUv'), t(v ? 'paramOn' : 'paramOff'));
      } else if (k === 'stagedGeneration' && typeof v === 'boolean') {
        addRow(paramDl, t('modelStagedGen'), t(v ? 'paramOn' : 'paramOff'));
      } else if (k === 'postProcess' && typeof v === 'boolean') {
        addRow(paramDl, t('modelPartPostProcess'), t(v ? 'paramOn' : 'paramOff'));
      } else if (k === 'segmentGranularity' && typeof v === 'string') {
        const sk = `seg_${v}`;
        addRow(paramDl, t('modelSegmentGranularity'), t(sk) !== sk ? t(sk) : v);
      } else if (k === 'splitByConnectivity' && typeof v === 'boolean') {
        addRow(paramDl, t('modelSplitConnectivity'), t(v ? 'paramOn' : 'paramOff'));
      } else if (asset.kind === 'video' && !asset.missing) {
      const ext = (asset.name.split('.').pop() || 'VID').toUpperCase();
      preview = element('img', 'asset-thumb');
      preview.alt = asset.name;
      preview.crossOrigin = 'anonymous';
      preview.decoding = 'async';
      preview.draggable = false;
      preview.src = `https://media.apeiform.local.invalid/${asset.assetId}?poster=1${asset.sha256 ? `&v=${encodeURIComponent(asset.sha256)}` : ''}`;
      preview.addEventListener('error', () => preview.replaceWith(fallback(ext)), { once: true });
    } else {
        addRow(paramDl, k, typeof v === 'object' ? JSON.stringify(v) : String(v));
      }
    }
    paramSec.append(paramDl);
  } else {
    paramSec.append(element('p', 'subtle', t('historyNoParams')));
  }
  if (task.executionWorkflow) {
    const pre = element('pre', 'snapshot-code', task.executionWorkflow);
    paramSec.append(pre);
  }
  sections.push(paramSec);

  body.replaceChildren(...sections);
  byId('history-select-all').onclick = () => {
    for (const item of exportables) { if (!item.cb.disabled) item.cb.checked = true; }
  };
  byId('history-select-none').onclick = () => {
    for (const item of exportables) item.cb.checked = false;
  };
  const exportBtn = byId('history-export-selected');
  exportBtn.disabled = !canEdit();
  exportBtn.onclick = () => {
    const chosen = exportables.filter((item) => item.cb.checked && !item.cb.disabled).map((item) => item.payload);
    if (!chosen.length) return;
    exportNodesToCanvas(chosen);
    byId('node-history-dialog').close();
  };
  openDialog('node-history-dialog');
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
  const taskSettings = task.settings ?? {};
  const restoredGenerator = taskSettings.channel === 'provider'
    ? { ...taskSettings }
    : { category: taskSettings.category ?? 'image', channel: 'provider', providerId: null, model: null, count: taskSettings.count ?? 1 };
  stageCopy({ kind: 'generator', generator: restoredGenerator });
  editor.addNodes(created, selection);
  editor.fit(selection);
  if (unavailable) showError(new Error(t('inputsUnavailable')));
}

function editTaskParameters(task) {
  if (!canEdit()) return;
  const generator = task?.generatorId ? editor.nodes().get(task.generatorId) : null;
  if (generator?.kind === 'generator') {
    editor.choose([generator.id]);
    editor.reveal(generator, nodeControlZoom);
    requestAnimationFrame(() => nodeEditor.openDetails(generator.id));
    return;
  }
  restoreTaskInputs(task);
}

function validatePromptInputs(generators, nodes) {
  const hasReference = nodes.some((node) => {
    if (!node) return false;
    if (node.kind === 'asset') return Boolean(node.assetId);
    if (node.kind === 'multiview') return filledMultiViewSlots(node.multiView).length > 0;
    if (node.kind === 'keyframe-pair') return Boolean(node.keyframes?.firstAssetId || node.keyframes?.lastAssetId);
    if (node.kind === 'task-output') return Boolean(node.assetId);
    return false;
  });
  const requiresPrompt = generators.some((generator) =>
    (() => {
      const settings = generator.generator;
      if (!settings || generator.multiViewGen) return false;
      const profile = settings?.providerId
        ? providers.available(settings.category).find((item) => item.id === settings.providerId)
        : null;
      if (!profile || profile.kind !== 'json-api') return false;
      const template = profile?.api?.requestTemplate || '';
      if (!template.includes('{{prompt}}')) return false;
      let taskType = '';
      try { taskType = String(JSON.parse(settings.parameters || '{}').taskType || '').toLowerCase(); } catch {}
      if (settings?.category === 'image') {
        if (hasReference && taskType && taskType !== 'text_to_image' && taskType !== 'generate') return false;
        return true;
      }
      if (settings?.category === 'video') {
        if (hasReference && taskType && taskType !== 'text_to_video' && taskType !== 'generate') return false;
        return true;
      }
      if (settings?.category === 'model') {
        return !taskType || taskType === 'text_to_model' || taskType === 'generate';
      }
      return false;
    })());
  if (!requiresPrompt) return;
  const textNodes = nodes.filter((node) => node?.kind === 'text' && node.textRole !== 'negative');
  if (textNodes.some((node) => String(node.text ?? '').trim())) return;
  const empty = textNodes.find((node) => !String(node.text ?? '').trim());
  if (empty) {
    editor.choose([empty.id]);
    editor.reveal(empty, nodeControlZoom);
    requestAnimationFrame(() => {
      if (editor.selection()[0] === empty.id) nodeEditor.focus(empty.id);
    });
    throw new Error(t('missingPromptNode').replace('{name}', empty.title || t('prompt')));
  }
  throw new Error(t('missingPromptPrompt'));
}

async function submitSelection() {
  const ids = editor.selection();
  const nodes = ids.map((id) => editor.nodes().get(id));
  const generators = nodes.filter((node) => node?.kind === 'generator');
  if (!generators.length) throw new Error(t('generatorNeeded'));
  if (new Set(generators.map((node) => node.generator?.category)).size > 1) throw new Error(t('mismatchGenerators'));
  if (generators.some((node) => node.generator?.channel !== 'provider' || !node.generator?.providerId)) throw new Error(t('channelNeeded'));
  if (generators.some((node) => !node.generator?.model)) throw new Error(t('modelNeeded'));
  if (nodes.some((node) => node?.kind === 'asset' && !node.assetId)) throw new Error(t('chooseProjectAsset'));
  for (const mv of nodes.filter((node) => node?.kind === 'multiview')) {
    if (!filledMultiViewSlots(mv.multiView).length) throw new Error(t('mvNoFilledSlots'));
  }
  validatePromptInputs(generators, nodes);

  const mvGen = generators.length === 1 && generators[0].multiViewGen ? generators[0] : null;
  if (mvGen) {
    const chosenViews = viewsForMode().filter((v) => mvGen.multiViewGen.views?.includes(v));
    if (!chosenViews.length) throw new Error(t('mvNeedViews'));
    if (mvGen.generator.channel === 'provider' && mvGen.generator.providerId) {
      const prof = providers.available('image').find((p) => p.id === mvGen.generator.providerId);
      const model = prof?.models?.find((m) => m.id === mvGen.generator.model);
      if (model?.workflow) {
        const previewNodes = nodes.some((n) => n?.kind === 'text' && n.textRole !== 'negative')
          ? nodes
          : [...nodes, { id: 'mv-view-prompt', kind: 'text', text: 'orthographic view', textRole: 'positive' }];
        const plan = resolveWorkflowSlots(model, previewNodes, state.assetsById);
        if (plan.errors.length) {
          const first = plan.errors[0];
          if (first.status === 'unmapped') throw new Error(`${t('wfUnmappedInput')}: ${first.inputNode.label}`);
          const kk = first.status === 'type-mismatch' ? 'wfSlotMismatch' : 'wfSlotMissing';
          throw new Error(`${t(kk)}: #${first.node}.${first.input} (${first.source} #${first.index + 1})`);
        }
      }
    }
    let targetMv = nodes.find((node) => node?.kind === 'multiview')
      ?? (mvGen.multiViewGen.targetNodeId ? editor.nodes().get(mvGen.multiViewGen.targetNodeId) : null);
    if (!targetMv || targetMv.kind !== 'multiview') {
      targetMv = {
        id: crypto.randomUUID(),
        kind: 'multiview',
        x: Math.round(mvGen.x + mvGen.width + 48),
        y: Math.round(mvGen.y),
        width: 480,
        height: 372,
        multiView: defaultMultiViewData(),
      };
      const updatedGen = { ...mvGen, multiViewGen: { ...mvGen.multiViewGen, mode: 'mode2', targetNodeId: targetMv.id } };
      const nextNodes = state.draft.graph.nodes.map((n) => (n.id === mvGen.id ? updatedGen : n)).concat(targetMv);
      const nextGraph = { ...state.draft.graph, nodes: nextNodes };
      state.draft.graph = nextGraph;
      state.draft.assetIds = linkedAssets(nextGraph);
      editor.bind(`${state.project.manifestPath}\n${current().canvasId}`, nextGraph, state.project.assets ?? []);
      renderCanvasState();
    }
    const submitIds = ids.filter((id) => id !== targetMv.id);
    await save();
    const allIssued = [];
    for (const viewKey of chosenViews) {
      const issued = await call('tasks.submit', {
        ...taskScope(),
        requestId: crypto.randomUUID(),
        selectedNodeIds: submitIds,
        targetMultiViewNodeId: targetMv.id,
        targetView: viewKey,
        viewPrompt: viewPromptFor(viewKey),
      });
      allIssued.push(...issued);
    }
    tasks.ingest(allIssued);
    tasks.show(true);
    return;
  }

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

byId('brand-home').addEventListener('click', () => {
  setProjectMenu(false);
  if (state.project) void run(home);
});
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
byId('locate-selected').addEventListener('click', () => {
  const id = editor.selection()[0];
  const node = id ? editor.nodes().get(id) : null;
  if (!node) return;
  editor.reveal(node, nodeControlZoom);
  editor.choose([node.id]);
});
byId('undo-canvas').addEventListener('click', editor.undo);
byId('redo-canvas').addEventListener('click', editor.redo);
byId('group-nodes').addEventListener('click', () => editor.group(editor.selection(), t('node-group')));
byId('multiview-nodes').addEventListener('click', () => modelTools.openMultiView(chosenNodes));
byId('compare-images').addEventListener('click', () => {
  if (chosenNodes.length === 2) imageTools.openCompare(chosenNodes[0], chosenNodes[1]);
});
byId('compare-videos').addEventListener('click', () => {
  if (chosenNodes.length === 2) videoTools.openVideoCompare(chosenNodes[0], chosenNodes[1]);
});
byId('roughcut-videos').addEventListener('click', () => {
  if (chosenNodes.length >= 1) void videoTools.openRoughCut(chosenNodes);
});
byId('delete-nodes').addEventListener('click', () => editor.erase());
byId('collapse-group').addEventListener('click', () => {
  const node = chosenNodes[0];
  if (node) editor.updateNode(node.id, { collapsed: !node.collapsed });
});
for (const option of document.querySelectorAll('[data-add-kind]')) {
  option.addEventListener('click', () => {
    const kind = option.dataset.addKind;
    const data = newCanvasNode(kind, t);
    insertNode(data);
  });
}
document.addEventListener('pointerdown', (event) => {
  if (!(event.target instanceof Element)) return;
  if (!event.target.closest('#node-picker, #add-node')) closeNodePicker();
  if (!event.target.closest('#node-context-menu')) closeNodeContextMenu();
  if (!event.target.closest('#project-control')) setProjectMenu(false);
}, true);
contextMenu.addEventListener('click', (event) => {
  const button = event.target instanceof Element ? event.target.closest('[data-node-action]') : null;
  if (!button) return;
  const targetId = contextNodeId;
  const pastePoint = contextWorldPoint;
  const action = button.dataset.nodeAction;
  closeNodeContextMenu();
  if (action === 'paste') {
    editor.pasteSelection(pastePoint);
    return;
  }
  if (!targetId) return;
  const node = editor.nodes().get(targetId);
  if (!node) return;
  if (action === 'copy') {
    editor.copySelection();
  } else if (action === 'cut') {
    editor.cutSelection();
  } else if (action === 'rename') {
    editor.reveal(node, nodeControlZoom);
    requestAnimationFrame(() => nodeEditor.beginRename(targetId));
  } else if (action === 'toggle-collapse') {
    editor.updateNode(targetId, { collapsed: !node.collapsed });
  } else if (action === 'delete') {
    editor.erase();
  } else if (action === 'reveal-file') {
    if (node.assetId && state.project?.manifestPath) {
      void run(() => call('desktop.revealAsset', { manifestPath: state.project.manifestPath, assetId: node.assetId }));
    }
  } else if (action === 'delete-file') {
    const assetToDelete = node.assetId ? state.assetsById.get(node.assetId) : null;
    if (assetToDelete) void videoTools.openDeleteAsset(assetToDelete);
  } else if (action === 'select-related') {
    const ids = collectUpstreamNodeIds(sceneFrom(state.draft.graph, tasks.tasks()), tasks.tasks(), targetId, { recursive: false });
    editor.choose([...new Set([targetId, ...ids])]);
  } else if (action === 'select-tree') {
    const ids = collectUpstreamNodeIds(sceneFrom(state.draft.graph, tasks.tasks()), tasks.tasks(), targetId, { recursive: true });
    editor.choose([...new Set([targetId, ...ids])]);
  }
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
  else if (agentPane.closeIfOpen(true)) { event.preventDefault(); }
  else editor.choose([]);
});
byId('notice-close').addEventListener('click', clearError);
byId('asset-search').addEventListener('input', renderLibrary);
byId('asset-kind').addEventListener('change', renderLibrary);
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
  const picked = await request('desktop.pickAsset', { kind: 'all' });
  if (!picked) return;
  const sourcePath = typeof picked === 'string' ? picked : picked.path;
  const kind = (typeof picked === 'object' && picked?.kind) ? picked.kind : 'image';
  if (!sourcePath) return;
  await save();
  const project = await call('assets.import', { manifestPath: state.project.manifestPath, sourcePath, kind });
  loadProject(project, state.selectedCanvas);
}));
byId('preferences-button').addEventListener('click', () => {
  settingsPane.open('general');
});
for (const dismiss of document.querySelectorAll('[data-dismiss]')) {
  dismiss.addEventListener('click', () => byId(dismiss.dataset.dismiss).close());
}

document.addEventListener('keydown', (event) => {
  if (!event.ctrlKey || event.altKey || event.metaKey || event.isComposing || document.querySelector('dialog[open]')) return;
  const key = event.key.toLowerCase();
  if (event.shiftKey && key === 'a') {
    event.preventDefault();
    agentPane.toggle();
    return;
  }
  if (event.shiftKey) return;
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

desktopEvents.addEventListener('openProject', ({ detail }) => {
  if (!detail?.manifestPath) return;
  run(async () => {
    await save();
    await openProject(detail.manifestPath);
  });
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

initDialogWindows();
setSettings(state.settings);
run(async () => {
  const { initialProject, settings, maximized, appVersion, dataDirectory } = await request('desktop.ready');
  if (appVersion || dataDirectory) state.appInfo = { appVersion: appVersion || '0.7.5', dataDirectory: dataDirectory || '' };
  setSettings(settings);
  renderWindowState(maximized);
  state.recents = await call('projects.recent');
  void providers.refresh().catch(showError);
  const channelsPromise = settingsPane.refreshChannels().catch(() => {});
  renderRecents();
  if (initialProject) {
    await openProject(initialProject);
    await channelsPromise;
    refreshNodes();
  }
}).then((ok) => {
  if (!ok && state.connected === null) {
    state.connected = false;
    updateStatus();
  }
});
