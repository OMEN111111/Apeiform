import { defaultModelViewState } from './model-viewport.mjs';

const CANONICAL_VIEWS = ['front', 'back', 'left', 'right', 'top', 'bottom'];

function mediaUrl(asset) {
  return `https://media.apeiform.local.invalid/${asset.assetId}${asset.sha256 ? `?v=${encodeURIComponent(asset.sha256)}` : ''}`;
}

export function createModelTools({
  byId, call, run, text, element, openDialog, profiles, activeManifest, getAssets, addNodes,
  selectNodes, saveCanvas, submitAndWait, modelViewport, showNotice,
}) {
  let activeInspector = null;
  let activeConvertAsset = null;
  let activeConvertNode = null;
  let activeConvertInspect = null;
  let multiViews = [];
  let multiBusy = false;

  function resolveModelAsset(node) {
    if (!node?.assetId) return null;
    const asset = getAssets().get(node.assetId);
    if (!asset || asset.missing || asset.kind !== 'model') return null;
    return asset;
  }

  function fillImageChannels(channelSel, modelSel) {
    const available = profiles('image');
    const items = [['local-simulation', text('simulation')], ...available.map((p) => [p.id, p.name])];
    channelSel.replaceChildren(...items.map(([id, name]) => new Option(name, id)));
    const syncModels = () => {
      const provider = available.find((p) => p.id === channelSel.value);
      const models = channelSel.value === 'local-simulation'
        ? [{ id: 'sim-standard', name: 'Sim Standard' }, { id: 'sim-fast', name: 'Sim Fast' }]
        : (provider?.models ?? []);
      modelSel.replaceChildren(new Option(text('chooseModel'), ''), ...models.map((m) => new Option(m.name || m.id, m.id)));
      if (models.length) modelSel.value = models[0].id;
    };
    channelSel.onchange = syncModels;
    syncModels();
  }

  function fillModelChannels(channelSel, modelSel, includeSimulation = true, onSync = null) {
    const available = profiles('model');
    const items = [
      ...(includeSimulation ? [['local-simulation', text('simulation')]] : []),
      ...available.map((p) => [p.id, p.name]),
    ];
    channelSel.replaceChildren(...items.map(([id, name]) => new Option(name, id)));
    const syncModels = () => {
      const provider = available.find((p) => p.id === channelSel.value);
      const models = channelSel.value === 'local-simulation'
        ? [{ id: 'sim-standard', name: 'Sim Standard' }, { id: 'sim-fast', name: 'Sim Fast' }]
        : (provider?.models ?? []);
      modelSel.replaceChildren(new Option(text('chooseModel'), ''), ...models.map((m) => new Option(m.name || m.id, m.id)));
      if (models.length) modelSel.value = models[0].id;
      onSync?.();
    };
    channelSel.onchange = syncModels;
    syncModels();
  }

  // 1. 3D Inspector Dialog
  function closeInspectorViewport() {
    activeInspector?.destroy();
    activeInspector = null;
  }

  byId('model-inspector-dialog').addEventListener('close', closeInspectorViewport);

  function openInspector(nodeOrAsset, initialViewState = null) {
    const asset = nodeOrAsset?.assetId ? resolveModelAsset(nodeOrAsset) : nodeOrAsset;
    if (!asset || asset.kind !== 'model') return;
    closeInspectorViewport();

    const canvas = byId('model-inspector-canvas');
    const shadingSel = byId('mi-shading');
    const channelWrap = byId('mi-channel-wrap');
    const channelSel = byId('mi-channel');
    const hdriSel = byId('mi-hdri');
    const rotInput = byId('mi-hdri-rot');
    const brightInput = byId('mi-hdri-bright');
    const bgSel = byId('mi-bg');
    const texOverrideSel = byId('mi-preview-tex');
    const resetTexBtn = byId('mi-preview-tex-reset');
    const resetCamBtn = byId('mi-reset-cam');
    const infoList = byId('mi-info-list');
    const capsGrid = byId('mi-caps-grid');
    const matsList = byId('mi-materials-list');
    const animEmpty = byId('mi-anim-empty');
    const animControls = byId('mi-anim-controls');
    const animClipSel = byId('mi-anim-clip');
    const animPlayBtn = byId('mi-anim-play');
    const animResetBtn = byId('mi-anim-reset');
    const animSpeedSel = byId('mi-anim-speed');
    const animLoopChk = byId('mi-anim-loop');
    const skelShowChk = byId('mi-skel-show');
    const animTimeSlider = byId('mi-anim-time');
    const animTimeLabel = byId('mi-anim-time-label');
    const rigPanel = byId('mi-rig-test-panel');
    const jointSel = byId('mi-joint-select');
    const jointRx = byId('mi-joint-rx');
    const jointRy = byId('mi-joint-ry');
    const jointRz = byId('mi-joint-rz');
    const jointRxVal = byId('mi-joint-rx-val');
    const jointRyVal = byId('mi-joint-ry-val');
    const jointRzVal = byId('mi-joint-rz-val');
    const jointResetBtn = byId('mi-joint-reset');

    const viewState = { ...defaultModelViewState(), ...(initialViewState || {}) };
    shadingSel.value = viewState.shading;
    channelSel.value = viewState.channel;
    channelWrap.hidden = viewState.shading !== 'channel';
    hdriSel.value = viewState.hdriPreset;
    rotInput.value = String(viewState.hdriRotation);
    brightInput.value = String(viewState.hdriBrightness);
    bgSel.value = viewState.bgMode;

    const imgAssets = [...getAssets().values()].filter((a) => !a.missing && a.kind === 'image');
    texOverrideSel.replaceChildren(
      new Option(text('modelPreviewTexOriginal'), ''),
      ...imgAssets.map((a) => new Option(a.name, a.assetId)),
    );
    texOverrideSel.value = viewState.previewTextureAssetId ?? '';

    const ctrl = modelViewport.mountDialogViewport(canvas, asset, viewState);
    activeInspector = ctrl;

    const syncTimelineUi = (time = 0, duration = 0, playing = false) => {
      const dur = Math.max(0, Number(duration) || 0);
      const t = Math.max(0, Math.min(dur || 1, Number(time) || 0));
      animTimeSlider.max = String(dur > 0 ? dur : 1);
      animTimeSlider.disabled = dur <= 0;
      animTimeSlider.value = String(dur > 0 ? t : 0);
      animTimeLabel.textContent = `${t.toFixed(2)} / ${dur.toFixed(2)}s`;
      animPlayBtn.disabled = dur <= 0;
      animPlayBtn.textContent = playing ? text('modelAnimPause') : text('modelAnimPlay');
    };

    const syncJointSliders = () => {
      const st = ctrl.getRigInfo().state;
      const nodeIdx = jointSel.value !== '' ? Number(jointSel.value) : null;
      const ov = (nodeIdx !== null && st.boneOverrides?.[String(nodeIdx)]) || { rx: 0, ry: 0, rz: 0 };
      jointRx.value = String(ov.rx || 0);
      jointRy.value = String(ov.ry || 0);
      jointRz.value = String(ov.rz || 0);
      jointRxVal.textContent = `${ov.rx || 0}°`;
      jointRyVal.textContent = `${ov.ry || 0}°`;
      jointRzVal.textContent = `${ov.rz || 0}°`;
    };

    animEmpty.hidden = false;
    animControls.hidden = true;
    rigPanel.hidden = true;
    skelShowChk.checked = false;
    skelShowChk.disabled = true;
    animClipSel.replaceChildren();
    jointSel.replaceChildren();
    animSpeedSel.value = '1';
    animLoopChk.checked = true;
    syncTimelineUi(0, 0, false);

    ctrl.onTimeUpdate(syncTimelineUi);

    animClipSel.onchange = () => {
      const sel = animClipSel.value;
      const autoPlay = sel !== 'none';
      ctrl.setAnimationState({ clipSelection: sel, playing: autoPlay });
      const info = ctrl.getRigInfo();
      syncTimelineUi(info.state.time, info.state.duration, info.state.playing);
    };
    animPlayBtn.onclick = () => {
      const st = ctrl.getRigInfo().state;
      ctrl.setAnimationState({ playing: !st.playing });
      const next = ctrl.getRigInfo().state;
      syncTimelineUi(next.time, next.duration, next.playing);
    };
    animResetBtn.onclick = () => {
      ctrl.setAnimationState({ time: 0, playing: false });
      const next = ctrl.getRigInfo().state;
      syncTimelineUi(next.time, next.duration, next.playing);
    };
    animSpeedSel.onchange = () => ctrl.setAnimationState({ speed: Number(animSpeedSel.value) || 1 });
    animLoopChk.onchange = () => ctrl.setAnimationState({ loop: animLoopChk.checked });
    skelShowChk.onchange = () => ctrl.setAnimationState({ showSkeleton: skelShowChk.checked });
    animTimeSlider.oninput = () => {
      ctrl.setAnimationState({ time: Number(animTimeSlider.value) || 0, playing: false });
      const next = ctrl.getRigInfo().state;
      syncTimelineUi(next.time, next.duration, next.playing);
    };
    jointSel.onchange = () => {
      const nodeIdx = jointSel.value !== '' ? Number(jointSel.value) : null;
      ctrl.setAnimationState({ selectedJointNode: nodeIdx });
      syncJointSliders();
    };
    const onJointAxisInput = () => {
      const nodeIdx = jointSel.value !== '' ? Number(jointSel.value) : null;
      if (nodeIdx === null) return;
      const rx = Number(jointRx.value) || 0;
      const ry = Number(jointRy.value) || 0;
      const rz = Number(jointRz.value) || 0;
      jointRxVal.textContent = `${rx}°`;
      jointRyVal.textContent = `${ry}°`;
      jointRzVal.textContent = `${rz}°`;
      ctrl.setBoneOverride(nodeIdx, rx, ry, rz);
    };
    jointRx.oninput = onJointAxisInput;
    jointRy.oninput = onJointAxisInput;
    jointRz.oninput = onJointAxisInput;
    jointResetBtn.onclick = () => {
      ctrl.resetPose();
      animClipSel.value = ctrl.getRigInfo().state.clipSelection || 'none';
      syncJointSliders();
      const next = ctrl.getRigInfo().state;
      syncTimelineUi(next.time, next.duration, next.playing);
    };

    const refresh = () => {
      channelWrap.hidden = shadingSel.value !== 'channel';
      viewState.shading = shadingSel.value;
      viewState.channel = channelSel.value;
      viewState.hdriPreset = hdriSel.value;
      viewState.hdriRotation = Number(rotInput.value) || 0;
      viewState.hdriBrightness = Number(brightInput.value) || 1;
      viewState.bgMode = bgSel.value;
      viewState.previewTextureAssetId = texOverrideSel.value || null;
      void ctrl.render();
    };

    shadingSel.onchange = refresh;
    channelSel.onchange = refresh;
    hdriSel.onchange = refresh;
    rotInput.oninput = refresh;
    brightInput.oninput = refresh;
    bgSel.onchange = refresh;
    texOverrideSel.onchange = refresh;
    resetTexBtn.onclick = () => { texOverrideSel.value = ''; refresh(); };
    resetCamBtn.onclick = () => {
      Object.assign(viewState, { yaw: 0.55, pitch: 0.32, distanceFactor: 2.75, pan: [0, 0, 0] });
      void ctrl.render();
    };

    infoList.replaceChildren();
    capsGrid.replaceChildren();
    matsList.replaceChildren();
    byId('mi-title').textContent = `${text('modelInspector')} · ${asset.name}`;
    openDialog('model-inspector-dialog');

    void ctrl.loaded.then(async (entry) => {
      if (activeInspector !== ctrl) return;
      const ins = entry.inspect ?? (entry.inspect = await call('models.inspect', { manifestPath: activeManifest(), assetId: asset.assetId }));
      if (activeInspector !== ctrl) return;

      const rig = ctrl.getRigInfo();
      const poseLabelMap = {
        __rig_test_wave__: text('modelRigPoseWave'),
        __rig_test_walk__: text('modelRigPoseWalk'),
        __rig_test_twist__: text('modelRigPoseTwist'),
      };
      if (rig.hasSkeleton || rig.hasAnimations) {
        animEmpty.hidden = true;
        animControls.hidden = false;
        animClipSel.replaceChildren(new Option(text('modelAnimRestPose'), 'none'));
        for (const anim of rig.animations) {
          animClipSel.append(new Option(`${anim.name} (${anim.duration.toFixed(2)}s)`, `clip:${anim.index}`));
        }
        if (rig.hasSkeleton) {
          for (const pose of rig.builtInPoses) {
            animClipSel.append(new Option(poseLabelMap[pose.id] || pose.id, `rig:${pose.id}`));
          }
          skelShowChk.disabled = false;
          skelShowChk.checked = rig.hasSkeleton && !rig.hasAnimations;
          if (skelShowChk.checked) ctrl.setAnimationState({ showSkeleton: true });
          rigPanel.hidden = false;
          jointSel.replaceChildren(
            ...rig.joints.map((j) => new Option(`${'· '.repeat(Math.min(6, j.depth))}${j.name}`, String(j.nodeIdx))),
          );
          if (rig.state.selectedJointNode !== null) jointSel.value = String(rig.state.selectedJointNode);
          syncJointSliders();
        }
        animClipSel.value = rig.state.clipSelection || 'none';
        syncTimelineUi(rig.state.time, rig.state.duration, rig.state.playing);
      }

      const bMin = ins.boundsMin.map((n) => n.toFixed(3)).join(', ');
      const bMax = ins.boundsMax.map((n) => n.toFixed(3)).join(', ');
      const topoStats = entry.gpu?.stats;
      const meshCountsText = topoStats
        ? `${ins.meshCount} · ${topoStats.quadCount.toLocaleString()} Q / ${topoStats.pureTriCount.toLocaleString()} T / ${topoStats.vertexCount.toLocaleString()} V`
        : `${ins.meshCount} / ${ins.vertexCount} V / ${ins.triangleCount} F`;
      const infoRows = [
        [text('modelFormat'), ins.format.toUpperCase()],
        [text('modelCoords'), ins.coordinateSystem],
        [text('modelMeshCounts'), meshCountsText],
        [text('modelSceneCounts'), `Nodes ${ins.nodeCount} · Skins ${ins.skinCount} · Anim ${ins.animationCount} · Cam ${ins.cameraCount}`],
        [text('modelBounds'), `[${bMin}] .. [${bMax}]`],
      ];
      for (const [label, value] of infoRows) {
        infoList.append(element('dt', '', label), element('dd', '', value));
      }

      const capItems = [
        ['Geometry', ins.capabilities.geometry],
        ['UV', ins.capabilities.uv],
        ['Normals', ins.capabilities.normals],
        ['Vertex Colors', ins.capabilities.vertexColors],
        ['Materials', ins.capabilities.materials],
        ['Textures', ins.capabilities.textures],
        ['Hierarchy', ins.capabilities.hierarchy],
        ['Skeleton', ins.capabilities.skeleton],
        ['Animations', ins.capabilities.animations],
        ['Cameras', ins.capabilities.cameras],
      ];
      for (const [label, ok] of capItems) {
        const chip = element('span', 'model-cap-chip', `${ok ? '✓' : '—'} ${label}`);
        chip.dataset.supported = String(!!ok);
        capsGrid.append(chip);
      }

      for (const mat of ins.materials) {
        const line = element('div', 'subtle',
          `${mat.name} · Metallic ${mat.metallic.toFixed(2)} · Roughness ${mat.roughness.toFixed(2)}${mat.hasBaseColorTexture ? ' · BaseTex' : ''}`);
        matsList.append(line);
      }
      for (const tex of ins.textures) {
        const dim = tex.width && tex.height ? `${tex.width}×${tex.height}` : '?';
        matsList.append(element('div', 'subtle', `Tex: ${tex.name} (${tex.mimeType}, ${dim})`));
      }
      for (const note of ins.notes ?? []) {
        matsList.append(element('div', 'issue', note));
      }
    }).catch((err) => {
      matsList.append(element('div', 'issue', err?.message || text('genericError')));
    });
  }

  // 2. 3D Format Conversion + Manual Paid Vendor Conversion Flow
  function renderConvertSupport() {
    const ins = activeConvertInspect;
    if (!ins) return;
    const target = byId('mc-target').value;
    const sup = ins.targetSupport.find((s) => s.format === target);
    const localBtn = byId('mc-apply');
    const summary = byId('mc-support-summary');
    const lossyLabel = byId('mc-lossy-wrap');
    const lossyCheck = byId('mc-lossy-confirm');
    const vendorSection = byId('mc-vendor-section');
    lossyCheck.checked = false;

    if (!sup || !sup.supported) {
      summary.className = 'image-warning';
      summary.textContent = sup?.reason || text('modelConvertUnsupported');
      lossyLabel.hidden = true;
      localBtn.disabled = true;
      vendorSection.hidden = false;
      updateVendorDisclosure();
      return;
    }

    const kept = sup.preservedFeatures.length ? `${text('modelPreserved')}: ${sup.preservedFeatures.join(', ')}` : '';
    const lost = sup.droppedFeatures.length ? `${text('modelDropped')}: ${sup.droppedFeatures.join(', ')}` : text('modelLossless');
    summary.className = sup.lossy ? 'image-warning' : 'subtle';
    summary.textContent = [kept, lost].filter(Boolean).join(' · ');
    lossyLabel.hidden = !sup.lossy;
    localBtn.disabled = sup.lossy && !lossyCheck.checked;
    vendorSection.hidden = true;
  }

  function updateVendorDisclosure() {
    const channelId = byId('mc-vendor-channel').value;
    const modelId = byId('mc-vendor-model').value;
    const target = byId('mc-vendor-format').value;
    const prof = profiles('model').find((p) => p.id === channelId);
    const mod = prof?.models?.find((m) => m.id === modelId);
    const priceText = mod?.price
      ? `${mod.price.perOutput} ${mod.price.currency} (${mod.price.version} · ${mod.price.source})`
      : text('modelVendorNoPrice');
    const fileDesc = activeConvertAsset ? `${activeConvertAsset.name} (${(activeConvertAsset.sizeBytes / 1024).toFixed(1)} KB)` : '';
    byId('mc-vendor-disclosure').textContent =
      `${text('modelVendorUploadNotice')}: ${fileDesc} · ${text('modelVendorCostNotice')}: ${priceText} · ${text('modelVendorOutputNotice')}: ${target.toUpperCase()} (≤ 48 MiB)`;
    byId('mc-create-vendor-node').disabled = !channelId || !modelId;
  }

  byId('mc-target').addEventListener('change', renderConvertSupport);
  byId('mc-lossy-confirm').addEventListener('change', () => {
    const sup = activeConvertInspect?.targetSupport.find((s) => s.format === byId('mc-target').value);
    byId('mc-apply').disabled = !sup?.supported || (sup.lossy && !byId('mc-lossy-confirm').checked);
  });
  byId('mc-vendor-channel').addEventListener('change', updateVendorDisclosure);
  byId('mc-vendor-model').addEventListener('change', updateVendorDisclosure);
  byId('mc-vendor-format').addEventListener('change', updateVendorDisclosure);

  byId('mc-create-vendor-node').addEventListener('click', () => {
    if (!activeConvertNode) return;
    const channelId = byId('mc-vendor-channel').value;
    const modelId = byId('mc-vendor-model').value;
    const target = byId('mc-vendor-format').value;
    if (!channelId || !modelId) return;
    const simulated = channelId === 'local-simulation';
    const created = addNodes([{
      kind: 'generator',
      x: Math.round(activeConvertNode.x + 280),
      y: Math.round(activeConvertNode.y),
      width: 296,
      height: 240,
      title: `${text('modelVendorNodeTitle')} (${target.toUpperCase()})`,
      generator: {
        category: 'model',
        channel: simulated ? 'local-simulation' : 'provider',
        providerId: simulated ? null : channelId,
        model: modelId,
        count: 1,
        scenario: 'success',
        parameters: JSON.stringify({ taskType: 'convert', targetFormat: target }),
      },
    }]);
    if (created?.[0]) selectNodes?.([activeConvertNode.id, created[0].id]);
    byId('model-convert-dialog').close();
    showNotice?.(text('modelVendorNodeCreated'));
  });

  byId('mc-show-vendor').addEventListener('click', () => {
    byId('mc-vendor-section').hidden = !byId('mc-vendor-section').hidden;
    if (!byId('mc-vendor-section').hidden) updateVendorDisclosure();
  });

  byId('model-convert-form').addEventListener('submit', (event) => {
    event.preventDefault();
    if (!activeConvertAsset || !activeConvertNode) return;
    void run(async () => {
      const targetFormat = byId('mc-target').value;
      const dccPreset = byId('mc-dcc').value;
      const allowLossy = byId('mc-lossy-confirm').checked;
      const res = await call('models.convert', {
        manifestPath: activeManifest(),
        assetId: activeConvertAsset.assetId,
        targetFormat,
        dccPreset,
        allowLossy,
      });
      await addNodes([{
        kind: 'asset',
        assetId: res.asset.assetId,
        x: Math.round(activeConvertNode.x + 270),
        y: Math.round(activeConvertNode.y),
        width: 240,
        height: 210,
      }], res.project);
      byId('model-convert-dialog').close();
      showNotice?.(`${text('modelConvertDone')} (${res.asset.name})`);
    });
  });

  function openConvert(node) {
    const asset = resolveModelAsset(node);
    if (!asset) return;
    activeConvertNode = node;
    activeConvertAsset = asset;
    activeConvertInspect = null;
    byId('mc-source-meta').textContent = `${asset.name} (${(asset.sizeBytes / 1024).toFixed(1)} KB)`;
    byId('mc-support-summary').textContent = text('checkingProvider');
    byId('mc-apply').disabled = true;
    byId('mc-lossy-wrap').hidden = true;
    byId('mc-vendor-section').hidden = true;
    fillModelChannels(byId('mc-vendor-channel'), byId('mc-vendor-model'), false, updateVendorDisclosure);
    openDialog('model-convert-dialog');

    void run(async () => {
      activeConvertInspect = await call('models.inspect', { manifestPath: activeManifest(), assetId: asset.assetId });
      renderConvertSupport();
    });
  }

  // 3. Multi-View Studio Dialog
  function renderMultiViewGrid() {
    const grid = byId('mv-views-grid');
    grid.replaceChildren();
    const imgAssets = [...getAssets().values()].filter((a) => !a.missing && a.kind === 'image');

    multiViews.forEach((slot, idx) => {
      const card = element('div', 'mv-slot-card');
      card.dataset.review = slot.status;

      const head = element('div', 'mv-slot-head');
      const title = element('strong', '', slot.canonical ? text(`mv_${slot.key}`) : slot.label);
      head.append(title);
      if (!slot.canonical) {
        const rm = element('button', 'quiet mv-remove-btn', '×');
        rm.type = 'button';
        rm.disabled = multiBusy;
        rm.onclick = () => { multiViews.splice(idx, 1); renderMultiViewGrid(); };
        head.append(rm);
      }

      const previewBox = element('div', 'mv-slot-preview');
      const asset = slot.assetId ? getAssets().get(slot.assetId) : null;
      if (asset && !asset.missing) {
        const img = element('img');
        img.src = mediaUrl(asset);
        img.alt = asset.name;
        previewBox.append(img);
      } else {
        previewBox.append(element('span', 'subtle', text('mvEmpty')));
      }

      const assetSel = element('select');
      assetSel.disabled = multiBusy;
      assetSel.replaceChildren(
        new Option(text('mvSelectAsset'), ''),
        ...imgAssets.map((a) => new Option(a.name, a.assetId)),
      );
      assetSel.value = slot.assetId ?? '';
      assetSel.onchange = () => {
        slot.assetId = assetSel.value || null;
        if (slot.assetId && slot.status === 'pending') slot.status = 'approved';
        renderMultiViewGrid();
      };

      const actions = element('div', 'mv-slot-actions');
      const approveBtn = element('button', 'quiet', text('mvApprove'));
      approveBtn.type = 'button';
      approveBtn.disabled = multiBusy || !slot.assetId;
      approveBtn.setAttribute('aria-pressed', String(slot.status === 'approved'));
      approveBtn.onclick = () => { slot.status = 'approved'; renderMultiViewGrid(); };

      const rejectBtn = element('button', 'quiet', text('mvReject'));
      rejectBtn.type = 'button';
      rejectBtn.disabled = multiBusy || !slot.assetId;
      rejectBtn.setAttribute('aria-pressed', String(slot.status === 'rejected'));
      rejectBtn.onclick = () => { slot.status = 'rejected'; renderMultiViewGrid(); };

      const regenBtn = element('button', 'secondary', text('mvRegenerate'));
      regenBtn.type = 'button';
      regenBtn.disabled = multiBusy;
      regenBtn.onclick = () => void runMultiViewBatch([slot]);

      actions.append(approveBtn, rejectBtn, regenBtn);
      card.append(head, previewBox, assetSel, actions);
      grid.append(card);
    });
    updateMultiViewCompatibility();
  }

  function updateMultiViewCompatibility() {
    const channelId = byId('mv-3d-channel').value;
    const modelId = byId('mv-3d-model').value;
    const approved = multiViews.filter((v) => v.assetId && v.status === 'approved');
    const warnEl = byId('mv-compat-warning');
    const confirmWrap = byId('mv-compat-confirm-wrap');
    const confirmCheck = byId('mv-compat-confirm');
    const submitBtn = byId('mv-submit-3d');

    if (!approved.length || !channelId || !modelId) {
      warnEl.hidden = true;
      confirmWrap.hidden = true;
      submitBtn.disabled = !approved.length || !channelId || !modelId || multiBusy;
      return;
    }

    let mismatchReason = '';
    if (channelId !== 'local-simulation') {
      const prof = profiles('model').find((p) => p.id === channelId);
      const mod = prof?.models?.find((m) => m.id === modelId);
      if (mod?.workflow) {
        const imgBindings = (mod.bindings ?? []).filter((b) => b.source === 'image').length;
        if (imgBindings !== approved.length) {
          mismatchReason = `${text('mvCompatMismatchWorkflow')} (${approved.length} vs ${imgBindings})`;
        }
      } else if (approved.length > 1 && prof?.api?.requestTemplate && !/\{\{(asset:2|assetUri:2|image|images|assets)[?|}]/.test(prof.api.requestTemplate)) {
        mismatchReason = `${text('mvCompatMismatchApi')} (${approved.length})`;
      }
    }

    warnEl.hidden = !mismatchReason;
    warnEl.textContent = mismatchReason;
    confirmWrap.hidden = !mismatchReason;
    if (!mismatchReason) confirmCheck.checked = false;
    submitBtn.disabled = multiBusy || (!!mismatchReason && !confirmCheck.checked);
  }

  async function runMultiViewBatch(targetSlots) {
    if (!targetSlots.length || multiBusy) return;
    const promptBase = byId('mv-prompt').value.trim() || '3D character orthographic turnaround';
    const imgChannel = byId('mv-img-channel').value;
    const imgModel = byId('mv-img-model').value;
    if (!imgChannel || !imgModel) { showNotice?.(text('modelNeeded')); return; }

    multiBusy = true;
    renderMultiViewGrid();
    try {
      await run(async () => {
        const baseX = 160, baseY = 160;
        const nodesToAdd = [];
        const batchSlots = [];
        for (let i = 0; i < targetSlots.length; i++) {
          const slot = targetSlots[i];
          const viewName = slot.canonical ? text(`mv_${slot.key}`) : slot.label;
          const pId = crypto.randomUUID();
          const gId = crypto.randomUUID();
          nodesToAdd.push({
            id: pId,
            kind: 'text',
            x: baseX,
            y: baseY + i * 210,
            width: 240,
            height: 140,
            textRole: 'positive',
            text: `${promptBase}, ${viewName} view`,
          }, {
            id: gId,
            kind: 'generator',
            x: baseX + 270,
            y: baseY + i * 210,
            width: 290,
            height: 190,
            title: `MV · ${viewName}`,
            generator: {
              category: 'image',
              channel: imgChannel === 'local-simulation' ? 'local-simulation' : 'provider',
              providerId: imgChannel === 'local-simulation' ? null : imgChannel,
              model: imgModel,
              count: 1,
              scenario: 'success',
              parameters: null,
            },
          });
          batchSlots.push([slot, pId, gId]);
        }
        addNodes(nodesToAdd);
        await saveCanvas();
        const tasks = await submitAndWait(batchSlots.flatMap(([, tId, gId]) => [tId, gId]));
        for (const [slot, , gId] of batchSlots) {
          const done = tasks.find((t) => t.generatorId === gId);
          const outAsset = done?.outputs?.find((o) => o.assetId)?.assetId ?? null;
          if (outAsset) {
            slot.assetId = outAsset;
            slot.status = 'approved';
          }
        }
      });
    } finally {
      multiBusy = false;
      renderMultiViewGrid();
    }
  }

  byId('mv-3d-channel').addEventListener('change', updateMultiViewCompatibility);
  byId('mv-3d-model').addEventListener('change', updateMultiViewCompatibility);
  byId('mv-compat-confirm').addEventListener('change', updateMultiViewCompatibility);

  byId('mv-add-custom').addEventListener('click', () => {
    const label = byId('mv-custom-name').value.trim();
    if (!label) return;
    byId('mv-custom-name').value = '';
    multiViews.push({ key: `custom-${Date.now()}`, canonical: false, label, assetId: null, status: 'pending' });
    renderMultiViewGrid();
  });
  byId('mv-complete-missing').addEventListener('click', () => {
    void runMultiViewBatch(multiViews.filter((v) => !v.assetId));
  });
  byId('mv-regen-rejected').addEventListener('click', () => {
    void runMultiViewBatch(multiViews.filter((v) => v.status === 'rejected'));
  });
  byId('mv-submit-3d').addEventListener('click', () => {
    const approved = multiViews.filter((v) => v.assetId && v.status === 'approved');
    const channelId = byId('mv-3d-channel').value;
    const modelId = byId('mv-3d-model').value;
    if (!approved.length || !channelId || !modelId) return;
    void run(async () => {
      const groupId = crypto.randomUUID();
      const colW = 240, rowH = 190;
      const startX = 120, startY = 120;
      const cols = Math.min(3, approved.length);
      const rows = Math.ceil(approved.length / cols);
      const groupNode = {
        id: groupId,
        kind: 'group',
        title: text('multiView'),
        x: startX - 22,
        y: startY - 58,
        width: cols * colW + 44,
        height: rows * rowH + 80,
      };
      const assetNodes = approved.map((v, i) => ({
        kind: 'asset',
        groupId,
        title: v.canonical ? text(`mv_${v.key}`) : v.label,
        assetId: v.assetId,
        x: startX + (i % cols) * colW,
        y: startY + Math.floor(i / cols) * rowH,
        width: 220,
        height: 164,
      }));
      const simulated = channelId === 'local-simulation';
      const genNode = {
        kind: 'generator',
        x: startX + cols * colW + 60,
        y: startY,
        width: 310,
        height: 250,
        title: text('mv3dGeneratorTitle'),
        generator: {
          category: 'model',
          channel: simulated ? 'local-simulation' : 'provider',
          providerId: simulated ? null : channelId,
          model: modelId,
          count: 1,
          scenario: 'success',
          parameters: JSON.stringify({ texture: true }),
        },
      };
      const placed = await addNodes([groupNode, ...assetNodes, genNode]);
      const createdAssets = placed.slice(1, 1 + assetNodes.length);
      const createdGen = placed[placed.length - 1];
      selectNodes?.([...createdAssets.map((n) => n.id), createdGen.id]);
      byId('multiview-dialog').close();
      showNotice?.(text('mvStagedFor3d'));
    });
  });

  function openMultiView(selectedNodes = []) {
    const imgAssets = selectedNodes
      .filter((n) => (n.kind === 'asset' || n.kind === 'task-output') && n.assetId)
      .map((n) => ({ node: n, asset: getAssets().get(n.assetId) }))
      .filter(({ asset }) => asset && !asset.missing && asset.kind === 'image');

    multiViews = CANONICAL_VIEWS.map((key, idx) => ({
      key,
      canonical: true,
      label: key,
      assetId: imgAssets[idx]?.asset.assetId ?? null,
      status: imgAssets[idx] ? 'approved' : 'pending',
    }));
    fillImageChannels(byId('mv-img-channel'), byId('mv-img-model'));
    fillModelChannels(byId('mv-3d-channel'), byId('mv-3d-model'), true, updateMultiViewCompatibility);
    byId('mv-compat-confirm').checked = false;
    renderMultiViewGrid();
    openDialog('multiview-dialog');
  }

  function createModelOperationNode(sourceNode, taskType) {
    const asset = resolveModelAsset(sourceNode);
    if (!asset) return;
    const titleKey = `modelOp_${taskType}`;
    const created = addNodes([{
      kind: 'generator',
      x: Math.round(sourceNode.x + 280),
      y: Math.round(sourceNode.y),
      width: 300,
      height: 240,
      title: text(titleKey),
      generator: {
        category: 'model',
        channel: 'local-simulation',
        model: null,
        count: 1,
        scenario: 'success',
        parameters: JSON.stringify({ taskType }),
      },
    }]);
    if (created?.[0]) selectNodes?.([sourceNode.id, created[0].id]);
  }

  return {
    isModelNode: (node) => !!resolveModelAsset(node),
    openInspector,
    openConvert,
    openMultiView,
    createModelOperationNode,
  };
}
