import { cardBounds, intersection } from './canvas-model.mjs';
import { applyLanguage } from './locale.mjs';
import { formatsForModelTask, getModelCapabilities, getVisibleModelFields } from './model-capabilities.mjs';
import { getVideoCapabilities, getVisibleVideoFields } from './video-capabilities.mjs';
import {
  BUILDING_VIEWS, defaultMultiViewData, defaultMultiViewGenData, filledMultiViewSlots,
  layoutForMode, normalizeMultiViewData, viewsForMode,
} from './multiview-config.mjs';
import { renderWorkflowParameters, updateWorkflowSlotPreview, workflowParameters, formatProviderBalance } from './providers-pane.mjs';
import { workflowEndpoints } from './workflow-utils.mjs';
import {
  AGENT_TASK_TYPES, channelNodeAvailability, defaultAgentTaskData, normalizeAgentTaskData,
} from './agent-node.mjs';

const editableKinds = new Set(['text', 'generator', 'asset', 'group', 'task-output', 'multiview', 'keyframe-pair', 'director', 'agent', 'manifest', 'stage', 'gate']);
export const nodeControlZoom = .55;

export function newCanvasNode(kind, t = (key) => key) {
  if (kind === 'text') return { kind, text: '' };
  if (kind === 'asset' || kind === 'image-asset' || kind === 'model-asset' || kind === 'video-asset') {
    const assetKind = kind === 'image-asset' ? 'image' : kind === 'model-asset' ? 'model' : kind === 'video-asset' ? 'video' : null;
    const title = kind === 'image-asset' ? t('node-image') : kind === 'model-asset' ? t('node-model') : kind === 'video-asset' ? t('node-video') : '';
    return { kind: 'asset', assetId: null, ...(assetKind ? { assetKind } : {}), ...(title ? { title } : {}) };
  }
  if (kind === 'multiview') return { kind, multiView: defaultMultiViewData('mode1') };
  if (kind === 'keyframe-pair') return { kind, keyframes: { firstAssetId: null, lastAssetId: null } };
  if (kind === 'agent') return { kind, title: t('node-agent'), agent: defaultAgentTaskData() };
  if (kind === 'group') return { kind, title: t('node-group'), collapsed: false };
  if (kind === 'multiview-gen') {
    return {
      kind: 'generator',
      generator: { category: 'image', channel: 'provider', providerId: null, model: null, count: 1 },
      multiViewGen: defaultMultiViewGenData('mode1'),
    };
  }
  return { kind: 'generator', generator: { category: kind, channel: 'provider', providerId: null, model: null, count: 1 } };
}

function setOptions(select, items, value) {
  if (select.options.length !== items.length || items.some(([id, label], index) =>
    select.options[index].value !== id || select.options[index].text !== label)) {
    select.replaceChildren(...items.map(([id, label]) => {
      const option = new Option(label, id);
      option.title = label;
      return option;
    }));
  }
  if (select.value !== value) select.value = value;
}

