import { getVideoCapabilities } from './video-capabilities.mjs';

function mediaUrl(asset, { poster = false, proxy = false } = {}) {
  const params = [];
  if (poster) params.push('poster=1');
  if (proxy) params.push('proxy=1');
  if (asset?.sha256) params.push(`v=${encodeURIComponent(asset.sha256)}`);
  const query = params.length ? `?${params.join('&')}` : '';
  return `https://media.apeiform.local.invalid/${asset.assetId}${query}`;
}

function formatClock(seconds) {
  const safe = Number.isFinite(seconds) && seconds > 0 ? seconds : 0;
  const mins = Math.floor(safe / 60);
  const secs = Math.floor(safe % 60);
  const tenths = Math.floor((safe * 10) % 10);
  return `${String(mins).padStart(2, '0')}:${String(secs).padStart(2, '0')}.${tenths}`;
}

function formatBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

function unloadMedia(el) {
  if (!el) return;
  try { el.pause(); } catch {}
  try {
    el.removeAttribute('src');
    el.load();
  } catch {}
}

function strokeMaskSegment(ctx, x0, y0, x1, y1, radius, erase) {
  ctx.save();
  ctx.globalCompositeOperation = erase ? 'destination-out' : 'source-over';
  ctx.strokeStyle = '#ffffff';
  ctx.fillStyle = '#ffffff';
  ctx.lineWidth = Math.max(2, radius * 2);
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  ctx.beginPath();
  ctx.moveTo(x0, y0);
  ctx.lineTo(x1, y1);
  ctx.stroke();
  ctx.restore();
}

