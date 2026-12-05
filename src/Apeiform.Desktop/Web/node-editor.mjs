import { cardBounds, intersection } from './canvas-model.mjs';
import { applyLanguage } from './locale.mjs';
import { formatsForModelTask, getModelCapabilities, getVisibleModelFields } from './model-capabilities.mjs';
import {
  defaultMultiViewData, defaultMultiViewGenData, filledMultiViewSlots,
  layoutForMode, normalizeMultiViewData, viewsForMode,
} from './multiview-config.mjs';
import { renderWorkflowParameters, updateWorkflowSlotPreview, workflowParameters, formatProviderBalance } from './providers-pane.mjs';
import { workflowEndpoints } from './workflow-utils.mjs';

const simulations = [{ id: 'sim-standard', name: 'Sim Standard' }, { id: 'sim-fast', name: 'Sim Fast' }];
const scenarios = [
  ['success', 'scenarioSuccess'], ['offline', 'scenarioOffline'], ['rate-limit', 'scenarioRate'],
  ['low-balance', 'scenarioBalance'], ['partial', 'scenarioPartial'], ['cancel-failed', 'scenarioCancel'], ['unknown', 'scenarioUnknown'],
];
const editableKinds = new Set(['text', 'generator', 'asset', 'group', 'task-output', 'multiview', 'director']);
export const nodeControlZoom = .55;

export function newCanvasNode(kind) {
  if (kind === 'text') return { kind, text: '' };
  if (kind === 'asset') return { kind, assetId: null };
  if (kind === 'multiview') return { kind, multiView: defaultMultiViewData('mode1') };
  if (kind === 'multiview-gen') {
    return {
      kind: 'generator',
      generator: { category: 'image', channel: 'local-simulation', model: null, count: 1, scenario: 'success' },
      multiViewGen: defaultMultiViewGenData('mode1'),
    };
  }
  return { kind: 'generator', generator: { category: kind, channel: 'local-simulation', model: null, count: 1, scenario: 'success' } };
}

function setOptions(select, items, value) {
  if (select.options.length !== items.length || items.some(([id, label], index) =>
    select.options[index].value !== id || select.options[index].text !== label)) {
    select.replaceChildren(...items.map(([id, label]) => new Option(label, id)));
  }
  if (select.value !== value) select.value = value;
}