export function createNodeEditor({
  byId, stage, text, canEdit, profiles, getNode, updateNode, getSelection, getAssets, getTasks,
  getProviderBalance, ensureProviderBalance, getVideoPlayback, onInspectAudioWave,
  modelViewport, onOpenNodeHistory, onImageTool, onModelTool, onVideoTool, onAudioTool,
  onAssignMultiViewSlot, onDropFileToMultiViewSlot, onClearMultiViewSlot,
  onAssignKeyframeSlot, onDropFileToKeyframeSlot, onClearKeyframeSlot,
  getManifestOverview, onOpenManifest, onGateDecide, onOpenGateHistory,
  getBlenderTasksForStage, onRunBlenderModeling,
  getAgentChannels, getCurrentAgentChannel, getCurrentAgentModel, onRunAgentNode, onStopAgentNode,
  onRetryTask, onEditTask, onViewTask, canRunTask, onImportAssetNode, onClearSelection,
}) {
  const layer = byId('canvas-node-layer');
  const template = byId('canvas-node-template');
  const marquee = byId('canvas-marquee');
  const views = new Map();
  let frame, composing = null;
  let openDetailsId = null;
  const mediaCaptionKeys = { image: 'kindImage', model: 'kindModel', video: 'kindVideo', audio: 'kindAudio', mask: 'kindMask' };

  function buildMediaUrl(assetId, sha, { poster = false, proxy = false } = {}) {
    const params = [];
    if (poster) params.push('poster=1');
    if (proxy) params.push('proxy=1');
    if (sha) params.push(`v=${encodeURIComponent(sha)}`);
    return `https://media.apeiform.local.invalid/${assetId}${params.length ? `?${params.join('&')}` : ''}`;
  }

  function formatMiniClock(sec) {
    const safe = Number.isFinite(sec) && sec > 0 ? sec : 0;
    return `${String(Math.floor(safe / 60)).padStart(2, '0')}:${String(Math.floor(safe % 60)).padStart(2, '0')}`;
  }

  function paintMiniWave(canvas, peaks, ratio = 0) {
    if (!canvas || !canvas.isConnected) return;
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const w = Math.max(160, canvas.clientWidth || 220);
    const h = Math.max(40, canvas.clientHeight || 56);
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
    }
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);
    const bars = Array.isArray(peaks) && peaks.length ? peaks : new Array(48).fill(0.18);
    const step = w / bars.length;
    const mid = h / 2;
    const style = getComputedStyle(document.documentElement);
    const activeColor = style.getPropertyValue('--wave-active')?.trim() || style.getPropertyValue('--accent-border')?.trim();
    const idleColor = style.getPropertyValue('--wave-idle')?.trim() || style.getPropertyValue('--border-solid-strong')?.trim();
    for (let i = 0; i < bars.length; i++) {
      const amp = Math.max(0.08, Math.min(1, Number(bars[i]) || 0.08));
      const bh = amp * (h - 8);
      ctx.fillStyle = (i / bars.length) <= ratio ? activeColor : idleColor;
      ctx.fillRect(i * step + 0.5, mid - bh / 2, Math.max(1, step - 1.2), bh);
    }
  }

  function mediaCaption(mediaKind, fallbackKey = 'assets') {
    return text(mediaCaptionKeys[mediaKind] ?? fallbackKey);
  }

  function resolveSourceTask(node) {
    if (!node || !getTasks) return null;
    const list = getTasks() ?? [];
    if (node.taskId) {
      const direct = list.find((task) => task.taskId === node.taskId);
      if (direct) return direct;
    }
    if (node.assetId) {
      return list.find((task) => task.outputs?.some((out) => out.assetId === node.assetId)) ?? null;
    }
    return null;
  }

  function createView(initialNode) {
    const card = template.content.firstElementChild.cloneNode(true);
    const field = (name) => card.querySelector(`[data-node-control="${name}"]`);
    const id = initialNode.id;
    const imageToolbar = field('image-toolbar'), modelToolbar = field('model-toolbar'), videoToolbar = field('video-toolbar'), audioToolbar = field('audio-toolbar'), historyBtn = field('history-btn');
    const kind = field('kind'), textRole = field('text-role'), titleText = field('title-text'), title = field('title'), rank = field('rank');
    const prompt = field('text'), assetSelect = field('asset'), assetHint = field('asset-hint');
    const mvFields = field('multiview-fields'), mvCountBadge = field('mv-count'), mvNet = field('mv-net');
    const kfFields = field('keyframes-fields'), kfCountBadge = field('kf-count');
    const kfFirstSlot = card.querySelector('[data-kf-slot="first"]'), kfLastSlot = card.querySelector('[data-kf-slot="last"]');
    const kfSlotMap = {
      first: {
        el: kfFirstSlot,
        img: card.querySelector('[data-kf-img="first"]'),
        placeholder: card.querySelector('[data-kf-placeholder="first"]'),
        clearBtn: card.querySelector('[data-kf-clear="first"]'),
      },
      last: {
        el: kfLastSlot,
        img: card.querySelector('[data-kf-img="last"]'),
        placeholder: card.querySelector('[data-kf-placeholder="last"]'),
        clearBtn: card.querySelector('[data-kf-clear="last"]'),
      },
    };
    const channel = field('channel'), model = field('model'), countLabel = field('count-label'), count = field('count');
    const providerBalanceRow = field('provider-balance-row'), providerBalanceText = field('provider-balance-text'), providerBalanceRefresh = field('provider-balance-refresh');
    const mvGenPanel = field('mv-gen-panel'), mvGenAll = field('mv-gen-all'), mvGenNone = field('mv-gen-none'), mvGenViews = field('mv-gen-views');
    const endpointSummary = field('workflow-endpoint-summary');
    const imageParams = field('image-params'), aspectRatio = field('aspect-ratio');
    const sizeSelect = field('size'), sizeCustom = field('size-custom'), outputFormat = field('output-format');
    const quality = field('quality'), seedInput = field('seed'), watermarkSelect = field('watermark');
    const modelParams = field('model-params'), modelTaskType = field('model-task-type');
    const modelMultiViewWrap = field('model-multiview-wrap'), modelMultiView = field('model-multiview');
    const modelFormatWrap = field('model-format-wrap'), modelFormat = field('model-format');
    const modelTopologyWrap = field('model-topology-wrap'), modelTopology = field('model-topology');
    const modelFaceLimitWrap = field('model-face-limit-wrap'), modelFaceLimit = field('model-face-limit');
    const modelTextureWrap = field('model-texture-wrap'), modelTexture = field('model-texture');
    const modelTextureSizeWrap = field('model-texture-size-wrap'), modelTextureSize = field('model-texture-size');
    const modelHdTextureWrap = field('model-hd-texture-wrap'), modelHdTexture = field('model-hd-texture');
    const modelRigTypeWrap = field('model-rig-type-wrap'), modelRigType = field('model-rig-type');
    const modelRigSpecWrap = field('model-rig-spec-wrap'), modelRigSpec = field('model-rig-spec');
    const modelAnimationWrap = field('model-animation-wrap'), modelAnimation = field('model-animation');
    const modelUvBakeWrap = field('model-uv-bake-wrap'), modelUvBake = field('model-uv-bake');
    const modelPartStagedWrap = field('model-part-staged-wrap'), modelPartStaged = field('model-part-staged');
    const modelPartPostWrap = field('model-part-post-wrap'), modelPartPost = field('model-part-post');
    const modelSegmentGranularityWrap = field('model-segment-granularity-wrap'), modelSegmentGranularity = field('model-segment-granularity');
    const modelSplitConnectivityWrap = field('model-split-connectivity-wrap'), modelSplitConnectivity = field('model-split-connectivity');
    const modelCostHint = field('model-cost-hint');
    const videoParams = field('video-params'), videoTaskType = field('video-task-type');
    const videoDurationWrap = field('video-duration-wrap'), videoDuration = field('video-duration');
    const videoResolutionWrap = field('video-resolution-wrap'), videoResolution = field('video-resolution');
    const videoAspectRatioWrap = field('video-aspect-ratio-wrap'), videoAspectRatio = field('video-aspect-ratio');
    const videoFpsWrap = field('video-fps-wrap'), videoFps = field('video-fps');
    const videoMotionWrap = field('video-motion-wrap'), videoMotionStrength = field('video-motion-strength');
    const videoExtendDirWrap = field('video-extend-dir-wrap'), videoExtendDir = field('video-extend-dir');
    const videoExtendSecWrap = field('video-extend-sec-wrap'), videoExtendSec = field('video-extend-sec');
    const videoExtendSegWrap = field('video-extend-seg-wrap'), videoExtendSeg = field('video-extend-seg');
    const videoUpscaleWrap = field('video-upscale-wrap'), videoUpscaleScale = field('video-upscale-scale');
    const videoTargetFpsWrap = field('video-target-fps-wrap'), videoTargetFps = field('video-target-fps');
    const videoAudioWrap = field('video-audio-wrap'), videoWithAudio = field('video-with-audio');
    const workflow = field('workflow'), media = field('image'), modelViewportEl = field('model-viewport');
    const videoBox = field('video-box'), videoPoster = field('video-poster'), videoEl = field('video');
    const videoPlayOverlay = field('video-play-overlay'), videoBadge = field('video-badge');
    const videoPlayBtn = field('video-play'), videoPrevBtn = field('video-prev'), videoNextBtn = field('video-next');
    const videoSeek = field('video-seek'), videoTime = field('video-time'), videoMuteBtn = field('video-mute');
    const audioBox = field('audio-box'), audioWave = field('audio-wave'), audioEl = field('audio');
    const audioPlayBtn = field('audio-play'), audioSeek = field('audio-seek'), audioTime = field('audio-time'), audioMuteBtn = field('audio-mute');
    const manifestFields = field('manifest-fields'), manifestTotal = field('manifest-total'), manifestCats = field('manifest-cats');
    const manifestPending = field('manifest-pending'), manifestDist = field('manifest-dist'), manifestPreview = field('manifest-preview');
    const manifestOpenBtn = field('manifest-open-btn');
    const stageFields = field('stage-fields'), stageTypeSelect = field('stage-type'), stageStatusSelect = field('stage-status');
    const stageStatusPill = field('stage-status-pill'), stageNotes = field('stage-notes');
    const blenderPanel = field('blender-panel'), blenderStatusPill = field('blender-status-pill');
    const blenderItemSelect = field('blender-item'), blenderTemplateSelect = field('blender-template');
    const blenderFormatSelect = field('blender-format'), blenderRunBtn = field('blender-run-btn');
    const blenderResultBox = field('blender-result'), blenderPreviewImg = field('blender-preview-img');
    const blenderMetricsEl = field('blender-metrics'), blenderExportPathEl = field('blender-export-path');
    const gateFields = field('gate-fields'), gateCodeSelect = field('gate-code'), gateStatusPill = field('gate-status-pill');
    const gateLastMeta = field('gate-last-meta'), gateNotes = field('gate-notes');
    const gateApproveBtn = field('gate-approve-btn'), gateRejectBtn = field('gate-reject-btn'), gateHistoryBtn = field('gate-history-btn');
    const agentFields = field('agent-fields'), agentTaskType = field('agent-task-type');
    const agentStatus = field('agent-status'), agentChannel = field('agent-channel'), agentModel = field('agent-model');
    const agentEffortWrap = field('agent-effort-wrap'), agentEffort = field('agent-effort');
    const agentInstructions = field('agent-instructions'), agentRunBtn = field('agent-run-btn');
    const agentStopBtn = field('agent-stop-btn'), agentProgressWrap = field('agent-progress-wrap'), agentProgress = field('agent-progress');
    const agentProgressText = field('agent-progress-text'), agentSummary = field('agent-summary');
    const agentBatchHint = field('agent-batch-hint'), agentBatchList = field('agent-batch-list');
    const agentBatchSummary = field('agent-batch-summary'), agentBatchItems = field('agent-batch-items');
    const agentError = field('agent-error');
    const agentResultFields = field('agent-result-fields'), agentResultPreview = field('agent-result-preview');
    const agentResultMetrics = field('agent-result-metrics'), agentResultPath = field('agent-result-path');
    const agentResultSummary = field('agent-result-summary'), legacyNodeNote = field('legacy-node-note');
    const details = field('detail'), error = field('error');
    const detailFull = field('detail-full'), summaryEl = field('summary');
    const resultActions = field('result-actions'), assetImportBtn = field('asset-import-btn');
    const failureActions = field('failure-actions'), taskRetryBtn = field('task-retry-btn');
    const taskEditBtn = field('task-edit-btn'), taskViewBtn = field('task-view-btn');
    const failureNote = field('failure-note');
    const detailsBtn = field('details-btn'), countSplitPreview = field('count-split-preview');
    const mvGenBuilding = field('mv-gen-building');
    const resizeHandle = field('resize');
    const textNode = initialNode.kind === 'text';
    const assetNode = initialNode.kind === 'asset';
    const multiviewNode = initialNode.kind === 'multiview';
    const keyframeNode = initialNode.kind === 'keyframe-pair';
    const generatorNode = initialNode.kind === 'generator';
    const manifestNode = initialNode.kind === 'manifest';
    const stageNode = initialNode.kind === 'stage';
    const gateNode = initialNode.kind === 'gate';
    const agentNode = initialNode.kind === 'agent';
    const legacyNode = manifestNode || stageNode || gateNode;
    const compactNode = new Set(['text', 'generator', 'asset', 'task-output', 'multiview', 'keyframe-pair', 'agent', 'group'])
      .has(initialNode.kind);
    const hasAgentResult = Boolean(initialNode.agentResult);
    const previewNode = assetNode || initialNode.kind === 'task-output';
    if (!textNode) { prompt.remove(); textRole.remove(); }
    else textRole.hidden = false;
    if (!assetNode) field('asset-fields').remove();
    if (!multiviewNode) mvFields.remove();
    else mvFields.hidden = false;
    if (!keyframeNode) kfFields?.remove();
    else if (kfFields) kfFields.hidden = false;
    if (!generatorNode) field('generator-fields').remove();
    if (!manifestNode) manifestFields?.remove();
    else if (manifestFields) manifestFields.hidden = false;
    if (!stageNode) stageFields?.remove();
    else if (stageFields) stageFields.hidden = false;
    if (!gateNode) gateFields?.remove();
    else if (gateFields) gateFields.hidden = legacyNode;
    if (!agentNode) agentFields?.remove();
    else if (agentFields) agentFields.hidden = false;
    if (!hasAgentResult) agentResultFields?.remove();
    else if (agentResultFields) agentResultFields.hidden = false;
    if (!previewNode) { imageToolbar?.remove(); modelToolbar?.remove(); videoToolbar?.remove(); audioToolbar?.remove(); media.remove(); modelViewportEl.remove(); videoBox?.remove(); audioBox?.remove(); }
    card.dataset.nodeId = id;
    card.dataset.kind = initialNode.kind;
    card.dataset.compact = String(compactNode);
    const markDetail = (el) => { if (el) el.dataset.nodeDetail = 'true'; };
    if (compactNode) {
      // Editable/adjustable parameters stay visible on the node card by default;
      // ONLY read-only metadata, diagnostics, hints, summaries, and paths are folded behind the floating Details button.
      markDetail(detailFull);
      if (generatorNode) {
        markDetail(countSplitPreview);
        markDetail(endpointSummary);
        markDetail(modelCostHint);
        markDetail(providerBalanceRow);
      }
      if (agentNode && agentFields) {
        markDetail(agentBatchHint);
        markDetail(agentBatchList);
        markDetail(agentSummary);
      }
      if (previewNode) {
        markDetail(agentResultMetrics);
        markDetail(agentResultPath);
        markDetail(agentResultSummary);
      }
    }
    const hasDetails = Boolean(card.querySelector('[data-node-detail="true"]'));
    if (detailsBtn) detailsBtn.hidden = !hasDetails || legacyNode;
    applyLanguage(document.documentElement.lang, card);

    let current, assets, focusEdit, editable, workflowModel, displayedParameters, selectionSignature = '', mediaUrl, videoUrl, videoPosterUrl, audioUrl, currentTask = null;
    let blenderPreviewUrl = null, blenderRunning = false;
    let videoActivated = false, videoUsingProxy = false, audioWaveKey = null, audioPeaks = null;
    let modelKey = null, modelViewHandle = null;
    let mvRendered = false, mvSlotViews = new Map();
    let mvGenRendered = false, mvGenCheckboxes = new Map();
    let geometry = '';
    let renaming = false, titleBeforeRename = null;
    let retryAllowed = false;
    function setError(message = '') {
      error.textContent = message;
      error.hidden = !message;
    }

    function formatBytes(bytes) {
      const value = Number(bytes);
      if (!Number.isFinite(value) || value < 0) return '';
      if (value < 1024) return `${value} B`;
      if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} KB`;
      return `${(value / (1024 * 1024)).toFixed(2)} MB`;
    }

    function outputMetadata(node, info, task) {
      const lines = [];
      if (info?.name) lines.push(`${text('nodeFile')}: ${info.name}`);
      if (info?.kind) lines.push(`${text('kind')}: ${mediaCaption(info.kind)}`);
      const size = formatBytes(info?.sizeBytes);
      if (size) lines.push(`${text('assetFileSize')}: ${size}`);
      if (task?.provider?.name) lines.push(`${text('historyChannel')}: ${task.provider.name}`);
      const modelName = task?.provider?.modelName || task?.settings?.model || '';
      if (modelName) lines.push(`${text('historyModel')}: ${modelName}`);
      if (task?.taskId) lines.push(`${text('nodeTaskId')}: ${String(task.taskId).slice(0, 8)}`);
      return lines.join('\n');
    }

    function updateTitleDisplay() {
      const latest = getNode(id) ?? current;
      const info = assets?.get(latest?.assetId);
      if (renaming) {
        titleText.hidden = true;
        title.hidden = false;
      } else {
        const display = legacyNode
          ? text('legacyNodeTitle')
          : latest?.kind === 'task-output' ? (latest?.title || '') : (latest?.title || info?.name || '');
        if (titleText.textContent !== display) titleText.textContent = display;
        titleText.title = display;
        titleText.hidden = !display;
        title.hidden = true;
      }
    }

    function setEditable(force = false) {
      const enabled = canEdit();
      if (!force && editable === enabled) return;
      editable = enabled;
      for (const control of card.querySelectorAll('input, textarea, select, button')) {
        if (legacyNode) {
          if (control.matches('input, textarea')) control.readOnly = true;
          control.disabled = true;
          continue;
        }
        if (control === historyBtn || control === manifestOpenBtn || control === gateHistoryBtn ||
            control === detailsBtn || control === taskViewBtn ||
            control.dataset.imgTool === 'img-preview' ||
            control.dataset.modelTool === 'model-inspect' || control.dataset.videoTool === 'vid-inspect' ||
            control.dataset.audioTool === 'aud-inspect' || control.closest('.video-card-controls') ||
            control.closest('.audio-card-controls') || control === videoPlayOverlay) {
          control.disabled = false;
          continue;
        }
        if (control === taskRetryBtn) control.disabled = !enabled || !retryAllowed;
        else if (control.matches('input:not([type=checkbox]), textarea')) control.readOnly = !enabled;
        else if (control.classList.contains('workflow-reset-btn')) control.disabled = !enabled || control.dataset.clean === 'true';
        else control.disabled = !enabled;
      }
      if (legacyNodeNote) legacyNodeNote.hidden = !legacyNode;
      if (manifestOpenBtn) manifestOpenBtn.hidden = legacyNode;
      if (gateApproveBtn) gateApproveBtn.hidden = legacyNode;
      if (gateRejectBtn) gateRejectBtn.hidden = legacyNode;
      if (gateHistoryBtn) gateHistoryBtn.hidden = legacyNode;
    }

    function currentModelCaps(settings) {
      if (!settings || settings.category !== 'model') return getModelCapabilities(null, null);
      const profile = settings.providerId ? profiles(settings.category).find((entry) => entry.id === settings.providerId) : null;
      return getModelCapabilities(profile, settings.model);
    }

    function syncModelOptionControls(caps, uiTask, parsed = {}) {
      const fmts = formatsForModelTask(caps, uiTask);
      const fmtOpts = [['', text('paramDefault')], ...fmts.map((f) => [f, f.toUpperCase()])];
      const nextFmt = typeof parsed.targetFormat === 'string' && fmts.includes(parsed.targetFormat) ? parsed.targetFormat : '';
      setOptions(modelFormat, fmtOpts, nextFmt);

      const texSizes = caps.textureSizes ?? [];
      const texOpts = [['', text('paramDefault')], ...texSizes.map((s) => [s, `${s}px`])];
      const savedTexSize = parsed.textureSize != null ? String(parsed.textureSize) : '';
      setOptions(modelTextureSize, texOpts, texSizes.includes(savedTexSize) ? savedTexSize : '');

      const rigTypes = caps.rigTypes ?? [];
      setOptions(modelRigType, [['', text('paramDefault')], ...rigTypes.map((r) => [r, text(`rigType_${r}`)])],
        typeof parsed.rigType === 'string' && rigTypes.includes(parsed.rigType) ? parsed.rigType : '');

      const rigSpecs = caps.rigSpecs ?? [];
      setOptions(modelRigSpec, [['', text('paramDefault')], ...rigSpecs.map((s) => [s, text(`rigSpec_${s}`)])],
        typeof parsed.rigSpec === 'string' && rigSpecs.includes(parsed.rigSpec) ? parsed.rigSpec : '');

      const anims = caps.animations ?? [];
      setOptions(modelAnimation, [['', text('paramDefault')], ...anims.map((a) => [a, text(`anim_${a}`)])],
        typeof parsed.animation === 'string' && anims.includes(parsed.animation) ? parsed.animation : '');

      const segGrans = caps.segmentGranularities ?? [];
      setOptions(modelSegmentGranularity, [['', text('paramDefault')], ...segGrans.map((g) => [g, text(`seg_${g}`)])],
        typeof parsed.segmentGranularity === 'string' && segGrans.includes(parsed.segmentGranularity) ? parsed.segmentGranularity : '');
    }

    function syncModelFieldVisibility(caps, uiTask, textureChecked) {
      const vis = getVisibleModelFields(caps, uiTask, textureChecked);
      modelMultiViewWrap.hidden = !vis.multiView;
      modelFormatWrap.hidden = !vis.targetFormat;
      modelTopologyWrap.hidden = !vis.topology;
      modelFaceLimitWrap.hidden = !vis.faceLimit;
      modelTextureWrap.hidden = !vis.texture;
      modelTextureSizeWrap.hidden = !vis.textureSize;
      modelHdTextureWrap.hidden = !vis.hdTexture;
      modelRigTypeWrap.hidden = !vis.rigType;
      modelRigSpecWrap.hidden = !vis.rigSpec;
      modelAnimationWrap.hidden = !vis.animation;
      modelUvBakeWrap.hidden = !vis.bakeUv;
      modelPartStagedWrap.hidden = !vis.stagedGeneration;
      modelPartPostWrap.hidden = !vis.postProcess;
      modelSegmentGranularityWrap.hidden = !vis.segmentGranularity;
      modelSplitConnectivityWrap.hidden = !vis.splitByConnectivity;
      return vis;
    }

    function countSplitInfo(node, count) {
      const selected = getSelection?.() ?? [];
      const textNode = selected.find((entry) => entry?.kind === 'text' && entry.textRole !== 'negative' && String(entry.text ?? '').trim());
      const raw = String(textNode?.text ?? '');
      const lines = raw.replace(/\r\n/g, '\n').split('\n');
      const numbered = [];
      for (const line of lines) {
        const trimmed = line.trim();
        const match = trimmed.match(/^(\d+)[.)、]\s*(.+)$/);
        if (match) numbered.push({ number: Number(match[1]), text: match[2].trim() });
      }
      const byNumber = new Map(numbered.map((item) => [item.number, item.text]));
      const ok = numbered.length === count && Array.from({ length: count }, (_, index) => index + 1).every((number) => byNumber.has(number));
      const preview = Array.from({ length: count }, (_, index) => `${index + 1}. ${byNumber.get(index + 1) ?? text('nodeSummaryEmptyPrompt')}`).join('\n');
      return { ok, hasPrompt: Boolean(raw.trim()), preview };
    }

    function syncCountSplitPreview(node) {
      if (!countSplitPreview) return;
      const count = Math.max(1, Number(node?.generator?.count) || 1);
      if (node?.kind !== 'generator' || count <= 1 || node.multiViewGen) {
        countSplitPreview.hidden = true;
        countSplitPreview.textContent = '';
        delete countSplitPreview.dataset.state;
        return;
      }
      const info = countSplitInfo(node, count);
      countSplitPreview.hidden = false;
      countSplitPreview.dataset.state = info.ok ? 'ready' : 'warning';
      countSplitPreview.textContent = info.ok
        ? `${text('countSplitReady').replace('{count}', String(count))}\n${info.preview}`
        : info.hasPrompt
          ? text('countSplitWarning').replace('{count}', String(count))
          : text('countSplitWarningNoPrompt').replace('{count}', String(count));
    }

    function friendlyFailure(raw) {
      const message = String(raw ?? '').trim();
      if (!message) return text('failedReasonUnknown');
      if (/MissingParameter|missing.*prompt|prompt.*missing|缺少.*提示词/i.test(message)) return text('failedMissingPrompt');
      if (/provider-validation|endpoint rejected.*parameter|参数.*校验|参数.*不完整/i.test(message)) return text('failedInvalidParameters');
      if (/timeout|timed out|超时/i.test(message)) return text('failedTimeout');
      if (/network|connection|ECONN|fetch failed|socket|连接失败/i.test(message)) return text('failedNetwork');
      return message.length > 120 ? `${message.slice(0, 117)}…` : message;
    }

    function nodeMetadata(node, info, task, caption) {
      const lines = [];
      if (node.kind === 'task-output' || node.kind === 'asset') {
        const out = outputMetadata(node, info, task);
        if (out) return out;
        lines.push(`${text('kind')}: ${caption}`);
        if (node.assetKind) lines.push(`${text('assetType')}: ${mediaCaption(node.assetKind)}`);
        lines.push(`ID: ${String(node.id).slice(0, 8)}`);
        return lines.join('\n');
      }
      if (node.kind === 'text') {
        const content = String(node.text ?? '');
        const lineCount = content ? content.replace(/\r\n/g, '\n').split('\n').length : 0;
        lines.push(`${text('kind')}: ${caption} (${text(`textRole${(node.textRole || 'normal')[0].toUpperCase()}${(node.textRole || 'normal').slice(1)}`)})`);
        lines.push(`字符数: ${content.length} · 行数: ${lineCount}`);
        lines.push(`ID: ${String(node.id).slice(0, 8)}`);
        return lines.join('\n');
      }
      if (node.kind === 'generator') {
        const channelName = node.generator?.providerId ? (channel?.selectedOptions?.[0]?.textContent?.trim() || node.generator.providerId) : text('nodeSummaryUnconfigured');
        const modelName = node.generator?.model ? (model?.selectedOptions?.[0]?.textContent?.trim() || node.generator.model) : text('nodeSummaryUnconfigured');
        lines.push(`${text('kind')}: ${caption}`);
        lines.push(`${text('channel')}: ${channelName}`);
        lines.push(`${text('model')}: ${modelName}`);
        if (node.multiViewGen) {
          const views = Array.isArray(node.multiViewGen.views) ? node.multiViewGen.views : [];
          lines.push(`${text('mvViewsLabel')}: ${views.length} (${views.map((v) => text(`mvSlot_${v}`)).join(' / ') || '—'})`);
        } else {
          lines.push(`${text('count')}: ${Math.max(1, Number(node.generator?.count) || 1)}`);
        }
        lines.push(`ID: ${String(node.id).slice(0, 8)}`);
        return lines.join('\n');
      }
      if (node.kind === 'multiview') {
        const filled = filledMultiViewSlots(node.multiView);
        lines.push(`${text('kind')}: ${caption}`);
        lines.push(`${text('mvViewsLabel')}: ${filled.length}/${viewsForMode().length}`);
        if (filled.length) lines.push(filled.map((s) => text(`mvSlot_${s.view}`)).join(' · '));
        lines.push(`ID: ${String(node.id).slice(0, 8)}`);
        return lines.join('\n');
      }
      if (node.kind === 'agent') {
        const taskData = normalizeAgentTaskData(node.agent);
        lines.push(`${text('kind')}: ${caption}`);
        lines.push(`${text('agentTaskType')}: ${text(`agentTask_${taskData.taskType}`)}`);
        lines.push(`${text('agentStatus')}: ${text(`agentNodeStatus_${taskData.status}`)}`);
        if (taskData.runCount > 0) lines.push(`运行次数: ${taskData.runCount}`);
        lines.push(`ID: ${String(node.id).slice(0, 8)}`);
        return lines.join('\n');
      }
      if (node.kind === 'group') {
        lines.push(`${text('kind')}: ${caption}`);
        lines.push(`${node.collapsed ? text('expandGroup') : text('collapseGroup')}`);
        lines.push(`ID: ${String(node.id).slice(0, 8)}`);
        return lines.join('\n');
      }
      lines.push(`${text('kind')}: ${caption}`);
      lines.push(`ID: ${String(node.id).slice(0, 8)}`);
      return lines.join('\n');
    }

    function updateSummary(node, info, mediaKind, caption) {
      // Adjustable parameters are now shown directly on the node card; never show redundant summary prose.
      if (summaryEl) {
        summaryEl.textContent = '';
        summaryEl.hidden = true;
      }
      const emptyAsset = node.kind === 'asset' && (!node.assetId || info?.missing);
      if (assetImportBtn) assetImportBtn.hidden = !emptyAsset;
      const failed = node.kind === 'task-output' && ['failed', 'blocked', 'cancelled', 'interrupted'].includes(node.outputStatus ?? node.taskStatus ?? '');
      const hasProvider = Boolean(currentTask?.provider);
      const runnable = currentTask ? (canRunTask ? canRunTask(currentTask) : true) : false;
      retryAllowed = Boolean(failed && currentTask && hasProvider && runnable);
      if (taskRetryBtn) taskRetryBtn.disabled = !retryAllowed || !canEdit();
      if (failureNote) {
        const note = failed && currentTask && !retryAllowed
          ? (!hasProvider ? text('failedRetryLegacy') : text('failedRetryUnavailable'))
          : '';
        failureNote.textContent = note;
        failureNote.hidden = !note;
      }
      if (failureActions) failureActions.hidden = !(failed && currentTask);
      if (resultActions) resultActions.hidden = !(emptyAsset || (failureActions && !failureActions.hidden));
    }

    function closeDetails() {
      if (card.dataset.detailsOpen !== 'true') return;
      delete card.dataset.detailsOpen;
      detailsBtn?.setAttribute('aria-expanded', 'false');
      if (openDetailsId === id) openDetailsId = null;
    }

    function setDetailsOpen(open) {
      if (open) {
        if (openDetailsId && openDetailsId !== id) views.get(openDetailsId)?.closeDetails?.();
        openDetailsId = id;
        card.dataset.detailsOpen = 'true';
        detailsBtn?.setAttribute('aria-expanded', 'true');
      } else closeDetails();
    }

    function syncGenerator(settings) {
      const available = profiles(settings.category);
      const profile = settings.providerId ? available.find(({ id }) => id === settings.providerId) : null;
      const provider = settings.providerId ?? '';
      const items = [['', text('chooseChannel')], ...available.map(({ id, name }) => [id, name])];
      if (settings.providerId && !profile) items.push([settings.providerId, text('unavailableProvider')]);
      setOptions(channel, items, provider);
      const models = profile?.models ?? [];
      const selected = models.find((entry) => entry.id === settings.model);
      const options = [['', text('chooseModel')], ...models.map(({ id, name }) => [id, name])];
      if (profile && settings.model && !selected) options.push([settings.model, settings.model]);
      setOptions(model, options, profile ? (settings.model ?? '') : '');
      if (providerBalanceRow && providerBalanceText && providerBalanceRefresh) {
        if (!profile || profile.kind !== 'json-api') {
          providerBalanceRow.hidden = true;
          delete providerBalanceRow.dataset.low;
        } else if (!profile.api?.balancePath) {
          providerBalanceRow.hidden = false;
          delete providerBalanceRow.dataset.low;
          providerBalanceText.textContent = text('balanceNotConfigured');
          providerBalanceRefresh.hidden = true;
        } else {
          providerBalanceRow.hidden = false;
          providerBalanceRefresh.hidden = false;
          let balState = getProviderBalance?.(profile.id);
          if (!balState && ensureProviderBalance) {
            void ensureProviderBalance(profile.id, false);
            balState = getProviderBalance?.(profile.id);
          }
          providerBalanceRefresh.disabled = balState?.status === 'loading';
          if (balState?.balance) {
            providerBalanceText.textContent = formatProviderBalance(balState.balance, profile, text);
            providerBalanceRow.dataset.low = String(!!balState.balance.low);
          } else if (balState?.status === 'loading') {
            delete providerBalanceRow.dataset.low;
            providerBalanceText.textContent = text('balanceLoading');
          } else {
            delete providerBalanceRow.dataset.low;
            providerBalanceText.textContent = text('balanceUnavailable');
          }
        }
      }
      const isWf = !!selected?.workflow;
      const isMvGen = !!current?.multiViewGen;
      if (countLabel) countLabel.hidden = isWf || isMvGen;
      if (mvGenPanel) {
        mvGenPanel.hidden = !isMvGen;
        if (isMvGen) syncMultiViewGenPanel(current.multiViewGen);
      }
      if (endpointSummary) {
        const eps = isWf ? workflowEndpoints(selected) : [];
        endpointSummary.hidden = !isWf || !eps.length;
        if (!endpointSummary.hidden) {
          endpointSummary.textContent = `${text('wfFormalCount')} (${eps.length}): ${eps.map((e) => e.label || `#${e.node}`).join(' · ')}`;
        }
      }
      if (count.valueAsNumber !== settings.count && (document.activeElement !== count || count.validity.valid)) count.value = settings.count;
      const showImageParams = settings.category === 'image' && !selected?.workflow;
      imageParams.hidden = !showImageParams;
      if (showImageParams) {
        let parsed = {};
        try { parsed = JSON.parse(settings.parameters ?? '{}') || {}; } catch { parsed = {}; }
        aspectRatio.value = typeof parsed.aspectRatio === 'string' ? parsed.aspectRatio : '';
        const savedSize = typeof parsed.size === 'string' ? parsed.size : '';
        const presetSize = [...sizeSelect.options].some((opt) => opt.value && opt.value !== '__custom__' && opt.value === savedSize);
        if (document.activeElement === sizeCustom || (sizeSelect.value === '__custom__' && !savedSize && card.contains(document.activeElement))) {
          sizeSelect.value = '__custom__';
          sizeCustom.hidden = false;
        } else if (!savedSize) {
          sizeSelect.value = '';
          sizeCustom.hidden = true;
          sizeCustom.value = '';
        } else if (presetSize) {
          sizeSelect.value = savedSize;
          sizeCustom.hidden = true;
        } else {
          sizeSelect.value = '__custom__';
          sizeCustom.hidden = false;
          sizeCustom.value = savedSize;
        }
        outputFormat.value = typeof parsed.outputFormat === 'string' ? parsed.outputFormat : '';
        quality.value = typeof parsed.quality === 'string' ? parsed.quality : '';
        if (document.activeElement !== seedInput) {
          seedInput.value = Number.isInteger(parsed.seed) ? String(parsed.seed) : '';
        }
        watermarkSelect.value = parsed.watermark === true ? 'true' : parsed.watermark === false ? 'false' : '';
      }
      const showModelParams = settings.category === 'model' && !selected?.workflow;
      modelParams.hidden = !showModelParams;
      if (showModelParams) {
        const caps = currentModelCaps(settings);
        let parsed = {};
        try { parsed = JSON.parse(settings.parameters ?? '{}') || {}; } catch { parsed = {}; }
        const rawTask = typeof parsed.taskType === 'string' && parsed.taskType ? parsed.taskType : 'text_to_model';
        const candTask = rawTask === 'generate' ? 'text_to_model' : rawTask === 'multiview_to_model' ? 'image_to_model' : rawTask;
        const uiTask = caps.tasks.includes(candTask) ? candTask : (caps.tasks[0] ?? 'text_to_model');
        setOptions(modelTaskType, caps.tasks.map((t) => [t, text(`modelOp_${t}`)]), uiTask);
        syncModelOptionControls(caps, uiTask, parsed);
        modelMultiView.checked = uiTask === 'image_to_model' && !!caps.multiView && (parsed.multiView === true || rawTask === 'multiview_to_model');
        modelTopology.value = typeof parsed.topology === 'string' ? parsed.topology : '';
        if (document.activeElement !== modelFaceLimit) {
          modelFaceLimit.value = Number.isInteger(parsed.faceLimit) ? String(parsed.faceLimit) : '';
        }
        modelTexture.checked = parsed.texture !== false;
        modelHdTexture.checked = parsed.hdTexture === true;
        modelUvBake.checked = parsed.bakeUv !== false;
        modelPartStaged.checked = parsed.stagedGeneration === true;
        modelPartPost.checked = parsed.postProcess !== false;
        modelSplitConnectivity.checked = parsed.splitByConnectivity !== false;
        syncModelFieldVisibility(caps, uiTask, modelTexture.checked);
        const unit = selected?.price;
        modelCostHint.textContent = unit
          ? `${text('estimatedCost')}: ${(unit.perOutput * (settings.count || 1)).toFixed(2)} ${unit.currency} (${unit.version})`
          : text('modelNoPriceHint');
      }
      const showVideoParams = settings.category === 'video' && !selected?.workflow;
      if (videoParams) {
        videoParams.hidden = !showVideoParams;
        if (showVideoParams) {
          const vCaps = getVideoCapabilities(profile, settings.model);
          let vParsed = {};
          try { vParsed = JSON.parse(settings.parameters ?? '{}') || {}; } catch { vParsed = {}; }
          const rawOp = typeof vParsed.taskType === 'string' && vParsed.taskType ? vParsed.taskType : vCaps.defaults.taskType;
          const uiOp = vCaps.operations.includes(rawOp) ? rawOp : vCaps.operations[0];
          const vis = getVisibleVideoFields(vCaps, uiOp);
          setOptions(videoTaskType, vCaps.operations.map((op) => [op, text(`videoOp_${op}`)]), uiOp);
          setOptions(videoDuration, vCaps.durations.map((d) => [String(d), `${d}s`]), String(vParsed.duration ?? vCaps.defaults.duration));
          setOptions(videoResolution, vCaps.resolutions.map((r) => [r, r.toUpperCase()]), String(vParsed.resolution ?? vCaps.defaults.resolution));
          setOptions(videoAspectRatio, vCaps.aspectRatios.map((a) => [a, a]), String(vParsed.aspectRatio ?? vCaps.defaults.aspectRatio));
          setOptions(videoFps, vCaps.fpsOptions.map((f) => [String(f), `${f} fps`]), String(vParsed.fps ?? vCaps.defaults.fps));
          if (document.activeElement !== videoMotionStrength) {
            videoMotionStrength.value = vParsed.motionStrength != null ? String(vParsed.motionStrength) : String(vCaps.defaults.motionStrength ?? 0.5);
          }
          videoExtendDir.value = vParsed.extendDirection === 'backward' ? 'backward' : 'forward';
          if (document.activeElement !== videoExtendSec) videoExtendSec.value = String(vParsed.extendSeconds ?? 5);
          if (document.activeElement !== videoExtendSeg) videoExtendSeg.value = String(vParsed.extendSegments ?? 1);
          videoUpscaleScale.value = String(vParsed.upscaleScale ?? 2);
          videoTargetFps.value = String(vParsed.targetFps ?? 60);
          videoWithAudio.checked = vParsed.withAudio === true;
          if (videoDurationWrap) videoDurationWrap.hidden = !vis.showDuration;
          if (videoResolutionWrap) videoResolutionWrap.hidden = !vis.showResolution;
          if (videoAspectRatioWrap) videoAspectRatioWrap.hidden = !vis.showAspectRatio;
          if (videoFpsWrap) videoFpsWrap.hidden = !vis.showFps;
          if (videoMotionWrap) videoMotionWrap.hidden = !vis.showMotionStrength;
          if (videoExtendDirWrap) videoExtendDirWrap.hidden = !vis.showExtendDirection;
          if (videoExtendSecWrap) videoExtendSecWrap.hidden = !vis.showExtendSeconds;
          if (videoExtendSegWrap) videoExtendSegWrap.hidden = !vis.showExtendSegments;
          if (videoUpscaleWrap) videoUpscaleWrap.hidden = !vis.showUpscaleScale;
          if (videoTargetFpsWrap) videoTargetFpsWrap.hidden = !vis.showTargetFps;
          if (videoAudioWrap) videoAudioWrap.hidden = !vis.showWithAudio;
        }
      }
      const parameters = settings.parameters ?? null;
      const selectedNodes = getSelection?.() ?? [];
      const curSelSig = selectedNodes.map((n) => `${n.id}:${n.textRole ?? ''}:${n.assetId ?? ''}:${n.text?.length ?? 0}`).join('|');
      const needsFullRebuild = workflowModel !== selected || displayedParameters !== parameters;
      if (needsFullRebuild && !workflow.contains(composing) && !workflow.contains(document.activeElement)) {
        const ctx = { text, selectedNodes, assetsById: getAssets?.() ?? assets };
        try { renderWorkflowParameters(workflow, selected, parameters, ctx); }
        catch { renderWorkflowParameters(workflow, selected, null, ctx); setError(text('invalidNodeParameter')); }
        workflowModel = selected;
        displayedParameters = parameters;
        selectionSignature = curSelSig;
        setEditable(true);
      } else if (isWf && workflowModel === selected && curSelSig !== selectionSignature) {
        updateWorkflowSlotPreview(workflow, selected, { text, selectedNodes, assetsById: getAssets?.() ?? assets });
        selectionSignature = curSelSig;
      }
      syncCountSplitPreview(current);
    }

    function syncMultiViewGenPanel(mvGen) {
      const validViews = viewsForMode();
      const selectedSet = new Set(mvGen?.views ?? []);
      if (!mvGenRendered) {
        mvGenRendered = true;
        mvGenCheckboxes.clear();
        const chips = validViews.map((viewKey) => {
          const lbl = document.createElement('label');
          lbl.className = 'check-label';
          const cb = document.createElement('input');
          cb.type = 'checkbox';
          cb.dataset.mvGenView = viewKey;
          cb.checked = selectedSet.has(viewKey);
          cb.addEventListener('change', () => {
            const latest = getNode(id)?.multiViewGen ?? defaultMultiViewGenData();
            const allowed = viewsForMode();
            const nextSet = new Set(latest.views ?? []);
            if (cb.checked) nextSet.add(viewKey);
            else nextSet.delete(viewKey);
            const views = allowed.filter((v) => nextSet.has(v));
            apply({ multiViewGen: { ...latest, mode: 'mode2', views } }, cb);
          });
          const span = document.createElement('span');
          span.textContent = text(`mvSlot_${viewKey}`);
          lbl.append(cb, span);
          mvGenCheckboxes.set(viewKey, cb);
          return lbl;
        });
        mvGenViews.replaceChildren(...chips);
        setEditable(true);
      } else {
        for (const [viewKey, cb] of mvGenCheckboxes) {
          cb.checked = selectedSet.has(viewKey);
        }
      }
    }

    function ensureMultiViewGrid() {
      if (mvRendered) return;
      mvRendered = true;
      mvNet.dataset.mode = 'mode2';
      mvSlotViews.clear();
      const layout = layoutForMode();
      const cells = layout.map(({ view: viewKey, col, row }) => {
        const slotEl = document.createElement('div');
        slotEl.className = 'mv-net-slot';
        slotEl.dataset.mvNodeId = id;
        slotEl.dataset.mvView = viewKey;
        slotEl.style.gridColumn = String(col);
        slotEl.style.gridRow = String(row);

        const img = document.createElement('img');
        img.className = 'mv-slot-img';
        img.alt = text(`mvSlot_${viewKey}`);
        img.crossOrigin = 'anonymous';
        img.decoding = 'async';
        img.draggable = false;
        img.hidden = true;

        const placeholder = document.createElement('span');
        placeholder.className = 'mv-slot-placeholder';
        placeholder.textContent = text('mvDropHint');

        const statusEl = document.createElement('span');
        statusEl.className = 'mv-slot-status';
        statusEl.textContent = text('mvSlotGenerating');
        statusEl.hidden = true;

        const labelEl = document.createElement('span');
        labelEl.className = 'mv-slot-label';
        labelEl.textContent = text(`mvSlot_${viewKey}`);

        const clearBtn = document.createElement('button');
        clearBtn.type = 'button';
        clearBtn.className = 'mv-slot-clear';
        clearBtn.textContent = '×';
        clearBtn.title = text('mvClearSlot');
        clearBtn.setAttribute('aria-label', text('mvClearSlot'));
        clearBtn.hidden = true;
        clearBtn.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
        clearBtn.addEventListener('click', (event) => {
          event.preventDefault();
          event.stopPropagation();
          onClearMultiViewSlot?.(id, viewKey);
        });

        let slotDragDepth = 0;
        slotEl.addEventListener('dragenter', (event) => {
          if (!canEdit()) return;
          const types = [...(event.dataTransfer?.types ?? [])];
          if (!types.includes('application/x-apeiform-asset') && !types.includes('Files')) return;
          event.preventDefault();
          event.stopPropagation();
          slotDragDepth += 1;
          slotEl.dataset.dropHover = 'true';
        });
        slotEl.addEventListener('dragover', (event) => {
          if (!canEdit()) return;
          const types = [...(event.dataTransfer?.types ?? [])];
          if (!types.includes('application/x-apeiform-asset') && !types.includes('Files')) return;
          event.preventDefault();
          event.stopPropagation();
          if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
          slotEl.dataset.dropHover = 'true';
        });
        slotEl.addEventListener('dragleave', (event) => {
          slotDragDepth = Math.max(0, slotDragDepth - 1);
          if (slotDragDepth === 0 || (event.relatedTarget && !slotEl.contains(event.relatedTarget))) {
            slotDragDepth = 0;
            delete slotEl.dataset.dropHover;
          }
        });
        slotEl.addEventListener('drop', (event) => {
          slotDragDepth = 0;
          delete slotEl.dataset.dropHover;
          if (!canEdit()) return;
          const assetId = event.dataTransfer?.getData('application/x-apeiform-asset');
          const files = [...(event.dataTransfer?.files ?? [])];
          if (!assetId && !files.length) return;
          event.preventDefault();
          event.stopPropagation();
          if (assetId) onAssignMultiViewSlot?.(id, viewKey, assetId);
          else if (files.length) onDropFileToMultiViewSlot?.(id, viewKey, files);
        });

        slotEl.append(img, placeholder, statusEl, labelEl, clearBtn);
        mvSlotViews.set(viewKey, { el: slotEl, img, placeholder, statusEl, labelEl, clearBtn, renderedUrl: null });
        return slotEl;
      });
      mvNet.replaceChildren(...cells);
      setEditable(true);
    }

    function syncMultiViewNode(node, assetMap) {
      const mv = normalizeMultiViewData(node.multiView);
      ensureMultiViewGrid();
      const slotMap = new Map(mv.slots.map((s) => [s.view, s]));
      const activeTasks = new Set();
      for (const task of getTasks?.() ?? []) {
        if (!['queued', 'waiting', 'running'].includes(task.status)) continue;
        for (const out of task.outputs ?? []) {
          if (out.targetNodeId === id && out.targetSlot) activeTasks.add(out.targetSlot);
        }
      }
      let filledCount = 0;
      for (const viewKey of viewsForMode()) {
        const slotView = mvSlotViews.get(viewKey);
        if (!slotView) continue;
        const slotData = slotMap.get(viewKey);
        const info = slotData?.assetId ? assetMap.get(slotData.assetId) : null;
        const hasImg = !!slotData?.assetId && !!info && !info.missing;
        if (slotData?.assetId) filledCount++;
        const nextUrl = hasImg
          ? `https://media.apeiform.local.invalid/${info.assetId}${info.sha256 ? `?v=${encodeURIComponent(info.sha256)}` : ''}`
          : null;
        if (slotView.renderedUrl !== nextUrl) {
          slotView.renderedUrl = nextUrl;
          slotView.img.hidden = !nextUrl;
          slotView.placeholder.hidden = true;
          if (nextUrl) slotView.img.src = nextUrl;
          else slotView.img.removeAttribute('src');
        }
        slotView.el.dataset.filled = String(!!slotData?.assetId);
        slotView.clearBtn.hidden = !slotData?.assetId;
        slotView.statusEl.hidden = !activeTasks.has(viewKey);
        const slotLbl = text(`mvSlot_${viewKey}`);
        if (slotView.labelEl.textContent !== slotLbl) slotView.labelEl.textContent = slotLbl;
      }
      const total = viewsForMode().length;
      mvCountBadge.textContent = `${filledCount}/${total}`;
      return filledCount;
    }

    function syncAgentNode(node) {
      const task = normalizeAgentTaskData(node.agent);
      if (agentTaskType && agentTaskType.value !== task.taskType) agentTaskType.value = task.taskType;
      if (agentInstructions && composing !== agentInstructions && agentInstructions.value !== task.instructions) {
        agentInstructions.value = task.instructions;
      }
      const batchMode = task.taskType === 'blender_model_batch';
      const batchItems = Array.isArray(task.batchItems) ? task.batchItems : [];
      if (agentBatchHint) agentBatchHint.hidden = !batchMode;
      if (agentBatchList) {
        agentBatchList.hidden = !batchMode || batchItems.length === 0;
        if (!agentBatchList.hidden) {
          const succeeded = batchItems.filter((item) => item.status === 'succeeded').length;
          if (agentBatchSummary) agentBatchSummary.textContent = `${succeeded}/${batchItems.length}`;
          const signature = JSON.stringify(batchItems.map((item) => [
            item.code, item.name, item.status, item.attempts, item.exportRelativePath, item.error,
          ]));
          if (agentBatchItems && agentBatchItems.dataset.signature !== signature) {
            agentBatchItems.dataset.signature = signature;
            const rows = batchItems.map((item) => {
              const row = document.createElement('div');
              row.className = 'agent-batch-row';
              row.dataset.status = item.status;
              row.setAttribute('role', 'listitem');
              row.title = item.exportRelativePath || item.error || '';
              const code = document.createElement('span');
              code.className = 'agent-batch-code';
              code.textContent = item.code;
              const name = document.createElement('span');
              name.className = 'agent-batch-name';
              name.textContent = item.name;
              const state = document.createElement('span');
              state.className = 'agent-batch-state';
              const statusKey = `agentBatch${item.status.charAt(0).toUpperCase()}${item.status.slice(1)}`;
              state.textContent = text(statusKey);
              const attempts = document.createElement('span');
              attempts.className = 'agent-batch-attempts';
              attempts.textContent = item.attempts > 0 ? text('agentBatchAttempts').replace('{count}', String(item.attempts)) : '';
              row.append(code, name, state, attempts);
              return row;
            });
            agentBatchItems.replaceChildren(...rows);
          }
        }
      }

      const allChannels = getAgentChannels?.() ?? [];
      // Requirement 6: strictly show ONLY added AND enabled local Agent channels in Agent nodes; unadded/disabled never appear.
      const enabledChannels = allChannels.filter((channel) => channel.added && channel.enabled);
      const currentChannelId = getCurrentAgentChannel?.() ?? '';
      const currentChannel = enabledChannels.find((channel) => channel.id === currentChannelId) ?? enabledChannels[0] ?? null;
      const hasSavedEnabled = Boolean(task.channelId && enabledChannels.some((c) => c.id === task.channelId));
      const selectedChannelId = hasSavedEnabled ? task.channelId : '__follow__';
      const channelItems = enabledChannels.length > 0
        ? [
          {
            id: '__follow__',
            label: `${text('agentFollowSession')}${currentChannel ? `（${currentChannel.displayName}）` : ''}`,
            disabled: false,
          },
          ...enabledChannels.map((channel) => ({
            id: channel.id,
            label: channel.displayName || channel.id,
            disabled: false,
          })),
        ]
        : [{ id: '__follow__', label: text('agentNoProviders'), disabled: true }];
      const channelSignature = JSON.stringify(channelItems);
      if (agentChannel && agentChannel.dataset.optionsSignature !== channelSignature) {
        agentChannel.replaceChildren(...channelItems.map((item) => {
          const option = new Option(item.label, item.id);
          option.disabled = item.disabled;
          return option;
        }));
        agentChannel.dataset.optionsSignature = channelSignature;
      }
      if (agentChannel && agentChannel.value !== selectedChannelId) {
        agentChannel.value = selectedChannelId;
      }

      const selectedChannel = selectedChannelId === '__follow__'
        ? currentChannel
        : enabledChannels.find((channel) => channel.id === selectedChannelId) ?? null;
      const availability = channelNodeAvailability(selectedChannel);
      const models = (Array.isArray(selectedChannel?.models) ? selectedChannel.models : [])
        .filter((m) => Boolean(m) && m.lastVerifiedOk !== false
          && (m.verified !== false || m.lastVerifiedOk === true || m.userConfirmed === true || m.isUserAdded === true));
      const currentModelId = getCurrentAgentModel?.() ?? '';
      const hasSavedModel = Boolean(task.modelId && models.some((m) => m.modelId === task.modelId));
      const selectedModelId = hasSavedModel ? task.modelId : '__follow__';
      const modelItems = [
        {
          id: '__follow__',
          label: `${text('agentFollowSession')}${currentModelId ? `（${currentModelId}）` : ''}`,
          disabled: false,
        },
        ...models.map((model) => ({
          id: model.modelId,
          label: model.displayName || model.modelId,
          disabled: false,
        })),
      ];
      const modelSignature = JSON.stringify(modelItems);
      if (agentModel && agentModel.dataset.optionsSignature !== modelSignature) {
        agentModel.replaceChildren(...modelItems.map((item) => {
          const option = new Option(item.label, item.id);
          option.disabled = item.disabled;
          return option;
        }));
        agentModel.dataset.optionsSignature = modelSignature;
      }
      if (agentModel && agentModel.value !== selectedModelId) agentModel.value = selectedModelId;

      // Reasoning effort tier selector wired directly from the selected model's configured reasoningEfforts
      const effectiveModelObj = (selectedModelId !== '__follow__'
        ? models.find((m) => m.modelId === selectedModelId)
        : (models.find((m) => m.modelId === currentModelId)
          ?? models.find((m) => m.modelId === selectedChannel?.defaultModelId)
          ?? models[0])) ?? null;
      const efforts = selectedChannel?.modelParamCapabilities?.supportsReasoningEffort && Array.isArray(effectiveModelObj?.reasoningEfforts)
        ? effectiveModelObj.reasoningEfforts
        : [];
      if (agentEffortWrap && agentEffort) {
        agentEffortWrap.hidden = efforts.length === 0;
        if (efforts.length > 0) {
          const effortItems = [['', `${text('paramDefault')}${effectiveModelObj?.defaultReasoningEffort ? ` (${effectiveModelObj.defaultReasoningEffort})` : ''}`], ...efforts.map((tier) => [tier, tier])];
          const chosenEffort = efforts.includes(task.reasoningEffort) ? task.reasoningEffort : '';
          setOptions(agentEffort, effortItems, chosenEffort);
        }
      }

      const running = task.status === 'running';
      const hasModel = !models.length || Boolean(task.modelId || currentModelId || models[0]?.modelId);
      if (agentRunBtn) {
        agentRunBtn.disabled = !canEdit() || running || !availability.available || !hasModel || !AGENT_TASK_TYPES.includes(task.taskType);
        agentRunBtn.textContent = running ? text('agentTaskRunningBtn') : text('agentRunTask');
        agentRunBtn.setAttribute('aria-busy', String(running));
      }
      if (agentStopBtn) {
        agentStopBtn.hidden = !running;
        agentStopBtn.disabled = !canEdit() || !running;
        agentStopBtn.textContent = text('agentStopTask');
      }
      if (agentStatus) {
        agentStatus.dataset.status = task.status;
        agentStatus.textContent = text(`agentNodeStatus_${task.status}`);
        agentStatus.title = availability.available ? '' : availability.reason;
      }
      const progress = running ? Math.max(5, task.progress || 10) : task.progress;
      if (agentProgress) agentProgress.value = progress;
      const progressText = running
        ? `${progress}% · ${availability.available ? (selectedChannel?.displayName || '') : availability.reason}`
        : availability.available ? '' : availability.reason;
      if (agentProgressText) {
        agentProgressText.textContent = progressText;
      }
      if (agentProgressWrap) agentProgressWrap.hidden = task.status === 'idle' && !progressText;
      if (agentSummary) {
        agentSummary.textContent = task.summary || '';
        agentSummary.hidden = !task.summary;
      }
      if (agentError) {
        agentError.textContent = task.error || '';
        agentError.hidden = !task.error;
      }
      card.dataset.agentStatus = task.status;
    }

    function syncAgentResult(node, assetMap) {
      const result = node.agentResult;
      if (!result) return;
      const preview = result.previewAssetId ? assetMap.get(result.previewAssetId) : null;
      const resultAsset = node.assetId ? assetMap.get(node.assetId) : null;
      const hasModelViewport = !!resultAsset && !resultAsset.missing && resultAsset.kind === 'model';
      const previewUrl = preview && !preview.missing && !hasModelViewport
        ? buildMediaUrl(preview.assetId, preview.sha256)
        : null;
      if (agentResultPreview) {
        agentResultPreview.hidden = !previewUrl;
        if (previewUrl) agentResultPreview.src = previewUrl;
        else agentResultPreview.removeAttribute('src');
      }
      if (agentResultMetrics) {
        const dims = result.measuredLength != null && result.measuredWidth != null && result.measuredHeight != null
          ? `${Number(result.measuredLength).toFixed(2)} × ${Number(result.measuredWidth).toFixed(2)} × ${Number(result.measuredHeight).toFixed(2)} m`
          : '';
        agentResultMetrics.textContent = [
          text(`agentTask_${result.taskType}`),
          dims,
          preview ? text('agentResultPreviewReady') : '',
        ].filter(Boolean).join(' · ');
      }
      if (agentResultPath) {
        const exportLines = [];
        if (result.glbRelativePath) exportLines.push(`GLB · ${result.glbRelativePath}`);
        else if (result.exportRelativePath) exportLines.push(`GLB · ${result.exportRelativePath}`);
        if (result.fbxRelativePath) exportLines.push(`FBX · ${result.fbxRelativePath}`);
        if (result.blendRelativePath) exportLines.push(`BLEND · ${result.blendRelativePath}`);
        agentResultPath.textContent = exportLines.join('\n');
        agentResultPath.hidden = !exportLines.length;
      }
      if (agentResultSummary) {
        agentResultSummary.textContent = result.summary || '';
        agentResultSummary.hidden = !result.summary;
      }
    }

    function sync(node, assetMap, force) {
      if (!force && node === current && assets === assetMap && !getTasks) return;
      current = node;
      assets = assetMap;
      const info = assets.get(node.assetId);
      const mediaKind = previewNode ? (info?.kind ?? (node.kind === 'task-output' ? (node.category || 'image') : null)) : null;
      const caption = generatorNode
        ? text(node.multiViewGen ? 'generator-multiview' : `generator-${node.generator.category}`)
        : previewNode
          ? mediaCaption(mediaKind, `node-${node.kind}`)
          : text(`node-${node.kind}`);
      card.dataset.mediaKind = mediaKind ?? '';
      kind.title = caption;
      if (kind.textContent !== caption) kind.textContent = caption;
      card.setAttribute('aria-label', caption);
      if (!renaming && title.value.trim() !== (node.title ?? '')) title.value = node.title ?? '';
      const outputKind = mediaKind ?? 'image';
      const defaultTitle = node.kind === 'task-output'
        ? `${text(`kind${outputKind[0].toUpperCase()}${outputKind.slice(1)}`)}${node.outputIndex != null ? ` ${node.outputIndex + 1}` : ''}`
        : info?.name || caption;
      title.placeholder = defaultTitle;
      updateTitleDisplay();
      let mvFilled = 0;
      if (multiviewNode) mvFilled = syncMultiViewNode(node, assetMap);
      if (keyframeNode && kfFields) {
        let filled = 0;
        const kf = node.keyframes ?? { firstAssetId: null, lastAssetId: null };
        for (const [slotKey, mappingKey] of [['first', 'firstAssetId'], ['last', 'lastAssetId']]) {
          const slotUi = kfSlotMap[slotKey];
          const assetId = kf[mappingKey] ?? null;
          const slotAsset = assetId ? assetMap.get(assetId) : null;
          if (slotAsset && !slotAsset.missing) {
            filled++;
            const nextSrc = buildMediaUrl(assetId, slotAsset.sha256);
            if (slotUi.img.getAttribute('src') !== nextSrc) slotUi.img.src = nextSrc;
            slotUi.img.hidden = false;
            slotUi.placeholder.hidden = true;
            slotUi.clearBtn.hidden = false;
            slotUi.el.dataset.filled = 'true';
          } else {
            slotUi.img.hidden = true;
            slotUi.img.removeAttribute('src');
            slotUi.placeholder.hidden = false;
            slotUi.clearBtn.hidden = !assetId;
            slotUi.el.dataset.filled = 'false';
          }
          slotUi.el.dataset.kfNodeId = id;
          slotUi.el.dataset.kfSlot = slotKey;
        }
        if (kfCountBadge) kfCountBadge.textContent = `${filled}/2`;
      }
      currentTask = previewNode ? resolveSourceTask(node) : null;
      if (historyBtn) historyBtn.hidden = multiviewNode ? mvFilled === 0 : !currentTask;
      if (imageToolbar) imageToolbar.hidden = !(previewNode && !!info && !info.missing && (info.kind === 'image' || info.kind === 'mask'));
      if (modelToolbar) modelToolbar.hidden = !(previewNode && !!info && !info.missing && info.kind === 'model');
      if (videoToolbar) videoToolbar.hidden = !(previewNode && !!info && !info.missing && info.kind === 'video');
      if (audioToolbar) audioToolbar.hidden = !(previewNode && !!info && !info.missing && info.kind === 'audio');
      if (resizeHandle) resizeHandle.hidden = initialNode.kind === 'group';
      if (textNode) {
        const roleVal = node.textRole ?? 'normal';
        if (textRole.value !== roleVal) textRole.value = roleVal;
        textRole.dataset.role = roleVal;
      }
      if (prompt.isConnected && composing !== prompt && prompt.value !== (node.text ?? '')) prompt.value = node.text ?? '';
      if (assetNode) {
        setOptions(assetSelect, [['', text('chooseProjectAsset')], ...[...assets.values()].map((asset) => [asset.assetId, asset.name])], node.assetId ?? '');
        assetHint.hidden = assets.size > 0;
      }
      if (generatorNode) syncGenerator(node.generator);
      if (agentNode && agentFields) syncAgentNode(node);
      if (hasAgentResult) syncAgentResult(node, assetMap);
      updateSummary(node, info, mediaKind, caption);
      if (manifestNode && manifestFields) {
        const mfId = node.manifest?.manifestId ?? null;
        const ov = mfId ? getManifestOverview?.(mfId) : null;
        const total = ov?.totalItems ?? ov?.items?.length ?? 0;
        const cats = ov?.categoryCounts ?? { A: 0, B: 0, M: 0 };
        const stCounts = ov?.statusCounts ?? {};
        const pendingCount = ov?.pendingApprovalCount ?? 0;
        if (manifestTotal) manifestTotal.textContent = text('manifestItemCount').replace('{count}', String(total));
        if (manifestCats) manifestCats.textContent = `A:${cats.A ?? 0} · B:${cats.B ?? 0} · M:${cats.M ?? 0}`;
        if (legacyNode) {
          if (manifestPending) manifestPending.hidden = true;
          if (manifestPreview) manifestPreview.hidden = true;
          if (manifestOpenBtn) manifestOpenBtn.hidden = true;
          if (manifestDist) {
            const note = document.createElement('span');
            note.className = 'subtle';
            note.textContent = text('legacyManifestDataOnly');
            manifestDist.replaceChildren(note);
          }
        } else {
          if (manifestPending) {
            manifestPending.hidden = pendingCount <= 0;
            manifestPending.textContent = text('manifestPendingBadge').replace('{count}', String(pendingCount));
          }
          if (manifestDist) {
            const distGroups = [
              ['planned', (stCounts.planned ?? 0) + (stCounts.concept ?? 0) + (stCounts.orthographic ?? 0), 'manifestSt_planned'],
              ['active', (stCounts.generating ?? 0) + (stCounts.modeling ?? 0), 'manifestSt_generating'],
              ['review', stCounts.review ?? 0, 'manifestSt_review'],
              ['approved', stCounts.approved ?? 0, 'manifestSt_approved'],
              ['assembled', (stCounts.assembled ?? 0) + (stCounts.exported ?? 0), 'manifestSt_assembled'],
            ];
            const chips = distGroups.filter(([, n]) => n > 0).map(([cls, n, key]) => {
              const sp = document.createElement('span');
              sp.className = 'mf-stat-chip';
              sp.dataset.tone = cls;
              sp.textContent = `${text(key)} ${n}`;
              return sp;
            });
            if (!chips.length) {
              const empty = document.createElement('span');
              empty.className = 'subtle';
              empty.textContent = mfId ? text('manifestCardEmpty') : text('manifestUnboundHint');
              chips.push(empty);
            }
            manifestDist.replaceChildren(...chips);
          }
          if (manifestPreview) {
            const previewItems = Array.isArray(ov?.items) ? ov.items.slice(0, 4) : [];
            manifestPreview.hidden = previewItems.length === 0;
            const rows = previewItems.map((item) => {
              const row = document.createElement('div');
              row.className = 'mf-preview-row';
              const codeEl = document.createElement('span');
              codeEl.className = 'mf-code-pill';
              codeEl.dataset.cat = item.category;
              codeEl.textContent = item.code;
              const nameEl = document.createElement('span');
              nameEl.className = 'mf-preview-name';
              nameEl.textContent = item.name;
              const stEl = document.createElement('span');
              stEl.className = 'mf-status-pill';
              stEl.dataset.status = item.pendingApproval ? 'review' : item.status;
              stEl.textContent = item.pendingApproval ? text('manifestAgentPendingShort') : text(`manifestSt_${item.status}`);
              row.append(codeEl, nameEl, stEl);
              return row;
            });
            manifestPreview.replaceChildren(...rows);
          }
          if (manifestOpenBtn) {
            manifestOpenBtn.textContent = mfId ? text('manifestOpenEditor') : text('manifestCreateAndOpen');
          }
        }
      }
      if (stageNode && stageFields) {
        const st = node.stage ?? { stageType: 'reference', status: 'pending', manifestId: null, notes: '' };
        if (stageTypeSelect && stageTypeSelect.value !== st.stageType) stageTypeSelect.value = st.stageType;
        if (stageStatusSelect && stageStatusSelect.value !== st.status) stageStatusSelect.value = st.status;
        if (stageStatusPill) {
          stageStatusPill.dataset.stageStatus = st.status;
          stageStatusPill.textContent = text(`stageStatus_${st.status}`);
        }
        if (stageNotes && composing !== stageNotes && stageNotes.value !== (st.notes ?? '')) {
          stageNotes.value = st.notes ?? '';
        }
        card.dataset.workflowStatus = st.status;

        const isModelingStage = st.stageType === 'asset_production';
        if (blenderPanel) {
          blenderPanel.hidden = legacyNode || !isModelingStage;
          if (isModelingStage) {
            const ov = st.manifestId ? getManifestOverview?.(st.manifestId) : null;
            const mfItems = Array.isArray(ov?.items) ? ov.items : [];
            const itemOpts = mfItems.length
              ? mfItems.map((it) => [it.itemId, `${it.code} · ${it.name}`])
              : [['', text('blenderNoManifestItems')]];
            const prevSelected = blenderItemSelect?.value || '';
            const nextSelected = mfItems.some((it) => it.itemId === prevSelected) ? prevSelected : (mfItems[0]?.itemId ?? '');
            if (blenderItemSelect) setOptions(blenderItemSelect, itemOpts, nextSelected);
            if (blenderRunBtn) {
              blenderRunBtn.disabled = !canEdit() || blenderRunning || mfItems.length === 0;
              blenderRunBtn.textContent = blenderRunning ? text('blenderRunningBtn') : text('blenderRunBtn');
            }

            const stageTasks = getBlenderTasksForStage?.(node.id, st.manifestId) ?? [];
            const latestTask = stageTasks[0] ?? null;
            if (blenderStatusPill) {
              if (latestTask) {
                blenderStatusPill.hidden = false;
                blenderStatusPill.dataset.status = latestTask.status === 'succeeded'
                  ? 'ready'
                  : (latestTask.status === 'failed' || latestTask.status === 'rollback_failed' ? 'error' : 'warning');
                blenderStatusPill.textContent = text(
                  latestTask.status === 'succeeded' ? 'blenderStatusSucceeded'
                    : latestTask.status === 'rollback_failed' ? 'blenderStatusRollbackFailed'
                      : latestTask.status === 'cancelled' ? 'blenderStatusCancelled'
                        : latestTask.status === 'failed' ? 'blenderStatusFailed'
                          : 'blenderStatusRunning');
              } else {
                blenderStatusPill.hidden = true;
              }
            }
            if (blenderResultBox) {
              blenderResultBox.hidden = !latestTask;
              if (latestTask) {
                const prevAsset = latestTask.previewAssetId ? assets?.get(latestTask.previewAssetId) : null;
                const nextPrevUrl = prevAsset && !prevAsset.missing
                  ? buildMediaUrl(prevAsset.assetId, prevAsset.sha256)
                  : null;
                if (blenderPreviewImg && nextPrevUrl !== blenderPreviewUrl) {
                  blenderPreviewUrl = nextPrevUrl;
                  blenderPreviewImg.hidden = !nextPrevUrl;
                  if (nextPrevUrl) blenderPreviewImg.src = nextPrevUrl;
                  else blenderPreviewImg.removeAttribute('src');
                }
                if (blenderMetricsEl) {
                  if (latestTask.status === 'succeeded') {
                    const dimOkMark = latestTask.dimensionsWithinTolerance ? '✓' : '!';
                    const pivOkMark = latestTask.pivotVerified ? '✓' : '!';
                    const dimStr = latestTask.measuredLength != null
                      ? `${Number(latestTask.measuredLength).toFixed(2)}×${Number(latestTask.measuredWidth).toFixed(2)}×${Number(latestTask.measuredHeight).toFixed(2)}m ${dimOkMark}`
                      : '';
                    const backupStr = latestTask.backupRelativePath ? ' · Backup ✓' : '';
                    blenderMetricsEl.dataset.tone = latestTask.dimensionsWithinTolerance && latestTask.pivotVerified ? 'ok' : 'warning';
                    blenderMetricsEl.textContent = `${latestTask.itemCode} · ${dimStr} · Pivot ${pivOkMark} · ${latestTask.triangleCount ?? 0} tris${backupStr}`;
                  } else {
                    blenderMetricsEl.dataset.tone = 'error';
                    blenderMetricsEl.textContent = latestTask.errorMessage || latestTask.status;
                  }
                }
                if (blenderExportPathEl) {
                  blenderExportPathEl.textContent = latestTask.exportRelativePath || latestTask.blendRelativePath || '';
                }
              }
            }
          }
        }
      }
      if (gateNode && gateFields && !legacyNode) {
        const gt = node.gate ?? { gateCode: 'G4', status: 'pending', manifestId: null, notes: '', lastDecidedAt: null, lastDecidedBy: null };
        if (gateCodeSelect && gateCodeSelect.value !== gt.gateCode) gateCodeSelect.value = gt.gateCode;
        if (gateStatusPill) {
          gateStatusPill.dataset.gateStatus = gt.status;
          gateStatusPill.textContent = text(`gateStatus_${gt.status}`);
        }
        if (gateLastMeta) {
          if (gt.lastDecidedAt) {
            const stamp = new Date(gt.lastDecidedAt).toLocaleString();
            gateLastMeta.textContent = `${text('gateLastDecided')}: ${stamp}`;
            gateLastMeta.hidden = false;
          } else {
            gateLastMeta.hidden = true;
          }
        }
        if (gateNotes && composing !== gateNotes && gateNotes.value !== (gt.notes ?? '')) {
          gateNotes.value = gt.notes ?? '';
        }
        card.dataset.workflowStatus = gt.status;
      }
      const problem = info?.missing ? text('missing') : info?.changedOnDisk ? text('changed') : '';
      const status = node.outputStatus ?? node.taskStatus ?? '';
      const warningStatus = status === 'partial' || status === 'partial-success' || status === 'unknown';
      if (status) card.dataset.status = status;
      else delete card.dataset.status;
      if (problem || (node.error && !warningStatus)) card.dataset.hasError = 'true';
      else delete card.dataset.hasError;
      const state = node.kind === 'task-output' && status ? text(`status-${status}`) : '';
      const failureText = node.error ?? currentTask?.error ?? '';
      const fullDetail = [state, problem, failureText].filter(Boolean).join(' · ');
      const failed = ['failed', 'blocked', 'cancelled', 'interrupted'].includes(status);
      const detail = failed
        ? (failureText ? friendlyFailure(failureText) : text('failedReasonUnknown'))
        : [state, problem, failureText].filter(Boolean).join(' · ');
      if (details.textContent !== detail) details.textContent = detail;
      details.hidden = !detail;
      details.title = fullDetail || detail;
      if (detailFull) {
        const detailFullText = initialNode.kind === 'task-output' && failed
          ? fullDetail
          : (nodeMetadata(node, info, currentTask, caption) || fullDetail);
        if (detailFull.textContent !== detailFullText) detailFull.textContent = detailFullText;
        detailFull.hidden = !detailFullText;
        detailFull.title = detailFullText;
      }
      const basePreviewUrl = previewNode && node.assetId && !info?.missing
        ? `https://media.apeiform.local.invalid/${node.assetId}${info?.sha256 ? `?v=${encodeURIComponent(info.sha256)}` : ''}` : null;
      const url = basePreviewUrl && ['image', 'mask'].includes(mediaKind) ? basePreviewUrl : null;
      if (url !== mediaUrl) {
        mediaUrl = url;
        media.hidden = !url;
        if (url) media.src = url;
        else media.removeAttribute('src');
      }
      const nextVideoUrl = basePreviewUrl && mediaKind === 'video' ? basePreviewUrl : null;
      if (previewNode && videoBox?.isConnected && nextVideoUrl !== videoUrl) {
        videoUrl = nextVideoUrl;
        videoUsingProxy = false;
        videoActivated = false;
        videoBox.hidden = !nextVideoUrl;
        if (videoBadge) videoBadge.hidden = true;
        try { videoEl.pause(); } catch {}
        videoEl.removeAttribute('src');
        videoEl.load();
        videoEl.hidden = true;
        if (nextVideoUrl) {
          const nextPoster = buildMediaUrl(node.assetId, info?.sha256, { poster: true });
          if (nextPoster !== videoPosterUrl) {
            videoPosterUrl = nextPoster;
            videoPoster.src = nextPoster;
          }
          videoPoster.hidden = false;
          if (videoPlayOverlay) videoPlayOverlay.hidden = false;
          if (videoPlayBtn) videoPlayBtn.textContent = '▶';
          if (videoTime) videoTime.textContent = '00:00';
          if (videoSeek) videoSeek.value = '0';
        } else {
          videoPosterUrl = null;
          videoPoster.removeAttribute('src');
          videoPoster.hidden = true;
          if (videoPlayOverlay) videoPlayOverlay.hidden = true;
        }
      }
      const nextAudioUrl = basePreviewUrl && mediaKind === 'audio' ? basePreviewUrl : null;
      if (previewNode && audioBox?.isConnected && nextAudioUrl !== audioUrl) {
        audioUrl = nextAudioUrl;
        audioBox.hidden = !nextAudioUrl;
        try { audioEl.pause(); } catch {}
        audioEl.removeAttribute('src');
        audioEl.load();
        if (nextAudioUrl && info) {
          if (audioPlayBtn) audioPlayBtn.textContent = '▶';
          if (audioTime) audioTime.textContent = '00:00';
          if (audioSeek) audioSeek.value = '0';
          const nextWaveKey = `${info.assetId}:${info.sha256 ?? ''}`;
          if (nextWaveKey !== audioWaveKey) {
            audioWaveKey = nextWaveKey;
            audioPeaks = null;
            paintMiniWave(audioWave, null, 0);
            void onInspectAudioWave?.(info.assetId, info.sha256).then((peaks) => {
              if (audioWaveKey === nextWaveKey && Array.isArray(peaks)) {
                audioPeaks = peaks;
                paintMiniWave(audioWave, audioPeaks, 0);
              }
            });
          }
        } else {
          audioWaveKey = null;
          audioPeaks = null;
        }
      }
      if (previewNode && modelViewportEl.isConnected) {
        const isModel = mediaKind === 'model' && !!info && !info.missing;
        modelViewportEl.hidden = !isModel;
        const nextModelKey = isModel ? `${info.assetId}:${info.sha256}` : null;
        if (nextModelKey !== modelKey) {
          modelViewHandle?.destroy();
          modelViewHandle = isModel && modelViewport ? modelViewport.mountCardViewport(modelViewportEl, info) : null;
          modelKey = nextModelKey;
        }
      }
    }

    function apply(patch, control) {
      if (canEdit()) updateNode(id, patch, document.activeElement === control ? focusEdit : null);
    }

    function updateGenerator(patch, control) {
      const settings = getNode(id)?.generator;
      if (!settings) return;
      if (Object.entries(patch).some(([key, value]) => settings[key] !== value)) apply({ generator: { ...settings, ...patch } }, control);
    }

    function beginRename() {
      if (!canEdit() || legacyNode) return;
      renaming = true;
      titleBeforeRename = current?.title ?? null;
      title.value = current?.title ?? '';
      updateTitleDisplay();
      title.focus({ preventScroll: true });
      title.select();
    }

    function endRename(commitChange) {
      if (!renaming) return;
      renaming = false;
      if (!commitChange) {
        title.value = titleBeforeRename ?? '';
        apply({ title: titleBeforeRename }, title);
      } else {
        apply({ title: title.value.trim() || null }, title);
      }
      updateTitleDisplay();
    }

    function collectImageParameters() {
      const next = {};
      if (aspectRatio.value) next.aspectRatio = aspectRatio.value;
      const sizeVal = sizeSelect.value === '__custom__' ? sizeCustom.value.trim() : sizeSelect.value;
      if (sizeVal) next.size = sizeVal;
      if (outputFormat.value) next.outputFormat = outputFormat.value;
      if (quality.value) next.quality = quality.value;
      const seedRaw = seedInput.value.trim();
      if (seedRaw !== '') {
        const parsedSeed = Number(seedRaw);
        if (!Number.isInteger(parsedSeed) || parsedSeed < 0 || parsedSeed > 2147483647) {
          setError(text('invalidNodeSeed'));
          return undefined;
        }
        next.seed = parsedSeed;
      }
      if (watermarkSelect.value === 'true') next.watermark = true;
      else if (watermarkSelect.value === 'false') next.watermark = false;
      setError();
      return Object.keys(next).length ? JSON.stringify(next) : null;
    }

    function applyImageParameters(control) {
      if (!canEdit()) return;
      const parameters = collectImageParameters();
      if (parameters === undefined) return;
      updateGenerator({ parameters }, control);
    }

    function applyModelParameters(control) {
      if (!canEdit()) return;
      const latestSettings = getNode(id)?.generator;
      const caps = currentModelCaps(latestSettings);
      const uiTask = caps.tasks.includes(modelTaskType.value) ? modelTaskType.value : (caps.tasks[0] ?? 'text_to_model');
      if (control === modelTaskType) {
        syncModelOptionControls(caps, uiTask, { targetFormat: modelFormat.value, textureSize: modelTextureSize.value,
          rigType: modelRigType.value, rigSpec: modelRigSpec.value, animation: modelAnimation.value,
          segmentGranularity: modelSegmentGranularity.value });
      }
      const vis = syncModelFieldVisibility(caps, uiTask, modelTexture.checked);
      if (!vis.multiView) modelMultiView.checked = false;

      const next = {};
      if (uiTask && uiTask !== 'text_to_model') next.taskType = uiTask;
      if (vis.multiView && modelMultiView.checked) next.multiView = true;
      if (vis.targetFormat && modelFormat.value) next.targetFormat = modelFormat.value;
      if (vis.topology && modelTopology.value) next.topology = modelTopology.value;
      if (vis.faceLimit) {
        const faces = modelFaceLimit.value.trim();
        if (faces !== '') {
          const n = Number(faces);
          if (!Number.isInteger(n) || n < 100 || n > 2000000) {
            setError(text('invalidModelFaceLimit'));
            return;
          }
          next.faceLimit = n;
        }
      }
      if (vis.texture && !modelTexture.checked) next.texture = false;
      if (vis.textureSize && modelTextureSize.value) next.textureSize = Number(modelTextureSize.value);
      if (vis.hdTexture && modelHdTexture.checked) next.hdTexture = true;
      if (vis.rigType && modelRigType.value) next.rigType = modelRigType.value;
      if (vis.rigSpec && modelRigSpec.value) next.rigSpec = modelRigSpec.value;
      if (vis.animation && modelAnimation.value) next.animation = modelAnimation.value;
      if (vis.bakeUv && !modelUvBake.checked) next.bakeUv = false;
      if (vis.stagedGeneration && modelPartStaged.checked) next.stagedGeneration = true;
      if (vis.postProcess && !modelPartPost.checked) next.postProcess = false;
      if (vis.segmentGranularity && modelSegmentGranularity.value) next.segmentGranularity = modelSegmentGranularity.value;
      if (vis.splitByConnectivity && !modelSplitConnectivity.checked) next.splitByConnectivity = false;

      setError();
      updateGenerator({ parameters: Object.keys(next).length ? JSON.stringify(next) : null }, control);
    }

    function applyVideoParameters(control) {
      if (!canEdit() || !current?.generator || current.generator.category !== 'video') return;
      const settings = current.generator;
      const profile = settings.providerId ? profiles('video').find((entry) => entry.id === settings.providerId) : null;
      const vCaps = getVideoCapabilities(profile, settings.model);
      const vis = getVisibleVideoFields(vCaps, videoTaskType.value || vCaps.defaults.taskType);
      const next = { taskType: vis.taskType };
      if (vis.showDuration && videoDuration.value) next.duration = Number(videoDuration.value);
      if (vis.showResolution && videoResolution.value) next.resolution = videoResolution.value;
      if (vis.showAspectRatio && videoAspectRatio.value) next.aspectRatio = videoAspectRatio.value;
      if (vis.showFps && videoFps.value) next.fps = Number(videoFps.value);
      if (vis.showMotionStrength && videoMotionStrength.value !== '') next.motionStrength = Math.max(0, Math.min(1, Number(videoMotionStrength.value) || 0.5));
      if (vis.showExtendDirection) next.extendDirection = videoExtendDir.value || 'forward';
      if (vis.showExtendSeconds) next.extendSeconds = Math.max(1, Math.min(30, Number(videoExtendSec.value) || 5));
      if (vis.showExtendSegments) next.extendSegments = Math.max(1, Math.min(8, Math.round(Number(videoExtendSeg.value) || 1)));
      if (vis.showUpscaleScale) next.upscaleScale = Number(videoUpscaleScale.value) || 2;
      if (vis.showTargetFps) next.targetFps = Number(videoTargetFps.value) || 60;
      if (vis.showWithAudio && videoWithAudio.checked) next.withAudio = true;
      setError();
      updateGenerator({ parameters: JSON.stringify(next) }, control);
    }

    card.addEventListener('focusin', () => { focusEdit = {}; });
    card.addEventListener('compositionstart', (event) => { composing = event.target; });
    card.addEventListener('compositionend', () => { composing = null; }, true);
    card.addEventListener('keydown', (event) => {
      if (event.key === 'Escape' && !event.isComposing && !event.defaultPrevented) {
        event.preventDefault();
        if (renaming) endRename(false);
        else onClearSelection?.();
        stage.focus({ preventScroll: true });
      }
    });
    title.addEventListener('keydown', (event) => {
      if (event.isComposing) return;
      if (event.key === 'Enter') {
        event.preventDefault();
        event.stopPropagation();
        endRename(true);
        stage.focus({ preventScroll: true });
      } else if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        endRename(false);
        stage.focus({ preventScroll: true });
      }
    });
    title.addEventListener('blur', () => {
      if (renaming && composing !== title) endRename(true);
    });
    const syncWorkflowParams = (event) => {
      if (!canEdit() || event.isComposing) return;
      try {
        displayedParameters = workflowParameters(workflow);
        setError();
        updateGenerator({ parameters: displayedParameters }, event.target);
      } catch { setError(text('invalidNodeParameter')); }
    };
    for (const eventName of ['input', 'compositionend']) {
      title.addEventListener(eventName, (event) => { if (!event.isComposing) apply({ title: title.value.trim() || null }, title); });
      prompt.addEventListener(eventName, (event) => { if (!event.isComposing) apply({ text: prompt.value }, prompt); });
      workflow.addEventListener(eventName, syncWorkflowParams);
    }
    workflow.addEventListener('change', syncWorkflowParams);
    if (textNode) {
      textRole.addEventListener('change', () => apply({ textRole: textRole.value === 'normal' ? null : textRole.value }, textRole));
    }
    if (generatorNode) {
      mvGenAll?.addEventListener('click', () => {
        const cur = getNode(id)?.multiViewGen ?? defaultMultiViewGenData();
        apply({ multiViewGen: { ...cur, mode: 'mode2', views: [...viewsForMode()] } }, mvGenAll);
      });
      mvGenNone?.addEventListener('click', () => {
        const cur = getNode(id)?.multiViewGen ?? defaultMultiViewGenData();
        apply({ multiViewGen: { ...cur, mode: 'mode2', views: [] } }, mvGenNone);
      });
      mvGenBuilding?.addEventListener('click', () => {
        const cur = getNode(id)?.multiViewGen ?? defaultMultiViewGenData();
        const allowed = viewsForMode();
        apply({ multiViewGen: { ...cur, mode: 'mode2', views: BUILDING_VIEWS.filter((view) => allowed.includes(view)) } }, mvGenBuilding);
      });
      for (const select of [aspectRatio, outputFormat, quality, watermarkSelect]) {
        select.addEventListener('change', () => applyImageParameters(select));
      }
      sizeSelect.addEventListener('change', () => {
        if (sizeSelect.value === '__custom__') {
          sizeCustom.hidden = false;
          sizeCustom.focus({ preventScroll: true });
        } else {
          sizeCustom.hidden = true;
          sizeCustom.value = '';
          applyImageParameters(sizeSelect);
        }
      });
      sizeCustom.addEventListener('input', () => applyImageParameters(sizeCustom));
      sizeCustom.addEventListener('blur', () => {
        if (sizeSelect.value === '__custom__' && !sizeCustom.value.trim()) {
          sizeSelect.value = '';
          sizeCustom.hidden = true;
          applyImageParameters(sizeSelect);
        }
      });
      seedInput.addEventListener('input', () => applyImageParameters(seedInput));
      seedInput.addEventListener('blur', () => {
        if (seedInput.value.trim() === '') return;
        const n = Number(seedInput.value.trim());
        if (!Number.isInteger(n) || n < 0 || n > 2147483647) {
          seedInput.value = '';
          applyImageParameters(seedInput);
        }
      });
      for (const ctrl of [
        modelTaskType, modelMultiView, modelFormat, modelTopology, modelTexture,
        modelTextureSize, modelHdTexture, modelRigType, modelRigSpec, modelAnimation,
        modelUvBake, modelPartStaged, modelPartPost, modelSegmentGranularity, modelSplitConnectivity,
      ]) {
        ctrl.addEventListener('change', () => applyModelParameters(ctrl));
      }
      modelFaceLimit.addEventListener('input', () => applyModelParameters(modelFaceLimit));
      for (const ctrl of [
        videoTaskType, videoDuration, videoResolution, videoAspectRatio, videoFps,
        videoExtendDir, videoUpscaleScale, videoTargetFps, videoWithAudio,
      ]) {
        ctrl?.addEventListener('change', () => applyVideoParameters(ctrl));
      }
      for (const ctrl of [videoMotionStrength, videoExtendSec, videoExtendSeg]) {
        ctrl?.addEventListener('input', () => applyVideoParameters(ctrl));
      }
    }
    assetSelect.addEventListener('change', () => {
      const assetId = assetSelect.value || null;
      const selectedAsset = assetId ? assets?.get(assetId) : null;
      apply({ assetId, ...(selectedAsset ? { assetKind: selectedAsset.kind } : {}) }, assetSelect);
    });
    assetImportBtn?.addEventListener('pointerdown', (event) => event.stopPropagation());
    assetImportBtn?.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      if (!canEdit()) return;
      onImportAssetNode?.(id, current?.assetKind || 'all');
    });
    channel.addEventListener('change', () => {
      setError();
      updateGenerator({ channel: 'provider', providerId: channel.value || null, model: null, parameters: null }, channel);
    });
    providerBalanceRefresh?.addEventListener('click', (e) => {
      e.stopPropagation();
      const settings = getNode(id)?.generator;
      if (settings?.providerId && ensureProviderBalance) {
        void ensureProviderBalance(settings.providerId, true);
      }
    });
    model.addEventListener('change', () => {
      setError();
      const settings = getNode(id)?.generator;
      const profile = settings?.providerId ? profiles(settings.category).find((entry) => entry.id === settings.providerId) : null;
      const models = profile?.models ?? [];
      const prevModel = models.find((entry) => entry.id === settings?.model);
      const nextModel = models.find((entry) => entry.id === model.value);
      const patch = { model: model.value || null };
      if (prevModel?.workflow || nextModel?.workflow) {
        patch.parameters = null;
      } else if (settings?.category === 'model' && settings?.parameters) {
        try {
          const parsed = JSON.parse(settings.parameters) || {};
          const caps = getModelCapabilities(profile, model.value);
          if (parsed.taskType && !caps.tasks.includes(parsed.taskType)) {
            delete parsed.taskType;
            delete parsed.multiView;
            patch.parameters = Object.keys(parsed).length ? JSON.stringify(parsed) : null;
          }
        } catch { }
      }
      updateGenerator(patch, model);
    });
    count.addEventListener('input', () => {
      if (count.validity.valid) { setError(); updateGenerator({ count: count.valueAsNumber }, count); }
      else setError(text('invalidNodeCount'));
    });
    count.addEventListener('blur', () => {
      if (current?.generator && !count.validity.valid) { count.value = current.generator.count; setError(); }
    });
    media.addEventListener('error', () => { media.hidden = true; });
    imageToolbar?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
    imageToolbar?.addEventListener('click', (event) => {
      const btn = event.target instanceof Element ? event.target.closest('[data-img-tool]') : null;
      if (!btn || btn.disabled) return;
      event.preventDefault();
      event.stopPropagation();
      const latest = getNode(id) ?? current;
      if (latest) onImageTool?.(btn.dataset.imgTool, latest);
    });
    modelToolbar?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
    modelToolbar?.addEventListener('click', (event) => {
      const btn = event.target instanceof Element ? event.target.closest('[data-model-tool]') : null;
      if (!btn || btn.disabled) return;
      event.preventDefault();
      event.stopPropagation();
      const latest = getNode(id) ?? current;
      if (latest) onModelTool?.(btn.dataset.modelTool, latest);
    });
    videoToolbar?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
    videoToolbar?.addEventListener('click', (event) => {
      const btn = event.target instanceof Element ? event.target.closest('[data-video-tool]') : null;
      if (!btn || btn.disabled) return;
      event.preventDefault();
      event.stopPropagation();
      const latest = getNode(id) ?? current;
      if (latest) onVideoTool?.(btn.dataset.videoTool, latest);
    });
    audioToolbar?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
    audioToolbar?.addEventListener('click', (event) => {
      const btn = event.target instanceof Element ? event.target.closest('[data-audio-tool]') : null;
      if (!btn || btn.disabled) return;
      event.preventDefault();
      event.stopPropagation();
      const latest = getNode(id) ?? current;
      if (latest) onAudioTool?.(btn.dataset.audioTool, latest);
    });
    if (keyframeNode && kfFields) {
      for (const [slotKey, slotUi] of Object.entries(kfSlotMap)) {
        slotUi.clearBtn?.addEventListener('pointerdown', (e) => { e.stopPropagation(); });
        slotUi.clearBtn?.addEventListener('click', (e) => {
          e.preventDefault();
          e.stopPropagation();
          if (canEdit()) onClearKeyframeSlot?.(id, slotKey);
        });
        slotUi.el?.addEventListener('dragover', (e) => {
          if (!canEdit()) return;
          if (e.dataTransfer?.types?.includes('application/x-apeiform-asset') || e.dataTransfer?.types?.includes('Files')) {
            e.preventDefault();
            e.stopPropagation();
            e.dataTransfer.dropEffect = 'copy';
            slotUi.el.dataset.dropHover = 'true';
          }
        });
        slotUi.el?.addEventListener('dragleave', (e) => {
          if (!slotUi.el.contains(e.relatedTarget)) delete slotUi.el.dataset.dropHover;
        });
        slotUi.el?.addEventListener('drop', (e) => {
          delete slotUi.el.dataset.dropHover;
          if (!canEdit()) return;
          e.preventDefault();
          e.stopPropagation();
          const droppedAssetId = e.dataTransfer?.getData('application/x-apeiform-asset');
          if (droppedAssetId) {
            onAssignKeyframeSlot?.(id, slotKey, droppedAssetId);
            return;
          }
          if (e.dataTransfer?.files?.length) {
            onDropFileToKeyframeSlot?.(id, slotKey, [...e.dataTransfer.files]);
          }
        });
      }
    }
    if (previewNode && videoBox) {
      const activateVideo = (autoPlay = true) => {
        if (!videoUrl) return false;
        const latestInfo = assets?.get(current?.assetId);
        const targetSrc = videoUsingProxy
          ? buildMediaUrl(current.assetId, latestInfo?.sha256, { proxy: true })
          : videoUrl;
        videoActivated = true;
        videoPoster.hidden = true;
        if (videoPlayOverlay) videoPlayOverlay.hidden = true;
        videoEl.hidden = false;
        if (videoEl.getAttribute('src') !== targetSrc) {
          videoEl.src = targetSrc;
        }
        if (autoPlay) void videoEl.play().catch(() => {});
        return true;
      };
      const releaseVideo = () => {
        videoActivated = false;
        try { videoEl.pause(); } catch {}
        videoEl.removeAttribute('src');
        videoEl.load();
        videoEl.hidden = true;
        if (videoPosterUrl) {
          videoPoster.hidden = false;
          if (videoPlayOverlay) videoPlayOverlay.hidden = false;
        }
        if (videoPlayBtn) videoPlayBtn.textContent = '▶';
      };
      const syncVideoClock = () => {
        const dur = Number.isFinite(videoEl.duration) && videoEl.duration > 0 ? videoEl.duration : 0;
        if (videoSeek) videoSeek.value = dur > 0 ? String(Math.round((videoEl.currentTime / dur) * 1000)) : '0';
        if (videoTime) videoTime.textContent = dur > 0 ? `${formatMiniClock(videoEl.currentTime)}/${formatMiniClock(dur)}` : '00:00';
        if (videoPlayBtn) videoPlayBtn.textContent = videoEl.paused ? '▶' : '❚❚';
        if (videoMuteBtn) videoMuteBtn.textContent = videoEl.muted ? '🔇' : '🔊';
      };
      videoEl.addEventListener('timeupdate', syncVideoClock);
      videoEl.addEventListener('loadedmetadata', syncVideoClock);
      videoEl.addEventListener('play', syncVideoClock);
      videoEl.addEventListener('pause', syncVideoClock);
      videoEl.addEventListener('error', () => {
        if (videoActivated && !videoUsingProxy && current?.assetId) {
          videoUsingProxy = true;
          const latestInfo = assets?.get(current.assetId);
          videoEl.src = buildMediaUrl(current.assetId, latestInfo?.sha256, { proxy: true });
          if (videoBadge) {
            videoBadge.textContent = text('videoProxyBadge');
            videoBadge.hidden = false;
          }
        }
      });
      videoBox.addEventListener('pointerenter', () => {
        if (getVideoPlayback?.() === 'hover' && videoUrl) activateVideo(true);
      });
      videoBox.addEventListener('pointerleave', () => {
        if (getVideoPlayback?.() === 'hover' && videoActivated) releaseVideo();
      });
      videoPlayOverlay?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        activateVideo(true);
      });
      videoPlayBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (!videoActivated) { activateVideo(true); return; }
        if (videoEl.paused) void videoEl.play().catch(() => {});
        else videoEl.pause();
      });
      videoPrevBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (!videoActivated) activateVideo(false);
        videoEl.pause();
        videoEl.currentTime = Math.max(0, (videoEl.currentTime || 0) - (1 / 24));
        syncVideoClock();
      });
      videoNextBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (!videoActivated) activateVideo(false);
        videoEl.pause();
        const dur = Number.isFinite(videoEl.duration) ? videoEl.duration : Infinity;
        videoEl.currentTime = Math.min(dur, (videoEl.currentTime || 0) + (1 / 24));
        syncVideoClock();
      });
      videoSeek?.addEventListener('input', (e) => {
        e.stopPropagation();
        if (!videoActivated) activateVideo(false);
        const dur = Number.isFinite(videoEl.duration) && videoEl.duration > 0 ? videoEl.duration : 0;
        if (dur > 0) videoEl.currentTime = (Number(videoSeek.value) / 1000) * dur;
      });
      videoMuteBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        videoEl.muted = !videoEl.muted;
        syncVideoClock();
      });
    }
    if (previewNode && audioBox) {
      const syncAudioClock = () => {
        const dur = Number.isFinite(audioEl.duration) && audioEl.duration > 0 ? audioEl.duration : 0;
        const ratio = dur > 0 ? audioEl.currentTime / dur : 0;
        if (audioSeek) audioSeek.value = String(Math.round(ratio * 1000));
        if (audioTime) audioTime.textContent = dur > 0 ? `${formatMiniClock(audioEl.currentTime)}/${formatMiniClock(dur)}` : '00:00';
        if (audioPlayBtn) audioPlayBtn.textContent = audioEl.paused ? '▶' : '❚❚';
        if (audioMuteBtn) audioMuteBtn.textContent = audioEl.muted ? '🔇' : '🔊';
        paintMiniWave(audioWave, audioPeaks, ratio);
      };
      const ensureAudioSrc = () => {
        if (!audioUrl) return false;
        if (audioEl.getAttribute('src') !== audioUrl) audioEl.src = audioUrl;
        return true;
      };
      audioEl.addEventListener('timeupdate', syncAudioClock);
      audioEl.addEventListener('loadedmetadata', syncAudioClock);
      audioEl.addEventListener('play', syncAudioClock);
      audioEl.addEventListener('pause', syncAudioClock);
      audioPlayBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (!ensureAudioSrc()) return;
        if (audioEl.paused) void audioEl.play().catch(() => {});
        else audioEl.pause();
      });
      audioMuteBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        audioEl.muted = !audioEl.muted;
        syncAudioClock();
      });
      audioSeek?.addEventListener('input', (e) => {
        e.stopPropagation();
        if (!ensureAudioSrc()) return;
        const dur = Number.isFinite(audioEl.duration) && audioEl.duration > 0 ? audioEl.duration : 0;
        if (dur > 0) audioEl.currentTime = (Number(audioSeek.value) / 1000) * dur;
      });
      audioWave?.addEventListener('click', (e) => {
        e.stopPropagation();
        if (!ensureAudioSrc()) return;
        const dur = Number.isFinite(audioEl.duration) && audioEl.duration > 0 ? audioEl.duration : 0;
        if (dur <= 0) return;
        const rect = audioWave.getBoundingClientRect();
        audioEl.currentTime = Math.max(0, Math.min(1, (e.clientX - rect.left) / Math.max(1, rect.width))) * dur;
      });
    }
    if (agentNode && agentFields) {
      agentTaskType?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        const task = normalizeAgentTaskData(latest.agent);
        updateNode(id, {
          agent: {
            ...task,
            taskType: agentTaskType.value,
            batchItems: agentTaskType.value === 'blender_model_batch' ? task.batchItems : null,
          },
          height: Math.max(latest.height, 600),
        });
      });
      agentChannel?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        const task = normalizeAgentTaskData(latest.agent);
        updateNode(id, {
          agent: {
            ...task,
            channelId: agentChannel.value === '__follow__' ? '' : agentChannel.value,
            modelId: '',
          },
        });
      });
      agentModel?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        const task = normalizeAgentTaskData(latest.agent);
        updateNode(id, { agent: { ...task, modelId: agentModel.value === '__follow__' ? '' : agentModel.value, reasoningEffort: '' } });
      });
      agentEffort?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        const task = normalizeAgentTaskData(latest.agent);
        updateNode(id, { agent: { ...task, reasoningEffort: agentEffort.value || '' } });
      });
      agentInstructions?.addEventListener('compositionstart', () => { composing = agentInstructions; });
      agentInstructions?.addEventListener('compositionend', () => {
        if (composing === agentInstructions) composing = null;
        const latest = getNode(id) ?? current;
        if (latest) {
          const task = normalizeAgentTaskData(latest.agent);
          updateNode(id, { agent: { ...task, instructions: agentInstructions.value } }, `agent-instructions:${id}`);
        }
      });
      agentInstructions?.addEventListener('input', () => {
        if (composing === agentInstructions) return;
        const latest = getNode(id) ?? current;
        if (latest) {
          const task = normalizeAgentTaskData(latest.agent);
          updateNode(id, { agent: { ...task, instructions: agentInstructions.value } }, `agent-instructions:${id}`);
        }
      });
      agentRunBtn?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
      agentRunBtn?.addEventListener('click', (event) => {
        event.preventDefault();
        event.stopPropagation();
        const latest = getNode(id) ?? current;
        if (latest && canEdit()) onRunAgentNode?.(latest);
      });
      agentStopBtn?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
      agentStopBtn?.addEventListener('click', (event) => {
        event.preventDefault();
        event.stopPropagation();
        const latest = getNode(id) ?? current;
        if (latest && canEdit()) onStopAgentNode?.(latest);
      });
    }
    if (manifestNode && manifestFields) {
      manifestOpenBtn?.addEventListener('pointerdown', (e) => { e.stopPropagation(); });
      manifestOpenBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        const latest = getNode(id) ?? current;
        if (latest) onOpenManifest?.(latest);
      });
    }
    if (stageNode && stageFields) {
      stageTypeSelect?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        const nextType = stageTypeSelect.value;
        updateNode(id, {
          stageTag: nextType,
          title: text(`stage_${nextType}`),
          stage: { ...(latest.stage ?? { status: 'pending' }), stageType: nextType },
        });
      });
      stageStatusSelect?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        updateNode(id, {
          stage: { ...(latest.stage ?? { stageType: 'reference' }), status: stageStatusSelect.value },
        });
      });
      stageNotes?.addEventListener('compositionstart', () => { composing = stageNotes; });
      stageNotes?.addEventListener('compositionend', () => {
        if (composing === stageNotes) composing = null;
        const latest = getNode(id) ?? current;
        if (latest) updateNode(id, { stage: { ...(latest.stage ?? { stageType: 'reference', status: 'pending' }), notes: stageNotes.value } }, `stage-note:${id}`);
      });
      stageNotes?.addEventListener('input', () => {
        if (composing === stageNotes) return;
        const latest = getNode(id) ?? current;
        if (latest) updateNode(id, { stage: { ...(latest.stage ?? { stageType: 'reference', status: 'pending' }), notes: stageNotes.value } }, `stage-note:${id}`);
      });
      blenderRunBtn?.addEventListener('pointerdown', (e) => { e.stopPropagation(); });
      blenderRunBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        const latest = getNode(id) ?? current;
        const itemId = blenderItemSelect?.value || '';
        const templateType = blenderTemplateSelect?.value || 'arch_wall';
        const exportFormat = blenderFormatSelect?.value || 'glb';
        if (!latest || !itemId || blenderRunning || !canEdit()) return;
        blenderRunning = true;
        blenderRunBtn.disabled = true;
        blenderRunBtn.textContent = text('blenderRunningBtn');
        void Promise.resolve(onRunBlenderModeling?.(latest, { itemId, templateType, exportFormat }))
          .finally(() => {
            blenderRunning = false;
            const curNode = getNode(id) ?? latest;
            if (curNode) sync(curNode, assets, true);
          });
      });
    }
    if (gateNode && gateFields && !legacyNode) {
      gateCodeSelect?.addEventListener('change', () => {
        const latest = getNode(id) ?? current;
        if (!latest) return;
        const code = gateCodeSelect.value;
        updateNode(id, {
          stageTag: `gate-${code.toLowerCase()}`,
          title: text(`gateTitle_${code}`),
          gate: { ...(latest.gate ?? { status: 'pending' }), gateCode: code },
        });
      });
      gateNotes?.addEventListener('compositionstart', () => { composing = gateNotes; });
      gateNotes?.addEventListener('compositionend', () => {
        if (composing === gateNotes) composing = null;
        const latest = getNode(id) ?? current;
        if (latest) updateNode(id, { gate: { ...(latest.gate ?? { gateCode: 'G4', status: 'pending' }), notes: gateNotes.value } }, `gate-note:${id}`);
      });
      gateNotes?.addEventListener('input', () => {
        if (composing === gateNotes) return;
        const latest = getNode(id) ?? current;
        if (latest) updateNode(id, { gate: { ...(latest.gate ?? { gateCode: 'G4', status: 'pending' }), notes: gateNotes.value } }, `gate-note:${id}`);
      });
      gateApproveBtn?.addEventListener('pointerdown', (e) => { e.stopPropagation(); });
      gateApproveBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        const latest = getNode(id) ?? current;
        if (latest && canEdit()) onGateDecide?.(latest, 'approve', gateNotes?.value ?? '');
      });
      gateRejectBtn?.addEventListener('pointerdown', (e) => { e.stopPropagation(); });
      gateRejectBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        const latest = getNode(id) ?? current;
        if (latest && canEdit()) onGateDecide?.(latest, 'reject', gateNotes?.value ?? '');
      });
      gateHistoryBtn?.addEventListener('pointerdown', (e) => { e.stopPropagation(); });
      gateHistoryBtn?.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        const latest = getNode(id) ?? current;
        if (latest) onOpenGateHistory?.(latest);
      });
    }
    historyBtn?.addEventListener('pointerdown', (event) => { event.stopPropagation(); });
    historyBtn?.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      const latest = getNode(id) ?? current;
      if (multiviewNode) {
        if (filledMultiViewSlots(latest?.multiView).length > 0) {
          onOpenNodeHistory?.(latest, null, null);
        }
        return;
      }
      const task = resolveSourceTask(latest);
      if (task) onOpenNodeHistory?.(latest, task, assets?.get(latest?.assetId) ?? null);
    });
    detailsBtn?.addEventListener('pointerdown', (event) => event.stopPropagation());
    detailsBtn?.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      setDetailsOpen(card.dataset.detailsOpen !== 'true');
    });
    taskRetryBtn?.addEventListener('pointerdown', (event) => event.stopPropagation());
    taskRetryBtn?.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      const task = resolveSourceTask(getNode(id) ?? current);
      if (task) onRetryTask?.(task);
    });
    taskEditBtn?.addEventListener('pointerdown', (event) => event.stopPropagation());
    taskEditBtn?.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      const task = resolveSourceTask(getNode(id) ?? current);
      if (task) onEditTask?.(task);
    });
    taskViewBtn?.addEventListener('pointerdown', (event) => event.stopPropagation());
    taskViewBtn?.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      const task = resolveSourceTask(getNode(id) ?? current);
      if (task) onViewTask?.(task);
    });
    layer.append(card);
    setEditable();
    return {
      card, setEditable, sync, beginRename, closeDetails,
      openDetails() { setDetailsOpen(true); },
      destroy() {
        modelViewHandle?.destroy();
        modelViewHandle = null;
        modelKey = null;
        try { videoEl?.pause(); videoEl?.removeAttribute('src'); videoEl?.load(); } catch {}
        try { audioEl?.pause(); audioEl?.removeAttribute('src'); audioEl?.load(); } catch {}
      },
      focus() {
        if (initialNode.kind === 'text') {
          prompt.focus({ preventScroll: true });
          prompt.setSelectionRange(prompt.value.length, prompt.value.length);
        } else if (assetNode) assetSelect.focus({ preventScroll: true });
        else if (generatorNode) channel.focus({ preventScroll: true });
        else card.focus?.({ preventScroll: true });
      },
      place(rect, order, selected, singleSelected = false) {
        if (!selected && card.dataset.detailsOpen === 'true') closeDetails();
        const next = `${rect.x},${rect.y},${rect.width},${rect.height},${order}`;
        if (geometry !== next) {
          geometry = next;
          card.style.transform = `translate(${rect.x}px, ${rect.y}px)`;
          card.style.width = `${rect.width}px`;
          card.style.height = `${rect.height}px`;
          card.style.zIndex = order;
        }
        const rankText = String(selected ?? order);
        const isSelectedRank = Boolean(selected);
        if (rank.textContent !== rankText || rank.hidden || rank.dataset.selectedRank !== String(isSelectedRank)) {
          rank.textContent = rankText;
          rank.hidden = false;
          rank.dataset.selectedRank = String(isSelectedRank);
          card.dataset.selected = String(isSelectedRank);
        }
        if (card.dataset.singleSelected !== String(!!singleSelected)) {
          card.dataset.singleSelected = String(!!singleSelected);
        }
        if (resizeHandle) resizeHandle.hidden = initialNode.kind === 'group';
      },
    };
  }

  function draw(next = frame, force = false) {
    frame = next;
    if (!frame) return;
    const { viewport, assetMap, scene, preview, selected, box, agentHighlights } = frame;
    const { x, y, zoom } = viewport;
    marquee.hidden = !box;
    if (box) {
      marquee.style.transform = `translate(${box.x}px, ${box.y}px)`;
      marquee.style.width = `${box.width}px`;
      marquee.style.height = `${box.height}px`;
    }
    layer.style.transform = `translate(${x}px, ${y}px) scale(${zoom})`;
    const ids = new Set();
    if (zoom >= nodeControlZoom) {
      const margin = 32 / zoom;
      const bounds = { x: -x / zoom - margin, y: -y / zoom - margin,
        width: stage.clientWidth / zoom + 2 * margin, height: stage.clientHeight / zoom + 2 * margin };
      const selection = new Map(selected.map((id, index) => [id, index + 1]));
      const connectedIn = new Set();
      const connectedOut = new Set();
      for (const edge of scene.edges) {
        if (!scene.visibleIds.has(edge.from) || !scene.visibleIds.has(edge.to)) continue;
        connectedOut.add(edge.from);
        connectedIn.add(edge.to);
      }
      for (let index = scene.visible.length - 1; index >= 0 && ids.size < 120; index--) {
        const node = scene.visible[index];
        if (!editableKinds.has(node.kind)) continue;
        const rect = { ...cardBounds(node), ...preview?.get(node.id) };
        if (node.kind === 'group' && !node.collapsed) {
          rect.height = 42;
        }
        if (!intersection(rect, bounds)) continue;
        ids.add(node.id);
        let view = views.get(node.id);
        if (!view || view.card.dataset.kind !== node.kind) {
          view?.destroy?.();
          view?.card.remove();
          view = createView(node);
          views.set(node.id, view);
        }
        const hasIn = connectedIn.has(node.id) ? 'true' : '';
        const hasOut = connectedOut.has(node.id) ? 'true' : '';
        if ((view.card.dataset.hasIn || '') !== hasIn) {
          if (hasIn) view.card.dataset.hasIn = 'true';
          else delete view.card.dataset.hasIn;
        }
        if ((view.card.dataset.hasOut || '') !== hasOut) {
          if (hasOut) view.card.dataset.hasOut = 'true';
          else delete view.card.dataset.hasOut;
        }
        const hl = agentHighlights?.get(node.id) || '';
        if ((view.card.dataset.agentHighlight || '') !== hl) {
          if (hl) view.card.dataset.agentHighlight = hl;
          else delete view.card.dataset.agentHighlight;
        }
        view.place(rect, index + 1, selection.get(node.id), selected.length === 1 && selected[0] === node.id);
        view.sync(node, assetMap, force);
      }
    }
    for (const [id, view] of views) {
      if (ids.has(id)) continue;
      if (view.card.contains(composing)) composing = null;
      view.destroy?.();
      view.card.remove();
      views.delete(id);
    }
    return ids;
  }

  return {
    draw,
    isComposing: () => composing !== null,
    setEditable() { for (const view of views.values()) view.setEditable(); },
    focus(id) { views.get(id)?.focus(); },
    beginRename(id) { views.get(id)?.beginRename(); },
    openDetails(id) {
      const view = views.get(id);
      if (!view) return;
      if (openDetailsId && openDetailsId !== id) views.get(openDetailsId)?.closeDetails?.();
      openDetailsId = id;
      view.openDetails?.();
    },
  };
}