export function createVideoTools({
  byId,
  call,
  run,
  text,
  element,
  openDialog,
  profiles,
  activeManifest,
  getAssets,
  getScene,
  addNodes,
  selectNodes,
  saveCanvas,
  submitAndWait,
  applyProjectSnapshot,
  detachDeletedAsset,
  showNotice,
}) {
  let busy = false;
  let playerState = null;
  let editState = null;
  let extendState = null;
  let enhanceState = null;
  let roughCutState = null;
  let convertState = null;
  let compareState = null;
  let audioState = null;
  let deleteState = null;

  function resolveAsset(node, expectedKind = null) {
    if (!node?.assetId) return null;
    const asset = getAssets().get(node.assetId);
    if (!asset || asset.missing) return null;
    if (expectedKind && asset.kind !== expectedKind) return null;
    return asset;
  }

  function allProjectAssets(kind) {
    return [...getAssets().values()].filter((asset) => !asset.missing && asset.kind === kind);
  }

  function fillVideoChannels(channelSel, modelSel, onSync = null) {
    const available = profiles('video');
    const items = [['local-simulation', text('simulation')], ...available.map((p) => [p.id, p.name])];
    const prevChannel = channelSel.value;
    channelSel.replaceChildren(...items.map(([id, name]) => new Option(name, id)));
    if (prevChannel && items.some(([id]) => id === prevChannel)) channelSel.value = prevChannel;

    const syncModels = () => {
      const provider = available.find((p) => p.id === channelSel.value);
      const models = channelSel.value === 'local-simulation'
        ? [{ id: 'sim-standard', name: 'Sim Standard' }, { id: 'sim-fast', name: 'Sim Fast' }]
        : (provider?.models ?? []);
      modelSel.replaceChildren(new Option(text('chooseModel'), ''), ...models.map((m) => new Option(m.name || m.id, m.id)));
      if (models.length) modelSel.value = models[0].id;
      onSync?.(provider, modelSel.value);
    };
    channelSel.onchange = syncModels;
    modelSel.onchange = () => {
      const provider = available.find((p) => p.id === channelSel.value);
      onSync?.(provider, modelSel.value);
    };
    syncModels();
  }

  function placeAssetNodesBeside(sourceNode, newAssets, extraFields = {}) {
    if (!Array.isArray(newAssets) || !newAssets.length) return [];
    const baseX = sourceNode ? sourceNode.x + sourceNode.width + 36 : 80;
    const baseY = sourceNode ? sourceNode.y : 80;
    const specs = newAssets.map((asset, idx) => ({
      kind: 'asset',
      assetId: asset.assetId,
      title: asset.name,
      x: baseX + (idx % 2) * 290,
      y: baseY + Math.floor(idx / 2) * 220,
      width: asset.kind === 'audio' ? 280 : 270,
      height: asset.kind === 'audio' ? 182 : 210,
      ...extraFields,
    }));
    const created = addNodes(specs);
    void saveCanvas();
    return created;
  }

  function createIndependentVideoNode(taskType, sourceNode, asset, options = {}) {
    const available = profiles('video');
    const chosenChannel = options.channel || available[0]?.id || 'local-simulation';
    const simulated = !chosenChannel || chosenChannel === 'local-simulation';
    const provider = simulated ? null : available.find((p) => p.id === chosenChannel);
    const chosenModel = options.model || (simulated ? 'sim-standard' : (provider?.models?.[0]?.id || ''));
    const caps = getVideoCapabilities(provider, chosenModel);
    const params = {
      ...caps.defaults,
      taskType,
      ...(options.parameters ?? {}),
    };
    const titlePrefix = text(`videoOp_${taskType}`);
    const title = asset ? `${titlePrefix} · ${asset.name}` : titlePrefix;
    const bx = sourceNode ? sourceNode.x + sourceNode.width + 44 : 120;
    const by = sourceNode ? sourceNode.y : 120;

    const specs = [];
    const promptText = options.prompt?.trim();
    if (promptText) {
      specs.push({
        kind: 'text',
        textRole: 'positive',
        text: promptText,
        x: bx,
        y: by - 140,
        width: 280,
        height: 116,
      });
    }
    specs.push({
      kind: 'generator',
      title,
      x: bx,
      y: by,
      width: 340,
      height: 290,
      generator: {
        category: 'video',
        channel: simulated ? 'local-simulation' : 'provider',
        providerId: simulated ? null : chosenChannel,
        model: chosenModel || null,
        count: 1,
        scenario: 'success',
        parameters: JSON.stringify(params),
      },
    });
    const created = addNodes(specs);
    const generatorNode = created[created.length - 1] ?? null;
    const selectionIds = [
      ...(sourceNode ? [sourceNode.id] : []),
      ...created.map((n) => n.id),
    ];
    if (selectionIds.length > 1) selectNodes(selectionIds);
    void saveCanvas();
    return { generatorNode, created, selectionIds };
  }

  async function ensureProxyAndReload(asset, videoEl, badgeEl) {
    const manifestPath = activeManifest();
    if (!manifestPath || !asset) return false;
    try {
      const res = await call('videos.proxy', { manifestPath, assetId: asset.assetId });
      if (res?.ready && videoEl) {
        const wasPlaying = !videoEl.paused;
        const pos = videoEl.currentTime || 0;
        videoEl.src = mediaUrl(asset, { proxy: true });
        videoEl.load();
        videoEl.onloadedmetadata = () => {
          if (pos > 0) videoEl.currentTime = Math.min(pos, videoEl.duration || pos);
          if (wasPlaying) void videoEl.play().catch(() => {});
        };
        if (badgeEl) badgeEl.textContent = text('videoProxyBadge');
        return true;
      }
    } catch {}
    return false;
  }

  // ---- 1. Video Player + Frame Extraction ----
  async function openVideoPlayer(node, assetArg = null) {
    const asset = assetArg || resolveAsset(node, 'video');
    if (!asset) return;
    const dialog = byId('video-player-dialog');
    const vid = byId('vp-video');
    const titleEl = byId('vp-title');
    const metaEl = byId('vp-meta');
    const proxyBadge = byId('vp-proxy-badge');
    const proxyBtn = byId('vp-use-proxy');
    const playBtn = byId('vp-play');
    const seekEl = byId('vp-seek');
    const timeEl = byId('vp-time');
    const muteBtn = byId('vp-mute');
    const speedSel = byId('vp-speed');
    const modeSel = byId('vp-extract-mode');
    const specRow = byId('vp-specific-row');
    const specInput = byId('vp-specific-input');
    const countRow = byId('vp-count-row');
    const countInput = byId('vp-count-input');
    const prefixInput = byId('vp-prefix');
    const statusEl = byId('vp-status');

    titleEl.textContent = asset.name;
    metaEl.textContent = `${formatBytes(asset.sizeBytes)} · ${text('inspectingMedia')}`;
    proxyBadge.hidden = true;
    proxyBtn.hidden = true;
    statusEl.textContent = '';
    prefixInput.value = asset.name.replace(/\.[^.]+$/, '');
    speedSel.value = '1';

    playerState = { node, asset, fps: 24, duration: 0, usingProxy: false };
    vid.src = mediaUrl(asset);
    vid.playbackRate = 1;
    vid.muted = false;

    const syncModeRows = () => {
      specRow.hidden = modeSel.value !== 'specific';
      countRow.hidden = modeSel.value !== 'equidistant';
    };
    modeSel.onchange = syncModeRows;
    syncModeRows();

    const syncTimeUi = () => {
      const dur = Number.isFinite(vid.duration) && vid.duration > 0 ? vid.duration : (playerState?.duration || 0);
      if (dur > 0) {
        seekEl.value = String(Math.round((vid.currentTime / dur) * 1000));
      } else {
        seekEl.value = '0';
      }
      timeEl.textContent = `${formatClock(vid.currentTime)} / ${formatClock(dur)}`;
      playBtn.textContent = vid.paused ? text('play') : text('pause');
      muteBtn.textContent = vid.muted ? text('unmute') : text('mute');
    };
    vid.ontimeupdate = syncTimeUi;
    vid.onloadedmetadata = syncTimeUi;
    vid.onplay = syncTimeUi;
    vid.onpause = syncTimeUi;
    vid.onerror = async () => {
      if (playerState && !playerState.usingProxy) {
        playerState.usingProxy = true;
        statusEl.textContent = text('videoGeneratingProxy');
        await ensureProxyAndReload(asset, vid, proxyBadge);
        proxyBadge.hidden = false;
        statusEl.textContent = '';
      }
    };

    playBtn.onclick = () => {
      if (vid.paused) void vid.play().catch(() => {});
      else vid.pause();
    };
    muteBtn.onclick = () => {
      vid.muted = !vid.muted;
      syncTimeUi();
    };
    speedSel.onchange = () => {
      vid.playbackRate = Number(speedSel.value) || 1;
    };
    seekEl.oninput = () => {
      const dur = Number.isFinite(vid.duration) && vid.duration > 0 ? vid.duration : (playerState?.duration || 0);
      if (dur > 0) vid.currentTime = (Number(seekEl.value) / 1000) * dur;
    };
    byId('vp-prev-frame').onclick = () => {
      vid.pause();
      const step = 1 / (playerState?.fps || 24);
      vid.currentTime = Math.max(0, vid.currentTime - step);
    };
    byId('vp-next-frame').onclick = () => {
      vid.pause();
      const step = 1 / (playerState?.fps || 24);
      const dur = Number.isFinite(vid.duration) ? vid.duration : Infinity;
      vid.currentTime = Math.min(dur, vid.currentTime + step);
    };
    proxyBtn.onclick = async () => {
      if (!playerState) return;
      playerState.usingProxy = true;
      statusEl.textContent = text('videoGeneratingProxy');
      const ok = await ensureProxyAndReload(asset, vid, proxyBadge);
      proxyBadge.hidden = !ok;
      proxyBtn.hidden = ok;
      statusEl.textContent = ok ? text('videoProxyReady') : '';
    };
    byId('vp-extract-btn').onclick = async () => {
      if (busy || !playerState) return;
      const manifestPath = activeManifest();
      if (!manifestPath) return;
      const mode = modeSel.value;
      const req = {
        manifestPath,
        assetId: asset.assetId,
        mode,
        timestampSeconds: mode === 'current' ? vid.currentTime : null,
        timestamps: null,
        frameIndices: null,
        count: mode === 'equidistant' ? Math.max(2, Math.min(16, Number(countInput.value) || 4)) : null,
        outputPrefix: prefixInput.value.trim() || null,
      };
      if (mode === 'specific') {
        const tokens = specInput.value.split(/[,;\s]+/).map((s) => s.trim()).filter(Boolean);
        const ts = [];
        const frames = [];
        for (const tok of tokens) {
          if (/^f\d+$/i.test(tok)) frames.push(Number(tok.slice(1)));
          else {
            const num = Number(tok);
            if (Number.isFinite(num) && num >= 0) ts.push(num);
          }
        }
        if (ts.length) req.timestamps = ts;
        else if (frames.length) req.frameIndices = frames;
        else {
          statusEl.textContent = text('videoExtractSpecificHint');
          return;
        }
      }
      busy = true;
      statusEl.textContent = text('videoExtractingFrames');
      try {
        const res = await call('videos.extractFrames', req);
        applyProjectSnapshot(res.project);
        placeAssetNodesBeside(node, res.assets);
        statusEl.textContent = text('videoFramesExtracted').replace('{count}', String(res.assets?.length || 0));
      } catch (err) {
        statusEl.textContent = err?.message || text('operationFailed');
      } finally {
        busy = false;
      }
    };

    openDialog('video-player-dialog');
    syncTimeUi();

    try {
      const inspect = await call('media.inspect', { manifestPath: activeManifest(), assetId: asset.assetId });
      if (playerState?.asset.assetId === asset.assetId) {
        playerState.fps = inspect.fps > 0.1 ? inspect.fps : 24;
        playerState.duration = inspect.durationSeconds || 0;
        const parts = [
          `${inspect.width}×${inspect.height}`,
          `${playerState.fps.toFixed(2)} fps`,
          `${formatClock(inspect.durationSeconds)}`,
          inspect.videoCodec || '-',
          inspect.hasAudio ? `${inspect.audioCodec || 'audio'}` : text('noAudio'),
          formatBytes(inspect.sizeBytes),
        ];
        metaEl.textContent = parts.join(' · ');
        if (inspect.needsProxy) {
          proxyBtn.hidden = false;
          if (inspect.proxyReady) {
            proxyBadge.hidden = false;
            playerState.usingProxy = true;
            vid.src = mediaUrl(asset, { proxy: true });
          }
        }
        syncTimeUi();
      }
    } catch (err) {
      metaEl.textContent = err?.message || formatBytes(asset.sizeBytes);
    }

    dialog.onclose = () => {
      unloadMedia(vid);
      playerState = null;
    };
  }

  // ---- 2. Video Edit + Keyframe Mask Editor + Local Tracking ----
  async function openVideoEdit(node, assetArg = null) {
    const asset = assetArg || resolveAsset(node, 'video');
    if (!asset) return;
    const dialog = byId('video-edit-dialog');
    const vid = byId('ve-video');
    const canvas = byId('ve-mask-canvas');
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    const seekEl = byId('ve-seek');
    const timeEl = byId('ve-time');
    const brushRange = byId('ve-brush-size');
    const eraseBtn = byId('ve-erase-toggle');
    const kfListEl = byId('ve-keyframe-list');
    const exportVidCheck = byId('ve-export-mask-video');
    const targetFpsSel = byId('ve-track-fps');
    const channelSel = byId('ve-channel');
    const modelSel = byId('ve-model');
    const promptEl = byId('ve-prompt');
    const statusEl = byId('ve-status');

    editState = {
      node,
      asset,
      fps: 24,
      duration: 0,
      width: 640,
      height: 360,
      erase: false,
      drawing: false,
      lastPt: null,
      keyframes: [],
      trackedMaskVideoAssetId: null,
      trackedMaskAssetId: null,
    };

    fillVideoChannels(channelSel, modelSel);
    promptEl.value = '';
    statusEl.textContent = '';
    eraseBtn.setAttribute('aria-pressed', 'false');
    canvas.width = 640;
    canvas.height = 360;
    ctx.clearRect(0, 0, canvas.width, canvas.height);

    const renderKeyframes = () => {
      if (!editState) return;
      if (!editState.keyframes.length) {
        kfListEl.replaceChildren(element('p', 'subtle', text('videoNoKeyframes')));
        return;
      }
      const rows = editState.keyframes.map((kf, idx) => {
        const row = element('div', 'kf-chip');
        const label = element('button', 'quiet', `${formatClock(kf.timestampSeconds)} (#${kf.frameIndex})`);
        label.type = 'button';
        label.onclick = () => {
          vid.pause();
          vid.currentTime = kf.timestampSeconds;
          const img = new Image();
          img.onload = () => {
            ctx.clearRect(0, 0, canvas.width, canvas.height);
            ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
          };
          img.src = `data:image/png;base64,${kf.maskPngBase64}`;
        };
        const del = element('button', 'quiet', '×');
        del.type = 'button';
        del.onclick = () => {
          editState.keyframes.splice(idx, 1);
          renderKeyframes();
        };
        row.append(label, del);
        return row;
      });
      kfListEl.replaceChildren(...rows);
    };
    renderKeyframes();

    vid.src = mediaUrl(asset);
    vid.muted = true;
    const syncTime = () => {
      const dur = Number.isFinite(vid.duration) && vid.duration > 0 ? vid.duration : (editState?.duration || 0);
      seekEl.value = dur > 0 ? String(Math.round((vid.currentTime / dur) * 1000)) : '0';
      timeEl.textContent = `${formatClock(vid.currentTime)} / ${formatClock(dur)}`;
    };
    vid.ontimeupdate = syncTime;
    vid.onloadedmetadata = () => {
      if (vid.videoWidth > 0 && vid.videoHeight > 0 && editState) {
        editState.width = vid.videoWidth;
        editState.height = vid.videoHeight;
        canvas.width = Math.min(960, vid.videoWidth);
        canvas.height = Math.max(120, Math.round(canvas.width * (vid.videoHeight / vid.videoWidth)));
      }
      syncTime();
    };
    vid.onerror = () => ensureProxyAndReload(asset, vid);

    byId('ve-play').onclick = () => {
      if (vid.paused) void vid.play().catch(() => {});
      else vid.pause();
    };
    seekEl.oninput = () => {
      const dur = Number.isFinite(vid.duration) && vid.duration > 0 ? vid.duration : (editState?.duration || 0);
      if (dur > 0) vid.currentTime = (Number(seekEl.value) / 1000) * dur;
    };
    eraseBtn.onclick = () => {
      if (!editState) return;
      editState.erase = !editState.erase;
      eraseBtn.setAttribute('aria-pressed', String(editState.erase));
    };
    byId('ve-clear-mask').onclick = () => {
      ctx.clearRect(0, 0, canvas.width, canvas.height);
    };

    const canvasPoint = (evt) => {
      const rect = canvas.getBoundingClientRect();
      return {
        x: ((evt.clientX - rect.left) / Math.max(1, rect.width)) * canvas.width,
        y: ((evt.clientY - rect.top) / Math.max(1, rect.height)) * canvas.height,
      };
    };
    canvas.onpointerdown = (evt) => {
      if (!editState) return;
      evt.preventDefault();
      canvas.setPointerCapture(evt.pointerId);
      editState.drawing = true;
      const pt = canvasPoint(evt);
      editState.lastPt = pt;
      strokeMaskSegment(ctx, pt.x, pt.y, pt.x + 0.1, pt.y + 0.1, Number(brushRange.value) || 14, editState.erase);
    };
    canvas.onpointermove = (evt) => {
      if (!editState?.drawing || !editState.lastPt) return;
      const pt = canvasPoint(evt);
      strokeMaskSegment(ctx, editState.lastPt.x, editState.lastPt.y, pt.x, pt.y, Number(brushRange.value) || 14, editState.erase);
      editState.lastPt = pt;
    };
    canvas.onpointerup = canvas.onpointercancel = () => {
      if (editState) {
        editState.drawing = false;
        editState.lastPt = null;
      }
    };

    byId('ve-add-keyframe').onclick = () => {
      if (!editState) return;
      const pixels = ctx.getImageData(0, 0, canvas.width, canvas.height).data;
      let nonEmpty = false;
      for (let i = 3; i < pixels.length; i += 4) {
        if (pixels[i] > 10) { nonEmpty = true; break; }
      }
      if (!nonEmpty) {
        statusEl.textContent = text('videoPaintMaskFirst');
        return;
      }
      const base64 = canvas.toDataURL('image/png').split(',')[1];
      const ts = Number((vid.currentTime || 0).toFixed(3));
      const frameIndex = Math.max(0, Math.round(ts * (editState.fps || 24)));
      const existing = editState.keyframes.findIndex((k) => Math.abs(k.timestampSeconds - ts) < 0.04);
      const item = { timestampSeconds: ts, frameIndex, maskPngBase64: base64 };
      if (existing >= 0) editState.keyframes[existing] = item;
      else editState.keyframes.push(item);
      editState.keyframes.sort((a, b) => a.timestampSeconds - b.timestampSeconds);
      renderKeyframes();
      statusEl.textContent = text('videoKeyframeSaved');
    };

    byId('ve-run-track').onclick = async () => {
      if (busy || !editState) return;
      const manifestPath = activeManifest();
      if (!manifestPath) return;
      if (!editState.keyframes.length) {
        byId('ve-add-keyframe').click();
        if (!editState.keyframes.length) return;
      }
      busy = true;
      statusEl.textContent = text('videoTrackingMask');
      try {
        const res = await call('videos.trackMask', {
          manifestPath,
          assetId: asset.assetId,
          keyframes: editState.keyframes,
          targetFps: Number(targetFpsSel.value) || null,
          exportMaskVideo: exportVidCheck.checked,
          outputName: null,
        });
        applyProjectSnapshot(res.project);
        const createdAssets = [];
        if (res.maskVideoAsset) {
          editState.trackedMaskVideoAssetId = res.maskVideoAsset.assetId;
          createdAssets.push(res.maskVideoAsset);
        }
        if (res.keyframeMaskAssets?.length) {
          editState.trackedMaskAssetId = res.keyframeMaskAssets[0].assetId;
          createdAssets.push(...res.keyframeMaskAssets);
        }
        placeAssetNodesBeside(node, createdAssets);
        statusEl.textContent = text('videoMaskTracked')
          .replace('{frames}', String(res.propagatedFrameCount || 0));
      } catch (err) {
        statusEl.textContent = err?.message || text('operationFailed');
      } finally {
        busy = false;
      }
    };

    byId('ve-place-node').onclick = () => {
      if (!editState) return;
      createIndependentVideoNode('video_edit', node, asset, {
        channel: channelSel.value,
        model: modelSel.value,
        prompt: promptEl.value,
      });
      dialog.close();
    };

    byId('ve-submit-remote').onclick = async () => {
      if (busy || !editState) return;
      const created = createIndependentVideoNode('video_edit', node, asset, {
        channel: channelSel.value,
        model: modelSel.value,
        prompt: promptEl.value,
      });
      if (!created?.generatorNode) return;
      const selIds = [...created.selectionIds];
      if (editState.trackedMaskVideoAssetId || editState.trackedMaskAssetId) {
        const targetMaskId = editState.trackedMaskVideoAssetId || editState.trackedMaskAssetId;
        const maskNode = getScene()?.nodes?.find((n) => n.kind === 'asset' && n.assetId === targetMaskId);
        if (maskNode && !selIds.includes(maskNode.id)) selIds.push(maskNode.id);
      }
      selectNodes(selIds);
      dialog.close();
      await submitAndWait(selIds);
    };

    openDialog('video-edit-dialog');
    try {
      const inspect = await call('media.inspect', { manifestPath: activeManifest(), assetId: asset.assetId });
      if (editState?.asset.assetId === asset.assetId) {
        editState.fps = inspect.fps > 0.1 ? inspect.fps : 24;
        editState.duration = inspect.durationSeconds || 0;
        syncTime();
      }
    } catch {}

    dialog.onclose = () => {
      unloadMedia(vid);
      editState = null;
    };
  }

  // ---- 3. Video Extend Dialog ----
  function openVideoExtend(node, assetArg = null) {
    const asset = assetArg || resolveAsset(node, 'video');
    if (!asset) return;
    const dialog = byId('video-extend-dialog');
    const vid = byId('vx-preview-video');
    const dirSel = byId('vx-direction');
    const secInput = byId('vx-seconds');
    const segInput = byId('vx-segments');
    const channelSel = byId('vx-channel');
    const modelSel = byId('vx-model');
    const promptEl = byId('vx-prompt');
    const statusEl = byId('vx-status');

    extendState = { node, asset };
    fillVideoChannels(channelSel, modelSel);
    promptEl.value = '';
    statusEl.textContent = '';
    vid.src = mediaUrl(asset, { poster: false });
    vid.poster = mediaUrl(asset, { poster: true });
    vid.onerror = () => ensureProxyAndReload(asset, vid);

    const buildOpts = () => ({
      channel: channelSel.value,
      model: modelSel.value,
      prompt: promptEl.value,
      parameters: {
        extendDirection: dirSel.value,
        extendSeconds: Math.max(1, Math.min(30, Number(secInput.value) || 5)),
        extendSegments: Math.max(1, Math.min(8, Math.round(Number(segInput.value) || 1))),
      },
    });

    byId('vx-place-node').onclick = () => {
      createIndependentVideoNode('video_extend', node, asset, buildOpts());
      dialog.close();
    };
    byId('vx-submit-remote').onclick = async () => {
      const created = createIndependentVideoNode('video_extend', node, asset, buildOpts());
      if (!created?.generatorNode) return;
      dialog.close();
      await submitAndWait(created.selectionIds);
    };

    openDialog('video-extend-dialog');
    dialog.onclose = () => {
      unloadMedia(vid);
      extendState = null;
    };
  }

  // ---- 4. Video Enhance Dialog (Local Upscale/Interpolate + Cloud AI) ----
  function openVideoEnhance(node, assetArg = null) {
    const asset = assetArg || resolveAsset(node, 'video');
    if (!asset) return;
    const dialog = byId('video-enhance-dialog');
    const modeSel = byId('vh-mode');
    const localPanel = byId('vh-local-panel');
    const cloudPanel = byId('vh-cloud-panel');
    const localOpSel = byId('vh-local-op');
    const localScaleSel = byId('vh-local-scale');
    const localFpsSel = byId('vh-local-fps');
    const localInterpSel = byId('vh-local-interp');
    const localFmtSel = byId('vh-local-format');
    const localHwCheck = byId('vh-local-hw');
    const localNameInput = byId('vh-local-name');
    const cloudOpSel = byId('vh-cloud-op');
    const cloudChannelSel = byId('vh-cloud-channel');
    const cloudModelSel = byId('vh-cloud-model');
    const cloudScaleSel = byId('vh-cloud-scale');
    const cloudFpsSel = byId('vh-cloud-fps');
    const cloudPromptEl = byId('vh-cloud-prompt');
    const statusEl = byId('vh-status');

    enhanceState = { node, asset };
    fillVideoChannels(cloudChannelSel, cloudModelSel);
    localNameInput.value = `${asset.name.replace(/\.[^.]+$/, '')}-enhanced`;
    cloudPromptEl.value = '';
    statusEl.textContent = '';

    const syncVisibility = () => {
      const isLocal = modeSel.value === 'local';
      localPanel.hidden = !isLocal;
      cloudPanel.hidden = isLocal;
      localScaleSel.closest('.field').hidden = localOpSel.value === 'interpolate';
      const showInterp = localOpSel.value !== 'upscale';
      localFpsSel.closest('.field').hidden = !showInterp;
      localInterpSel.closest('.field').hidden = !showInterp;
      cloudScaleSel.closest('.field').hidden = cloudOpSel.value !== 'video_upscale';
      cloudFpsSel.closest('.field').hidden = cloudOpSel.value !== 'video_interpolate';
    };
    modeSel.onchange = syncVisibility;
    localOpSel.onchange = syncVisibility;
    cloudOpSel.onchange = syncVisibility;
    syncVisibility();

    byId('vh-run').onclick = async () => {
      if (busy || !enhanceState) return;
      const manifestPath = activeManifest();
      if (!manifestPath) return;

      if (modeSel.value === 'cloud') {
        const op = cloudOpSel.value;
        const created = createIndependentVideoNode(op, node, asset, {
          channel: cloudChannelSel.value,
          model: cloudModelSel.value,
          prompt: cloudPromptEl.value,
          parameters: {
            upscaleScale: Number(cloudScaleSel.value) || 2,
            targetFps: Number(cloudFpsSel.value) || 60,
          },
        });
        if (!created?.generatorNode) return;
        dialog.close();
        await submitAndWait(created.selectionIds);
        return;
      }

      busy = true;
      statusEl.textContent = text('videoEnhancingLocal');
      try {
        const res = await call('videos.enhanceLocal', {
          manifestPath,
          assetId: asset.assetId,
          mode: localOpSel.value,
          scale: Number(localScaleSel.value) || 2,
          targetWidth: null,
          targetHeight: null,
          targetFps: localOpSel.value === 'upscale' ? null : (Number(localFpsSel.value) || 60),
          interpolationQuality: localInterpSel.value,
          targetFormat: localFmtSel.value,
          useHardwareAccel: localHwCheck.checked,
          outputName: localNameInput.value.trim() || null,
        });
        applyProjectSnapshot(res.project);
        placeAssetNodesBeside(node, [res.asset]);
        dialog.close();
        showNotice?.(text('videoEnhancedDone'));
      } catch (err) {
        statusEl.textContent = err?.message || text('operationFailed');
      } finally {
        busy = false;
      }
    };

    openDialog('video-enhance-dialog');
    dialog.onclose = () => { enhanceState = null; };
  }

  // ---- 5. Rough-Cut Timeline Dialog (trim/concat/mute/speed only) ----
  async function openRoughCut(items) {
    const valid = (Array.isArray(items) ? items : [items])
      .map((entry) => {
        if (!entry) return null;
        if (entry.asset?.kind === 'video') return entry;
        if (entry.kind === 'video' && entry.assetId) return { node: null, asset: entry };
        if (entry.assetId) {
          const asset = getAssets().get(entry.assetId);
          return asset?.kind === 'video' ? { node: entry, asset } : null;
        }
        return null;
      })
      .filter(Boolean);

    const dialog = byId('video-roughcut-dialog');
    const previewVid = byId('vr-preview-video');
    const clipListEl = byId('vr-clip-list');
    const addAssetSel = byId('vr-add-asset');
    const globalMuteCheck = byId('vr-global-mute');
    const formatSel = byId('vr-format');
    const fpsSel = byId('vr-fps');
    const hwCheck = byId('vr-hw');
    const nameInput = byId('vr-name');
    const summaryEl = byId('vr-summary');
    const statusEl = byId('vr-status');

    roughCutState = {
      anchorNode: valid[0]?.node || null,
      clips: valid.map((item) => ({
        asset: item.asset,
        duration: 5,
        startSeconds: 0,
        endSeconds: 0,
        speed: 1,
        mute: false,
      })),
    };

    const videoAssets = allProjectAssets('video');
    addAssetSel.replaceChildren(...videoAssets.map((a) => new Option(a.name, a.assetId)));
    globalMuteCheck.checked = false;
    nameInput.value = 'roughcut-output';
    statusEl.textContent = '';

    const updateSummary = () => {
      if (!roughCutState) return;
      let total = 0;
      for (const clip of roughCutState.clips) {
        const end = clip.endSeconds > 0 ? clip.endSeconds : clip.duration;
        const len = Math.max(0.1, end - clip.startSeconds);
        total += len / (clip.speed > 0 ? clip.speed : 1);
      }
      summaryEl.textContent = text('videoRoughCutSummary')
        .replace('{count}', String(roughCutState.clips.length))
        .replace('{duration}', formatClock(total));
    };

    const renderClips = () => {
      if (!roughCutState) return;
      if (!roughCutState.clips.length) {
        clipListEl.replaceChildren(element('p', 'subtle', text('videoRoughCutEmpty')));
        updateSummary();
        return;
      }
      const rows = roughCutState.clips.map((clip, idx) => {
        const row = element('div', 'roughcut-row');
        const head = element('div', 'roughcut-row-head');
        const nameBtn = element('button', 'quiet', `${idx + 1}. ${clip.asset.name}`);
        nameBtn.type = 'button';
        nameBtn.onclick = () => {
          previewVid.src = mediaUrl(clip.asset);
          previewVid.onloadedmetadata = () => {
            previewVid.currentTime = clip.startSeconds || 0;
            void previewVid.play().catch(() => {});
          };
          previewVid.onerror = () => ensureProxyAndReload(clip.asset, previewVid);
        };
        const actions = element('div', 'row-actions');
        const up = element('button', 'quiet', '↑');
        up.type = 'button';
        up.disabled = idx === 0;
        up.onclick = () => {
          [roughCutState.clips[idx - 1], roughCutState.clips[idx]] = [roughCutState.clips[idx], roughCutState.clips[idx - 1]];
          renderClips();
        };
        const down = element('button', 'quiet', '↓');
        down.type = 'button';
        down.disabled = idx === roughCutState.clips.length - 1;
        down.onclick = () => {
          [roughCutState.clips[idx + 1], roughCutState.clips[idx]] = [roughCutState.clips[idx], roughCutState.clips[idx + 1]];
          renderClips();
        };
        const rm = element('button', 'quiet', '×');
        rm.type = 'button';
        rm.onclick = () => {
          roughCutState.clips.splice(idx, 1);
          renderClips();
        };
        actions.append(up, down, rm);
        head.append(nameBtn, actions);

        const controls = element('div', 'roughcut-row-fields');
        const startIn = Object.assign(document.createElement('input'), {
          type: 'number', min: '0', step: '0.1', value: String(clip.startSeconds),
          title: text('startSeconds'),
        });
        startIn.oninput = () => { clip.startSeconds = Math.max(0, Number(startIn.value) || 0); updateSummary(); };
        const endIn = Object.assign(document.createElement('input'), {
          type: 'number', min: '0', step: '0.1', value: String(clip.endSeconds),
          title: text('endSeconds'),
        });
        endIn.oninput = () => { clip.endSeconds = Math.max(0, Number(endIn.value) || 0); updateSummary(); };
        const speedSel = document.createElement('select');
        for (const s of [0.5, 0.75, 1, 1.5, 2, 4]) speedSel.add(new Option(`${s}×`, String(s)));
        speedSel.value = String(clip.speed);
        speedSel.onchange = () => { clip.speed = Number(speedSel.value) || 1; updateSummary(); };
        const muteLbl = element('label', 'checkbox-inline');
        const muteIn = Object.assign(document.createElement('input'), { type: 'checkbox', checked: clip.mute });
        muteIn.onchange = () => { clip.mute = muteIn.checked; };
        muteLbl.append(muteIn, document.createTextNode(text('mute')));

        controls.append(
          element('span', 'subtle', `${text('startSec')}:`), startIn,
          element('span', 'subtle', `${text('endSec')}:`), endIn,
          element('span', 'subtle', `${text('speed')}:`), speedSel,
          muteLbl,
        );
        row.append(head, controls);
        return row;
      });
      clipListEl.replaceChildren(...rows);
      updateSummary();
    };

    const loadClipDuration = async (clip) => {
      try {
        const inspect = await call('media.inspect', { manifestPath: activeManifest(), assetId: clip.asset.assetId });
        clip.duration = inspect.durationSeconds > 0 ? Number(inspect.durationSeconds.toFixed(2)) : 5;
        if (clip.endSeconds <= 0) clip.endSeconds = clip.duration;
      } catch {}
    };

    byId('vr-add-btn').onclick = async () => {
      const id = addAssetSel.value;
      const asset = getAssets().get(id);
      if (!asset || !roughCutState) return;
      const clip = { asset, duration: 5, startSeconds: 0, endSeconds: 0, speed: 1, mute: false };
      await loadClipDuration(clip);
      roughCutState.clips.push(clip);
      renderClips();
    };

    byId('vr-run').onclick = async () => {
      if (busy || !roughCutState?.clips.length) return;
      const manifestPath = activeManifest();
      if (!manifestPath) return;
      busy = true;
      statusEl.textContent = text('videoExportingRoughCut');
      try {
        const res = await call('videos.roughCut', {
          manifestPath,
          clips: roughCutState.clips.map((c) => ({
            assetId: c.asset.assetId,
            startSeconds: Math.max(0, c.startSeconds || 0),
            endSeconds: c.endSeconds > 0 ? c.endSeconds : (c.duration || 5),
            speed: c.speed || 1,
            mute: Boolean(c.mute),
          })),
          targetFormat: formatSel.value,
          globalMute: globalMuteCheck.checked,
          useHardwareAccel: hwCheck.checked,
          width: null,
          height: null,
          fps: Number(fpsSel.value) || null,
          outputName: nameInput.value.trim() || null,
        });
        applyProjectSnapshot(res.project);
        placeAssetNodesBeside(roughCutState.anchorNode, [res.asset]);
        dialog.close();
        showNotice?.(text('videoRoughCutDone'));
      } catch (err) {
        statusEl.textContent = err?.message || text('operationFailed');
      } finally {
        busy = false;
      }
    };

    openDialog('video-roughcut-dialog');
    renderClips();
    void Promise.all(roughCutState.clips.map(loadClipDuration)).then(() => {
      if (roughCutState) renderClips();
    });
    if (roughCutState.clips[0]) {
      previewVid.src = mediaUrl(roughCutState.clips[0].asset);
    }

    dialog.onclose = () => {
      unloadMedia(previewVid);
      roughCutState = null;
    };
  }

  // ---- 6. Media Format Converter + Extract Audio ----
  function openMediaConvert(node, assetArg = null, defaultOp = 'convert') {
    const asset = assetArg || resolveAsset(node);
    if (!asset || (asset.kind !== 'video' && asset.kind !== 'audio')) return;
    const dialog = byId('video-convert-dialog');
    const srcInfo = byId('vc-source-info');
    const opRow = byId('vc-op-row');
    const opSel = byId('vc-op');
    const fmtSel = byId('vc-format');
    const qualitySel = byId('vc-quality');
    const resSel = byId('vc-resolution');
    const fpsSel = byId('vc-fps');
    const copyAudioCheck = byId('vc-copy-audio');
    const muteAudioCheck = byId('vc-mute-audio');
    const hwCheck = byId('vc-hw');
    const nameInput = byId('vc-name');
    const statusEl = byId('vc-status');

    convertState = { node, asset };
    srcInfo.textContent = `${asset.name} (${formatBytes(asset.sizeBytes)})`;
    opRow.hidden = asset.kind !== 'video';
    opSel.value = asset.kind === 'video' ? defaultOp : 'convert';
    nameInput.value = `${asset.name.replace(/\.[^.]+$/, '')}-converted`;
    statusEl.textContent = '';

    const populateFormats = () => {
      const isAudioOut = asset.kind === 'audio' || opSel.value === 'extract_audio';
      const formats = isAudioOut
        ? [['wav', 'WAV (PCM 16-bit)'], ['mp3', 'MP3'], ['flac', 'FLAC'], ['ogg', 'OGG Vorbis'], ['m4a', 'M4A (AAC)']]
        : [['mp4', 'MP4 (H.264)'], ['mov', 'MOV'], ['mov_prores', 'MOV ProRes 422'], ['webm', 'WebM (VP9)'], ['mkv', 'MKV'], ['gif', 'Animated GIF']];
      fmtSel.replaceChildren(...formats.map(([v, lbl]) => new Option(lbl, v)));
      const hideVideoOpts = isAudioOut;
      resSel.closest('.field').hidden = hideVideoOpts;
      fpsSel.closest('.field').hidden = hideVideoOpts;
      copyAudioCheck.closest('label').hidden = hideVideoOpts;
      muteAudioCheck.closest('label').hidden = hideVideoOpts;
      hwCheck.closest('label').hidden = hideVideoOpts;
      qualitySel.closest('.field').hidden = opSel.value === 'extract_audio';
    };
    opSel.onchange = populateFormats;
    populateFormats();

    byId('vc-run').onclick = async () => {
      if (busy || !convertState) return;
      const manifestPath = activeManifest();
      if (!manifestPath) return;
      busy = true;
      statusEl.textContent = text('mediaConverting');
      try {
        let res;
        if (opSel.value === 'extract_audio' && asset.kind === 'video') {
          res = await call('videos.extractAudio', {
            manifestPath,
            assetId: asset.assetId,
            targetFormat: fmtSel.value,
            outputName: nameInput.value.trim() || null,
          });
        } else {
          const resPreset = resSel.value;
          const [w, h] = resPreset === '720p' ? [1280, 720]
            : resPreset === '1080p' ? [1920, 1080]
            : resPreset === '4k' ? [3840, 2160]
            : [null, null];
          res = await call('videos.convert', {
            manifestPath,
            assetId: asset.assetId,
            targetFormat: fmtSel.value,
            quality: qualitySel.value,
            copyAudio: copyAudioCheck.checked,
            muteAudio: muteAudioCheck.checked,
            useHardwareAccel: hwCheck.checked,
            width: w,
            height: h,
            fps: Number(fpsSel.value) || null,
            outputName: nameInput.value.trim() || null,
          });
        }
        applyProjectSnapshot(res.project);
        placeAssetNodesBeside(node, [res.asset]);
        dialog.close();
        showNotice?.(text('mediaConvertDone'));
      } catch (err) {
        statusEl.textContent = err?.message || text('operationFailed');
      } finally {
        busy = false;
      }
    };

    openDialog('video-convert-dialog');
    dialog.onclose = () => { convertState = null; };
  }

  // ---- 7. Synced Video Comparison (Side-by-Side + Split Slider + B Time Offset) ----
  function openVideoCompare(itemA, itemB) {
    const videos = allProjectAssets('video');
    if (!videos.length) return;
    const resolveVid = (it, fallbackIdx) => {
      if (it?.asset?.kind === 'video') return it.asset;
      if (it?.assetId) {
        const found = getAssets().get(it.assetId);
        if (found?.kind === 'video') return found;
      }
      return videos[fallbackIdx] ?? videos[0];
    };

    const dialog = byId('video-compare-dialog');
    const selA = byId('vcm-select-a');
    const selB = byId('vcm-select-b');
    const modeSel = byId('vcm-mode');
    const stage = byId('vcm-stage');
    const vidA = byId('vcm-video-a');
    const vidB = byId('vcm-video-b');
    const divider = byId('vcm-divider');
    const splitRange = byId('vcm-split-range');
    const playBtn = byId('vcm-play');
    const seekEl = byId('vcm-seek');
    const timeEl = byId('vcm-time');
    const offsetRange = byId('vcm-offset');
    const offsetNum = byId('vcm-offset-num');
    const muteABtn = byId('vcm-mute-a');
    const muteBBtn = byId('vcm-mute-b');
    const statusEl = byId('vcm-status');

    compareState = {
      assetA: resolveVid(itemA, 0),
      assetB: resolveVid(itemB, videos.length > 1 ? 1 : 0),
      offset: 0,
      splitPct: 50,
    };

    selA.replaceChildren(...videos.map((a) => new Option(a.name, a.assetId)));
    selB.replaceChildren(...videos.map((a) => new Option(a.name, a.assetId)));
    selA.value = compareState.assetA.assetId;
    selB.value = compareState.assetB.assetId;
    offsetRange.value = '0';
    offsetNum.value = '0';
    splitRange.value = '50';
    statusEl.textContent = '';

    const applyMode = () => {
      const isSlider = modeSel.value === 'slider';
      stage.dataset.compareMode = modeSel.value;
      divider.hidden = !isSlider;
      splitRange.closest('.field').hidden = !isSlider;
      if (isSlider) {
        const rightClip = Math.max(0, Math.min(100, 100 - compareState.splitPct));
        vidB.style.clipPath = `inset(0 0 0 ${compareState.splitPct}%)`;
        divider.style.left = `${compareState.splitPct}%`;
        void rightClip;
      } else {
        vidB.style.clipPath = '';
      }
    };

    const syncBToA = (force = false) => {
      if (!compareState) return;
      const durB = Number.isFinite(vidB.duration) && vidB.duration > 0 ? vidB.duration : 0;
      const targetB = Math.max(0, Math.min(durB || Infinity, (vidA.currentTime || 0) + compareState.offset));
      if (force || Math.abs((vidB.currentTime || 0) - targetB) > 0.12) {
        try { vidB.currentTime = targetB; } catch {}
      }
    };

    const syncUi = () => {
      const durA = Number.isFinite(vidA.duration) && vidA.duration > 0 ? vidA.duration : 0;
      seekEl.value = durA > 0 ? String(Math.round((vidA.currentTime / durA) * 1000)) : '0';
      timeEl.textContent = `${formatClock(vidA.currentTime)} / ${formatClock(durA)}`;
      playBtn.textContent = vidA.paused ? text('play') : text('pause');
      muteABtn.textContent = vidA.muted ? `A:${text('muted')}` : `A:${text('sound')}`;
      muteBBtn.textContent = vidB.muted ? `B:${text('muted')}` : `B:${text('sound')}`;
    };

    const loadSources = () => {
      if (!compareState) return;
      vidA.pause();
      vidB.pause();
      vidA.src = mediaUrl(compareState.assetA);
      vidB.src = mediaUrl(compareState.assetB);
      vidA.muted = false;
      vidB.muted = true;
      vidA.onerror = () => ensureProxyAndReload(compareState.assetA, vidA);
      vidB.onerror = () => ensureProxyAndReload(compareState.assetB, vidB);
      syncUi();
    };

    selA.onchange = () => {
      const a = getAssets().get(selA.value);
      if (a && compareState) { compareState.assetA = a; loadSources(); }
    };
    selB.onchange = () => {
      const b = getAssets().get(selB.value);
      if (b && compareState) { compareState.assetB = b; loadSources(); }
    };
    byId('vcm-swap').onclick = () => {
      if (!compareState) return;
      [compareState.assetA, compareState.assetB] = [compareState.assetB, compareState.assetA];
      selA.value = compareState.assetA.assetId;
      selB.value = compareState.assetB.assetId;
      loadSources();
    };
    modeSel.onchange = applyMode;
    splitRange.oninput = () => {
      if (!compareState) return;
      compareState.splitPct = Number(splitRange.value) || 50;
      applyMode();
    };

    let draggingDivider = false;
    divider.onpointerdown = (e) => {
      draggingDivider = true;
      divider.setPointerCapture(e.pointerId);
    };
    divider.onpointermove = (e) => {
      if (!draggingDivider || !compareState) return;
      const rect = stage.getBoundingClientRect();
      const pct = Math.max(0, Math.min(100, ((e.clientX - rect.left) / Math.max(1, rect.width)) * 100));
      compareState.splitPct = Math.round(pct);
      splitRange.value = String(compareState.splitPct);
      applyMode();
    };
    divider.onpointerup = divider.onpointercancel = () => { draggingDivider = false; };

    const updateOffset = (val) => {
      if (!compareState) return;
      const clamped = Math.max(-10, Math.min(10, Number(val) || 0));
      compareState.offset = Number(clamped.toFixed(2));
      offsetRange.value = String(compareState.offset);
      offsetNum.value = String(compareState.offset);
      syncBToA(true);
    };
    offsetRange.oninput = () => updateOffset(offsetRange.value);
    offsetNum.oninput = () => updateOffset(offsetNum.value);

    vidA.ontimeupdate = () => {
      syncUi();
      if (!vidA.paused) syncBToA(false);
    };
    vidA.onloadedmetadata = () => { syncUi(); syncBToA(true); };
    vidB.onloadedmetadata = () => syncBToA(true);

    playBtn.onclick = () => {
      if (vidA.paused) {
        syncBToA(true);
        void vidA.play().catch(() => {});
        void vidB.play().catch(() => {});
      } else {
        vidA.pause();
        vidB.pause();
      }
      syncUi();
    };
    seekEl.oninput = () => {
      const dur = Number.isFinite(vidA.duration) && vidA.duration > 0 ? vidA.duration : 0;
      if (dur > 0) {
        vidA.currentTime = (Number(seekEl.value) / 1000) * dur;
        syncBToA(true);
      }
    };
    byId('vcm-prev-frame').onclick = () => {
      vidA.pause();
      vidB.pause();
      vidA.currentTime = Math.max(0, vidA.currentTime - (1 / 24));
      syncBToA(true);
      syncUi();
    };
    byId('vcm-next-frame').onclick = () => {
      vidA.pause();
      vidB.pause();
      vidA.currentTime = Math.min(vidA.duration || Infinity, vidA.currentTime + (1 / 24));
      syncBToA(true);
      syncUi();
    };
    muteABtn.onclick = () => { vidA.muted = !vidA.muted; syncUi(); };
    muteBBtn.onclick = () => { vidB.muted = !vidB.muted; syncUi(); };
    byId('vcm-proxy-btn').onclick = async () => {
      if (!compareState) return;
      statusEl.textContent = text('videoGeneratingProxy');
      await Promise.all([
        ensureProxyAndReload(compareState.assetA, vidA),
        ensureProxyAndReload(compareState.assetB, vidB),
      ]);
      statusEl.textContent = text('videoProxyReady');
    };

    applyMode();
    loadSources();
    openDialog('video-compare-dialog');

    dialog.onclose = () => {
      unloadMedia(vidA);
      unloadMedia(vidB);
      compareState = null;
    };
  }

  // ---- 8. Audio Inspector + Waveform ----
  function drawWaveform(canvas, peaks, progress = 0) {
    if (!canvas) return;
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const w = Math.max(240, canvas.clientWidth || 480);
    const h = Math.max(60, canvas.clientHeight || 88);
    canvas.width = Math.round(w * dpr);
    canvas.height = Math.round(h * dpr);
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const bars = Array.isArray(peaks) && peaks.length ? peaks : new Array(64).fill(0.15);
    const step = w / bars.length;
    const mid = h / 2;
    const style = getComputedStyle(document.documentElement);
    const activeColor = style.getPropertyValue('--wave-active')?.trim() || style.getPropertyValue('--accent-border')?.trim();
    const idleColor = style.getPropertyValue('--wave-idle')?.trim() || style.getPropertyValue('--border-solid-strong')?.trim();

    for (let i = 0; i < bars.length; i++) {
      const amp = Math.max(0.06, Math.min(1, Number(bars[i]) || 0.06));
      const bh = amp * (h - 10);
      const x = i * step + 0.5;
      const bw = Math.max(1.5, step - 1.5);
      ctx.fillStyle = (i / bars.length) <= progress ? activeColor : idleColor;
      ctx.fillRect(x, mid - bh / 2, bw, bh);
    }
  }

  async function openAudioInspector(node, assetArg = null) {
    const asset = assetArg || resolveAsset(node, 'audio');
    if (!asset) return;
    const dialog = byId('audio-inspector-dialog');
    const titleEl = byId('ai-title');
    const metaEl = byId('ai-meta');
    const waveCanvas = byId('ai-wave-canvas');
    const audioEl = byId('ai-audio');
    const playBtn = byId('ai-play');
    const seekEl = byId('ai-seek');
    const timeEl = byId('ai-time');
    const muteBtn = byId('ai-mute');

    audioState = { node, asset, duration: 0, peaks: [] };
    titleEl.textContent = asset.name;
    metaEl.textContent = `${formatBytes(asset.sizeBytes)} · ${text('inspectingMedia')}`;
    audioEl.src = mediaUrl(asset);

    const syncUi = () => {
      const dur = Number.isFinite(audioEl.duration) && audioEl.duration > 0 ? audioEl.duration : (audioState?.duration || 0);
      const ratio = dur > 0 ? audioEl.currentTime / dur : 0;
      seekEl.value = String(Math.round(ratio * 1000));
      timeEl.textContent = `${formatClock(audioEl.currentTime)} / ${formatClock(dur)}`;
      playBtn.textContent = audioEl.paused ? text('play') : text('pause');
      muteBtn.textContent = audioEl.muted ? text('unmute') : text('mute');
      drawWaveform(waveCanvas, audioState?.peaks, ratio);
    };
    audioEl.ontimeupdate = syncUi;
    audioEl.onloadedmetadata = syncUi;
    audioEl.onplay = syncUi;
    audioEl.onpause = syncUi;

    playBtn.onclick = () => {
      if (audioEl.paused) void audioEl.play().catch(() => {});
      else audioEl.pause();
    };
    muteBtn.onclick = () => { audioEl.muted = !audioEl.muted; syncUi(); };
    seekEl.oninput = () => {
      const dur = Number.isFinite(audioEl.duration) && audioEl.duration > 0 ? audioEl.duration : (audioState?.duration || 0);
      if (dur > 0) audioEl.currentTime = (Number(seekEl.value) / 1000) * dur;
    };
    waveCanvas.onclick = (e) => {
      const dur = Number.isFinite(audioEl.duration) && audioEl.duration > 0 ? audioEl.duration : (audioState?.duration || 0);
      if (dur <= 0) return;
      const rect = waveCanvas.getBoundingClientRect();
      const ratio = Math.max(0, Math.min(1, (e.clientX - rect.left) / Math.max(1, rect.width)));
      audioEl.currentTime = ratio * dur;
    };
    byId('ai-convert-btn').onclick = () => {
      dialog.close();
      openMediaConvert(node, asset, 'convert');
    };

    openDialog('audio-inspector-dialog');
    syncUi();

    try {
      const inspect = await call('media.inspect', { manifestPath: activeManifest(), assetId: asset.assetId });
      if (audioState?.asset.assetId === asset.assetId) {
        audioState.duration = inspect.durationSeconds || 0;
        audioState.peaks = inspect.waveformPeaks || [];
        metaEl.textContent = [
          inspect.audioCodec || inspect.container,
          inspect.audioSampleRate ? `${inspect.audioSampleRate} Hz` : '',
          inspect.audioChannels ? `${inspect.audioChannels}ch` : '',
          formatClock(inspect.durationSeconds),
          formatBytes(inspect.sizeBytes),
        ].filter(Boolean).join(' · ');
        syncUi();
      }
    } catch (err) {
      metaEl.textContent = err?.message || formatBytes(asset.sizeBytes);
    }

    dialog.onclose = () => {
      unloadMedia(audioEl);
      audioState = null;
    };
  }

  // ---- 9. Safe Asset File Deletion Dialog ----
  async function openDeleteAsset(asset, onDeleted = null) {
    if (!asset?.assetId) return;
    const manifestPath = activeManifest();
    if (!manifestPath) return;

    const dialog = byId('asset-delete-dialog');
    const nameEl = byId('ad-name');
    const storageEl = byId('ad-storage');
    const pathEl = byId('ad-path');
    const activeWarnEl = byId('ad-active-warn');
    const refsEl = byId('ad-canvas-refs');
    const histNoteEl = byId('ad-history-note');
    const detachCanvasCheck = byId('ad-detach-canvas');
    const detachHistoryCheck = byId('ad-detach-history');
    const modeSel = byId('ad-mode');
    const errEl = byId('ad-error-note');
    const confirmBtn = byId('ad-confirm');
    const permBtn = byId('ad-confirm-permanent');

    nameEl.textContent = asset.name;
    storageEl.textContent = text('loading');
    pathEl.textContent = '';
    activeWarnEl.hidden = true;
    refsEl.replaceChildren();
    histNoteEl.textContent = '';
    errEl.hidden = true;
    errEl.textContent = '';
    permBtn.hidden = true;
    confirmBtn.disabled = true;

    openDialog('asset-delete-dialog');
    try {
      const plan = await call('assets.inspectDelete', { manifestPath, assetId: asset.assetId });
      deleteState = { asset, plan, onDeleted };

      storageEl.textContent = plan.storageMode === 'reference'
        ? text('assetDeleteExternalNote')
        : text('assetDeleteManagedNote');
      pathEl.textContent = plan.path;

      if (plan.activeTaskCount > 0) {
        activeWarnEl.hidden = false;
        activeWarnEl.textContent = text('assetDeleteBlockedActive').replace('{count}', String(plan.activeTaskCount));
      }

      if (plan.canvasRefs?.length) {
        refsEl.replaceChildren(...plan.canvasRefs.map((ref) =>
          element('li', '', `${ref.canvasName} (${ref.nodeCount})`)
        ));
        detachCanvasCheck.closest('label').hidden = false;
        detachCanvasCheck.checked = false;
      } else {
        refsEl.replaceChildren(element('li', 'subtle', text('assetDeleteNoCanvasRefs')));
        detachCanvasCheck.closest('label').hidden = true;
        detachCanvasCheck.checked = true;
      }

      if (plan.historyRefCount > 0) {
        histNoteEl.textContent = text('assetDeleteHistoryRefs').replace('{count}', String(plan.historyRefCount));
        detachHistoryCheck.closest('label').hidden = false;
        detachHistoryCheck.checked = false;
      } else {
        histNoteEl.textContent = text('assetDeleteNoHistoryRefs');
        detachHistoryCheck.closest('label').hidden = true;
        detachHistoryCheck.checked = true;
      }

      modeSel.closest('.field').hidden = plan.storageMode === 'reference';
      modeSel.value = plan.supportsRecycleBin ? 'recycle' : 'permanent';

      const syncConfirmEnabled = () => {
        const needCanvas = (plan.canvasRefs?.length || 0) > 0 && !detachCanvasCheck.checked;
        const needHist = (plan.historyRefCount || 0) > 0 && !detachHistoryCheck.checked;
        confirmBtn.disabled = busy || plan.activeTaskCount > 0 || needCanvas || needHist;
      };
      detachCanvasCheck.onchange = syncConfirmEnabled;
      detachHistoryCheck.onchange = syncConfirmEnabled;
      syncConfirmEnabled();

      const executeDelete = async (modeOverride = null) => {
        if (busy || !deleteState) return;
        busy = true;
        confirmBtn.disabled = true;
        errEl.hidden = true;
        try {
          const res = await call('assets.delete', {
            manifestPath,
            assetId: asset.assetId,
            detachCanvasRefs: detachCanvasCheck.checked,
            detachHistoryRefs: detachHistoryCheck.checked,
            deleteMode: modeOverride || modeSel.value,
          });
          applyProjectSnapshot(res.project);
          detachDeletedAsset?.(asset.assetId);
          dialog.close();
          onDeleted?.(res);
          showNotice?.(text(`assetDeleteDone_${res.deleteDisposition.replace(/-/g, '_')}`));
        } catch (err) {
          if (err?.code === 'recycle_bin_unavailable') {
            errEl.hidden = false;
            errEl.textContent = err.message || text('recycleBinUnavailable');
            permBtn.hidden = false;
          } else {
            errEl.hidden = false;
            errEl.textContent = err?.message || text('operationFailed');
          }
          syncConfirmEnabled();
        } finally {
          busy = false;
        }
      };

      confirmBtn.onclick = () => executeDelete(null);
      permBtn.onclick = () => executeDelete('permanent');
    } catch (err) {
      errEl.hidden = false;
      errEl.textContent = err?.message || text('operationFailed');
    }

    dialog.onclose = () => { deleteState = null; };
  }

  return {
    openVideoPlayer,
    openVideoEdit,
    openVideoExtend,
    openVideoEnhance,
    openRoughCut,
    openMediaConvert,
    openVideoCompare,
    openAudioInspector,
    openDeleteAsset,
    createIndependentVideoNode,
    drawWaveform,
  };
}