export function createNodeEditor({
  byId, stage, text, canEdit, profiles, getNode, updateNode, getSelection, getAssets, getTasks,
  getProviderBalance, ensureProviderBalance,
  modelViewport, onOpenNodeHistory, onImageTool, onModelTool, onAssignMultiViewSlot, onDropFileToMultiViewSlot, onClearMultiViewSlot,
}) {
  const layer = byId('canvas-node-layer');
  const template = byId('canvas-node-template');
  const marquee = byId('canvas-marquee');
  const views = new Map();
  let frame, composing = null;
  const mediaCaptionKeys = { image: 'kindImage', model: 'kindModel', video: 'kindVideo', audio: 'kindAudio', mask: 'kindMask' };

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
    const imageToolbar = field('image-toolbar'), modelToolbar = field('model-toolbar'), historyBtn = field('history-btn');
    const kind = field('kind'), textRole = field('text-role'), titleText = field('title-text'), title = field('title'), rank = field('rank');
    const prompt = field('text'), assetSelect = field('asset'), assetHint = field('asset-hint');
    const mvFields = field('multiview-fields'), mvCountBadge = field('mv-count'), mvNet = field('mv-net');
    const channel = field('channel'), model = field('model'), countLabel = field('count-label'), count = field('count'), scenario = field('scenario');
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
    const workflow = field('workflow'), media = field('image'), modelViewportEl = field('model-viewport'), videoEl = field('video'), audioEl = field('audio'), details = field('detail'), error = field('error');
    const resizeHandle = field('resize');
    const textNode = initialNode.kind === 'text';
    const assetNode = initialNode.kind === 'asset';
    const multiviewNode = initialNode.kind === 'multiview';
    const generatorNode = initialNode.kind === 'generator';
    const previewNode = assetNode || initialNode.kind === 'task-output';
    if (!textNode) { prompt.remove(); textRole.remove(); }
    else textRole.hidden = false;
    if (!assetNode) field('asset-fields').remove();
    if (!multiviewNode) mvFields.remove();
    else mvFields.hidden = false;
    if (!generatorNode) field('generator-fields').remove();
    if (!previewNode) { imageToolbar?.remove(); modelToolbar?.remove(); media.remove(); modelViewportEl.remove(); videoEl.remove(); audioEl.remove(); }
    if (initialNode.kind === 'group') card.querySelector('.canvas-node-fields').remove();
    card.dataset.nodeId = id;
    card.dataset.kind = initialNode.kind;
    applyLanguage(document.documentElement.lang, card);

    let current, assets, focusEdit, editable, workflowModel, displayedParameters, selectionSignature = '', mediaUrl, videoUrl, audioUrl, currentTask = null;
    let modelKey = null, modelViewHandle = null;
    let mvRendered = false, mvSlotViews = new Map();
    let mvGenRendered = false, mvGenCheckboxes = new Map();
    let geometry = '';
    let renaming = false, titleBeforeRename = null;
    function setError(message = '') {
      error.textContent = message;
      error.hidden = !message;
    }

    function updateTitleDisplay() {
      const latest = getNode(id) ?? current;
      const info = assets?.get(latest?.assetId);
      if (renaming) {
        titleText.hidden = true;
        title.hidden = false;
      } else {
        const display = latest?.kind === 'task-output' ? (latest?.title || '') : (latest?.title || info?.name || '');
        if (titleText.textContent !== display) titleText.textContent = display;
        titleText.hidden = !display;
        title.hidden = true;
      }
    }

    function setEditable(force = false) {
      const enabled = canEdit();
      if (!force && editable === enabled) return;
      editable = enabled;
      for (const control of card.querySelectorAll('input, textarea, select, button')) {
        if (control === historyBtn || control.dataset.imgTool === 'img-preview' || control.dataset.modelTool === 'model-inspect') { control.disabled = false; continue; }
        if (control.matches('input:not([type=checkbox]), textarea')) control.readOnly = !enabled;
        else if (control.classList.contains('workflow-reset-btn')) control.disabled = !enabled || control.dataset.clean === 'true';
        else control.disabled = !enabled;
      }
    }

    function currentModelCaps(settings) {
      if (!settings || settings.category !== 'model') return getModelCapabilities(null, null);
      const simulated = !settings.providerId || settings.channel === 'local-simulation';
      const profile = simulated ? null : profiles(settings.category).find((entry) => entry.id === settings.providerId);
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

    function syncGenerator(settings) {
      const available = profiles(settings.category);
      const profile = available.find(({ id }) => id === settings.providerId);
      const provider = settings.providerId ?? 'local-simulation';
      const items = [['local-simulation', text('simulation')], ...available.map(({ id, name }) => [id, name])];
      if (settings.providerId && !profile) items.push([settings.providerId, text('unavailableProvider')]);
      setOptions(channel, items, provider);
      const simulated = provider === 'local-simulation';
      const models = simulated ? simulations : profile?.models ?? [];
      const selected = models.find((entry) => entry.id === settings.model);
      const options = [['', text('chooseModel')], ...models.map(({ id, name }) => [id, name])];
      if (settings.model && !selected) options.push([settings.model, settings.model]);
      setOptions(model, options, settings.model ?? '');
      setOptions(scenario, scenarios.map(([id, key]) => [id, text(key)]), settings.scenario ?? 'success');
      field('scenario-label').hidden = !simulated;
      if (providerBalanceRow && providerBalanceText && providerBalanceRefresh) {
        if (simulated || !profile || profile.kind !== 'json-api') {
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
      title.placeholder = info?.name || caption;
      updateTitleDisplay();
      let mvFilled = 0;
      if (multiviewNode) mvFilled = syncMultiViewNode(node, assetMap);
      currentTask = previewNode ? resolveSourceTask(node) : null;
      if (historyBtn) historyBtn.hidden = multiviewNode ? mvFilled === 0 : !currentTask;
      if (imageToolbar) imageToolbar.hidden = !(previewNode && !!info && !info.missing && (info.kind === 'image' || info.kind === 'mask'));
      if (modelToolbar) modelToolbar.hidden = !(previewNode && !!info && !info.missing && info.kind === 'model');
      if (resizeHandle) resizeHandle.hidden = initialNode.kind === 'group' && !!node.collapsed;
      if (textNode && textRole.value !== (node.textRole ?? 'normal')) textRole.value = node.textRole ?? 'normal';
      if (prompt.isConnected && composing !== prompt && prompt.value !== (node.text ?? '')) prompt.value = node.text ?? '';
      if (assetNode) {
        setOptions(assetSelect, [['', text('chooseProjectAsset')], ...[...assets.values()].map((asset) => [asset.assetId, asset.name])], node.assetId ?? '');
        assetHint.hidden = assets.size > 0;
      }
      if (generatorNode) syncGenerator(node.generator);
      const problem = info?.missing ? text('missing') : info?.changedOnDisk ? text('changed') : '';
      const status = node.outputStatus ?? node.taskStatus;
      const state = node.kind === 'task-output' && status ? text(`status-${status}`) : '';
      const detail = [state, problem, node.error].filter(Boolean).join(' · ');
      if (details.textContent !== detail) details.textContent = detail;
      details.hidden = !detail;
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
      if (previewNode && videoEl.isConnected && nextVideoUrl !== videoUrl) {
        videoUrl = nextVideoUrl;
        videoEl.hidden = !nextVideoUrl;
        if (nextVideoUrl) videoEl.src = nextVideoUrl;
        else { videoEl.pause(); videoEl.removeAttribute('src'); videoEl.load(); }
      }
      const nextAudioUrl = basePreviewUrl && mediaKind === 'audio' ? basePreviewUrl : null;
      if (previewNode && audioEl.isConnected && nextAudioUrl !== audioUrl) {
        audioUrl = nextAudioUrl;
        audioEl.hidden = !nextAudioUrl;
        if (nextAudioUrl) audioEl.src = nextAudioUrl;
        else { audioEl.pause(); audioEl.removeAttribute('src'); audioEl.load(); }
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
      if (!canEdit()) return;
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

    card.addEventListener('focusin', () => { focusEdit = {}; });
    card.addEventListener('compositionstart', (event) => { composing = event.target; });
    card.addEventListener('compositionend', () => { composing = null; }, true);
    card.addEventListener('keydown', (event) => {
      if (event.key === 'Escape' && !event.isComposing && !event.defaultPrevented) {
        event.preventDefault();
        if (renaming) endRename(false);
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
    }
    assetSelect.addEventListener('change', () => apply({ assetId: assetSelect.value || null }, assetSelect));
    channel.addEventListener('change', () => {
      const simulated = channel.value === 'local-simulation';
      setError();
      updateGenerator({ channel: simulated ? 'local-simulation' : 'provider', providerId: simulated ? null : channel.value,
        model: null, scenario: 'success', parameters: null }, channel);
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
          const caps = getModelCapabilities(settings.channel === 'local-simulation' ? null : profile, model.value);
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
    scenario.addEventListener('change', () => updateGenerator({ scenario: scenario.value }, scenario));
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
    layer.append(card);
    setEditable();
    return {
      card, setEditable, sync, beginRename,
      destroy() { modelViewHandle?.destroy(); modelViewHandle = null; modelKey = null; },
      focus() {
        if (initialNode.kind === 'text') {
          prompt.focus({ preventScroll: true });
          prompt.setSelectionRange(prompt.value.length, prompt.value.length);
        } else if (assetNode) assetSelect.focus({ preventScroll: true });
        else if (generatorNode) channel.focus({ preventScroll: true });
        else card.focus?.({ preventScroll: true });
      },
      place(rect, order, selected, singleSelected = false) {
        const next = `${rect.x},${rect.y},${rect.width},${rect.height},${order}`;
        if (geometry !== next) {
          geometry = next;
          card.style.transform = `translate(${rect.x}px, ${rect.y}px)`;
          card.style.width = `${rect.width}px`;
          card.style.height = `${rect.height}px`;
          card.style.zIndex = order;
        }
        if (rank.textContent !== String(selected ?? '')) {
          rank.textContent = String(selected ?? '');
          rank.hidden = !selected;
          card.dataset.selected = String(!!selected);
        }
        if (card.dataset.singleSelected !== String(!!singleSelected)) {
          card.dataset.singleSelected = String(!!singleSelected);
        }
        if (resizeHandle) resizeHandle.hidden = initialNode.kind === 'group' && !!current?.collapsed;
      },
    };
  }

  function draw(next = frame, force = false) {
    frame = next;
    if (!frame) return;
    const { viewport, assetMap, scene, preview, selected, box } = frame;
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
      for (let index = scene.visible.length - 1; index >= 0 && ids.size < 120; index--) {
        const node = scene.visible[index];
        if (!editableKinds.has(node.kind)) continue;
        const rect = { ...cardBounds(node), ...preview?.get(node.id) };
        if (node.kind === 'group' && !node.collapsed) {
          rect.width = Math.min(rect.width, 264);
          rect.height = 38;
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
  };
}
