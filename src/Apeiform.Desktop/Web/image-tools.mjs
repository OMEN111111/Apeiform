function loadImage(url) {
  return new Promise((resolve, reject) => {
    const img = new Image();
    img.crossOrigin = 'anonymous';
    img.decoding = 'async';
    img.onload = () => resolve(img);
    img.onerror = () => reject(new Error('Could not load image asset.'));
    img.src = url;
  });
}

function bytesToBase64(bytes) {
  const chunkSize = 0x8000;
  let binary = '';
  for (let i = 0; i < bytes.length; i += chunkSize) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunkSize));
  }
  return btoa(binary);
}

async function canvasToBase64(canvas, mime, quality) {
  const blob = await new Promise((resolve, reject) => {
    canvas.toBlob((out) => out ? resolve(out) : reject(new Error('Image encoding failed.')), mime, quality);
  });
  return bytesToBase64(new Uint8Array(await blob.arrayBuffer()));
}

function makeCanvas(width, height) {
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  return canvas;
}

function mediaUrl(asset) {
  return `https://media.apeiform.local.invalid/${asset.assetId}${asset.sha256 ? `?v=${encodeURIComponent(asset.sha256)}` : ''}`;
}

export function createImageTools({
  byId, call, run, text, element, openDialog, profiles, activeManifest, getAssets, addNodes, saveCanvas, submitNodes, getCreateAuxNodes, showNotice,
}) {
  const editHistory = [];
  let activeNode = null;
  let lastMaskAssetId = null;

  function resolveAsset(node) {
    if (!node?.assetId) return null;
    const asset = getAssets().get(node.assetId);
    if (!asset || asset.missing || !['image', 'mask'].includes(asset.kind)) return null;
    return asset;
  }

  function fillChannels(channelSelect, modelSelect) {
    const available = profiles('image');
    const items = [['local-simulation', text('simulation')], ...available.map((p) => [p.id, p.name])];
    channelSelect.replaceChildren(...items.map(([id, name]) => new Option(name, id)));
    const syncModels = () => {
      const provider = available.find((p) => p.id === channelSelect.value);
      const models = channelSelect.value === 'local-simulation'
        ? [{ id: 'sim-standard', name: 'Sim Standard' }, { id: 'sim-fast', name: 'Sim Fast' }]
        : (provider?.models ?? []);
      modelSelect.replaceChildren(new Option(text('chooseModel'), ''), ...models.map((m) => new Option(m.name || m.id, m.id)));
      if (models.length) modelSelect.value = models[0].id;
    };
    channelSelect.onchange = syncModels;
    syncModels();
  }

  function nextOrigin(sourceNode, dx = 270, dy = 0) {
    return { x: Math.round((sourceNode?.x ?? 100) + dx), y: Math.round((sourceNode?.y ?? 100) + dy) };
  }

  async function importAndPlace(kind, fileName, dataBase64, sourceNode, dx = 270, dy = 0) {
    const result = await call('assets.importBytes', {
      manifestPath: activeManifest(), kind, fileName, dataBase64,
    });
    const pos = nextOrigin(sourceNode, dx, dy);
    const created = addNodes([{ kind: 'asset', assetId: result.asset.assetId, ...pos, width: 224, height: 164 }]);
    return { asset: result.asset, node: created?.[0] };
  }

  // 1. Preview & Dual Compare
  function openPreviewOrCompare(nodeA, nodeB = null) {
    const assetA = resolveAsset(nodeA);
    if (!assetA) return;
    const assetB = nodeB ? resolveAsset(nodeB) : null;
    const stage = byId('compare-stage');
    const modeBar = byId('compare-mode-bar');
    const sliderRange = byId('compare-slider-range');
    const meta = byId('compare-meta');
    byId('image-compare-title').textContent = text(assetB ? 'compareImages' : 'previewImage');
    modeBar.hidden = !assetB;

    const renderSingle = () => {
      const img = element('img');
      img.src = mediaUrl(assetA);
      img.alt = assetA.name;
      img.onload = () => {
        meta.textContent = `${assetA.name} · ${img.naturalWidth} × ${img.naturalHeight} · ${assetA.relativePath}`;
      };
      stage.replaceChildren(img);
    };

    const renderDual = (mode) => {
      for (const btn of modeBar.querySelectorAll('[data-compare-mode]')) {
        btn.setAttribute('aria-pressed', String(btn.dataset.compareMode === mode));
      }
      sliderRange.hidden = mode !== 'slider';
      if (mode === 'side') {
        const grid = element('div', 'compare-side-grid');
        for (const [node, asset] of [[nodeA, assetA], [nodeB, assetB]]) {
          const item = element('div', 'compare-side-item');
          const img = element('img');
          img.src = mediaUrl(asset);
          img.alt = asset.name;
          item.append(img, element('span', 'subtle', node.title || asset.name));
          grid.append(item);
        }
        stage.replaceChildren(grid);
      } else {
        const box = element('div', 'compare-slider-box');
        const imgB = element('img');
        imgB.src = mediaUrl(assetB);
        imgB.alt = assetB.name;
        const top = element('div', 'compare-slider-top');
        const imgA = element('img');
        imgA.src = mediaUrl(assetA);
        imgA.alt = assetA.name;
        top.append(imgA);
        const updateClip = () => {
          const pct = Number(sliderRange.value);
          top.style.clipPath = `inset(0 ${100 - pct}% 0 0)`;
        };
        sliderRange.oninput = updateClip;
        updateClip();
        box.append(imgB, top);
        stage.replaceChildren(box);
      }
      meta.textContent = `${nodeA.title || assetA.name}  vs  ${nodeB.title || assetB.name}`;
    };

    if (!assetB) renderSingle();
    else {
      for (const btn of modeBar.querySelectorAll('[data-compare-mode]')) {
        btn.onclick = () => renderDual(btn.dataset.compareMode);
      }
      renderDual('side');
    }
    openDialog('image-compare-dialog');
  }

  // 2. Mask Editor
  async function openMaskEditor(node, onSaved = null) {
    const asset = resolveAsset(node);
    if (!asset) return;
    activeNode = node;
    const img = await loadImage(mediaUrl(asset));
    const base = byId('mask-base-canvas');
    const overlay = byId('mask-overlay-canvas');
    base.width = overlay.width = img.naturalWidth;
    base.height = overlay.height = img.naturalHeight;
    const bctx = base.getContext('2d');
    const octx = overlay.getContext('2d', { willReadFrequently: true });
    bctx.clearRect(0, 0, base.width, base.height);
    bctx.drawImage(img, 0, 0);
    octx.clearRect(0, 0, overlay.width, overlay.height);

    let tool = 'brush';
    let drawing = false;
    let startPt = null;
    let snapshot = null;
    let polyPoints = [];
    const undoStack = [], redoStack = [];
    const pushUndo = () => {
      undoStack.push(octx.getImageData(0, 0, overlay.width, overlay.height));
      if (undoStack.length > 30) undoStack.shift();
      redoStack.length = 0;
    };
    pushUndo();

    byId('mask-create-node').checked = getCreateAuxNodes();
    byId('mask-status').textContent = `${img.naturalWidth} × ${img.naturalHeight}`;

    const finishPolyBtn = byId('mask-finish-poly');
    const selectTool = (next) => {
      tool = next;
      polyPoints = [];
      finishPolyBtn.hidden = tool !== 'polygon';
      for (const btn of document.querySelectorAll('[data-mask-tool]')) {
        btn.setAttribute('aria-pressed', String(btn.dataset.maskTool === next));
      }
    };
    for (const btn of document.querySelectorAll('[data-mask-tool]')) {
      btn.onclick = () => selectTool(btn.dataset.maskTool);
    }
    selectTool('brush');

    const toCanvasPoint = (event) => {
      const rect = overlay.getBoundingClientRect();
      return {
        x: Math.max(0, Math.min(overlay.width - 1, (event.clientX - rect.left) * (overlay.width / rect.width))),
        y: Math.max(0, Math.min(overlay.height - 1, (event.clientY - rect.top) * (overlay.height / rect.height))),
      };
    };

    const colorSegment = (pt) => {
      const tol = Number(byId('mask-tolerance').value);
      const src = bctx.getImageData(0, 0, base.width, base.height).data;
      const maskImg = octx.getImageData(0, 0, overlay.width, overlay.height);
      const sx = Math.floor(pt.x), sy = Math.floor(pt.y);
      const idx0 = (sy * base.width + sx) * 4;
      const tr = src[idx0], tg = src[idx0 + 1], tb = src[idx0 + 2];
      const visited = new Uint8Array(base.width * base.height);
      const stack = [sx, sy];
      while (stack.length) {
        const y = stack.pop(), x = stack.pop();
        const p = y * base.width + x;
        if (visited[p]) continue;
        visited[p] = 1;
        const i = p * 4;
        if (Math.hypot(src[i] - tr, src[i + 1] - tg, src[i + 2] - tb) > tol) continue;
        maskImg.data[i] = 255; maskImg.data[i + 1] = 255; maskImg.data[i + 2] = 255; maskImg.data[i + 3] = 255;
        if (x > 0) stack.push(x - 1, y);
        if (x + 1 < base.width) stack.push(x + 1, y);
        if (y > 0) stack.push(x, y - 1);
        if (y + 1 < base.height) stack.push(x, y + 1);
      }
      octx.putImageData(maskImg, 0, 0);
      pushUndo();
    };

    const commitPolygon = () => {
      if (polyPoints.length < 3) { polyPoints = []; return; }
      octx.putImageData(undoStack[undoStack.length - 1], 0, 0);
      octx.fillStyle = '#ffffff';
      octx.beginPath();
      octx.moveTo(polyPoints[0].x, polyPoints[0].y);
      for (let i = 1; i < polyPoints.length; i++) octx.lineTo(polyPoints[i].x, polyPoints[i].y);
      octx.closePath();
      octx.fill();
      polyPoints = [];
      pushUndo();
    };
    finishPolyBtn.onclick = commitPolygon;

    overlay.onpointerdown = (event) => {
      const pt = toCanvasPoint(event);
      if (tool === 'color') { colorSegment(pt); return; }
      if (tool === 'polygon') {
        polyPoints.push(pt);
        octx.putImageData(undoStack[undoStack.length - 1], 0, 0);
        octx.strokeStyle = getComputedStyle(document.documentElement).getPropertyValue('--accent-border').trim();
        octx.lineWidth = Math.max(2, overlay.width / 250);
        octx.beginPath();
        octx.moveTo(polyPoints[0].x, polyPoints[0].y);
        for (let i = 1; i < polyPoints.length; i++) octx.lineTo(polyPoints[i].x, polyPoints[i].y);
        octx.stroke();
        return;
      }
      overlay.setPointerCapture(event.pointerId);
      drawing = true;
      startPt = pt;
      snapshot = octx.getImageData(0, 0, overlay.width, overlay.height);
      if (tool === 'brush' || tool === 'eraser') {
        octx.save();
        octx.globalCompositeOperation = tool === 'eraser' ? 'destination-out' : 'source-over';
        octx.lineCap = octx.lineJoin = 'round';
        octx.lineWidth = Number(byId('mask-brush-size').value);
        octx.strokeStyle = '#ffffff';
        octx.beginPath();
        octx.moveTo(pt.x, pt.y);
        octx.lineTo(pt.x + 0.1, pt.y + 0.1);
        octx.stroke();
        octx.restore();
      } else if (tool === 'lasso') {
        polyPoints = [pt];
      }
    };

    overlay.onpointermove = (event) => {
      if (!drawing) return;
      const pt = toCanvasPoint(event);
      if (tool === 'brush' || tool === 'eraser') {
        octx.save();
        octx.globalCompositeOperation = tool === 'eraser' ? 'destination-out' : 'source-over';
        octx.lineCap = octx.lineJoin = 'round';
        octx.lineWidth = Number(byId('mask-brush-size').value);
        octx.strokeStyle = '#ffffff';
        octx.lineTo(pt.x, pt.y);
        octx.stroke();
        octx.restore();
      } else if (tool === 'rect') {
        octx.putImageData(snapshot, 0, 0);
        octx.fillStyle = '#ffffff';
        octx.fillRect(Math.min(startPt.x, pt.x), Math.min(startPt.y, pt.y), Math.abs(pt.x - startPt.x), Math.abs(pt.y - startPt.y));
      } else if (tool === 'lasso') {
        polyPoints.push(pt);
        octx.putImageData(snapshot, 0, 0);
        octx.strokeStyle = '#ffffff';
        octx.lineWidth = 2;
        octx.beginPath();
        octx.moveTo(polyPoints[0].x, polyPoints[0].y);
        for (let i = 1; i < polyPoints.length; i++) octx.lineTo(polyPoints[i].x, polyPoints[i].y);
        octx.stroke();
      }
    };

    overlay.onpointerup = () => {
      if (!drawing) return;
      drawing = false;
      if (tool === 'lasso' && polyPoints.length >= 3) {
        octx.putImageData(snapshot, 0, 0);
        octx.fillStyle = '#ffffff';
        octx.beginPath();
        octx.moveTo(polyPoints[0].x, polyPoints[0].y);
        for (let i = 1; i < polyPoints.length; i++) octx.lineTo(polyPoints[i].x, polyPoints[i].y);
        octx.closePath();
        octx.fill();
        polyPoints = [];
      }
      pushUndo();
    };
    overlay.ondblclick = () => { if (tool === 'polygon') commitPolygon(); };

    byId('mask-undo').onclick = () => {
      if (undoStack.length <= 1) return;
      redoStack.push(undoStack.pop());
      octx.putImageData(undoStack[undoStack.length - 1], 0, 0);
    };
    byId('mask-redo').onclick = () => {
      if (!redoStack.length) return;
      const next = redoStack.pop();
      undoStack.push(next);
      octx.putImageData(next, 0, 0);
    };
    byId('mask-invert').onclick = () => {
      const imgData = octx.getImageData(0, 0, overlay.width, overlay.height);
      for (let i = 0; i < imgData.data.length; i += 4) {
        const a = 255 - imgData.data[i + 3];
        imgData.data[i] = imgData.data[i + 1] = imgData.data[i + 2] = a > 0 ? 255 : 0;
        imgData.data[i + 3] = a;
      }
      octx.putImageData(imgData, 0, 0);
      pushUndo();
    };
    byId('mask-clear').onclick = () => {
      octx.clearRect(0, 0, overlay.width, overlay.height);
      pushUndo();
    };

    const saveMask = async (forceNode) => {
      const b64 = await canvasToBase64(overlay, 'image/png');
      const res = await call('assets.importBytes', {
        manifestPath: activeManifest(), kind: 'mask', fileName: `mask-${Date.now()}.png`, dataBase64: b64,
      });
      lastMaskAssetId = res.asset.assetId;
      if (forceNode || byId('mask-create-node').checked) {
        const pos = nextOrigin(node, 0, 190);
        addNodes([{ kind: 'asset', assetId: res.asset.assetId, ...pos, width: 224, height: 164 }]);
      }
      await saveCanvas();
      byId('mask-editor-dialog').close();
      onSaved?.(res.asset);
      showNotice?.(text('imageOpDone'));
    };

    byId('mask-save-btn').onclick = () => run(() => saveMask(false));
    byId('mask-extract-btn').onclick = () => run(() => saveMask(true));
    openDialog('mask-editor-dialog');
  }

  // 3. Natural-language Edit
  function openEdit(node) {
    const asset = resolveAsset(node);
    if (!asset) return;
    activeNode = node;
    byId('edit-source-preview').src = mediaUrl(asset);
    byId('edit-create-aux').checked = getCreateAuxNodes();
    fillChannels(byId('edit-channel'), byId('edit-model'));

    const refreshMasks = () => {
      const masks = [...getAssets().values()].filter((a) => a.kind === 'mask' && !a.missing);
      const sel = byId('edit-mask-select');
      sel.replaceChildren(new Option(text('editNoMask'), ''), ...masks.map((m) => new Option(m.name, m.assetId)));
      if (lastMaskAssetId && masks.some((m) => m.assetId === lastMaskAssetId)) sel.value = lastMaskAssetId;
    };
    refreshMasks();

    const histSel = byId('edit-history-select');
    histSel.replaceChildren(new Option('—', ''), ...editHistory.map((p, i) => new Option(p.slice(0, 50), String(i))));
    histSel.onchange = () => {
      if (histSel.value !== '') byId('edit-instruction').value = editHistory[Number(histSel.value)] ?? '';
    };

    byId('edit-open-mask').onclick = () => {
      byId('image-edit-dialog').close();
      void openMaskEditor(node, () => openEdit(node));
    };

    const extractNodes = () => {
      const instruction = byId('edit-instruction').value.trim();
      if (!instruction) throw new Error(text('unnamed'));
      const toAdd = [{ kind: 'text', text: instruction, textRole: 'normal', ...nextOrigin(node, 0, -180), width: 256, height: 140 }];
      const maskId = byId('edit-mask-select').value;
      if (maskId) toAdd.push({ kind: 'asset', assetId: maskId, ...nextOrigin(node, 0, 190), width: 224, height: 164 });
      return addNodes(toAdd);
    };

    byId('edit-extract-btn').onclick = () => run(async () => {
      extractNodes();
      await saveCanvas();
      byId('image-edit-dialog').close();
    });

    byId('image-edit-form').onsubmit = (event) => {
      event.preventDefault();
      void run(async () => {
        const instruction = byId('edit-instruction').value.trim();
        if (!instruction) throw new Error(text('unnamed'));
        const channel = byId('edit-channel').value;
        const model = byId('edit-model').value;
        if (!model) throw new Error(text('modelNeeded'));
        if (!editHistory.includes(instruction)) editHistory.unshift(instruction);
        if (editHistory.length > 25) editHistory.pop();

        const maskId = byId('edit-mask-select').value;
        const extraNodes = [
          { kind: 'text', text: instruction, ...nextOrigin(node, 0, -180), width: 256, height: 140 },
          ...(maskId ? [{ kind: 'asset', assetId: maskId, ...nextOrigin(node, 0, 190), width: 224, height: 164 }] : []),
          {
            kind: 'generator', ...nextOrigin(node, 290, 0), width: 316, height: 252,
            generator: {
              category: 'image',
              channel: channel === 'local-simulation' ? 'local-simulation' : 'provider',
              providerId: channel === 'local-simulation' ? null : channel,
              model,
              count: 1,
              scenario: 'success',
            },
          },
        ];
        const created = addNodes(extraNodes);
        await saveCanvas();
        await submitNodes([node.id, ...created.map((n) => n.id)]);
        byId('image-edit-dialog').close();
      });
    };
    openDialog('image-edit-dialog');
  }

  // 4. Upscale (Local Bicubic / AI)
  async function openUpscale(node) {
    const asset = resolveAsset(node);
    if (!asset) return;
    const img = await loadImage(mediaUrl(asset));
    byId('upscale-source-preview').src = mediaUrl(asset);
    const wInput = byId('upscale-width');
    const hInput = byId('upscale-height');
    const keepRatio = byId('upscale-keep-ratio');
    const mode = byId('upscale-mode');
    const target = byId('upscale-target');
    const aiFields = byId('upscale-ai-fields');
    fillChannels(byId('upscale-channel'), byId('upscale-model'));
    const ratio = img.naturalWidth / img.naturalHeight;

    const applyTarget = () => {
      let w = img.naturalWidth, h = img.naturalHeight;
      if (target.value === '2x') { w *= 2; h *= 2; }
      else if (target.value === '4x') { w *= 4; h *= 4; }
      else if (target.value === '2k') {
        if (w >= h) { w = 2048; h = Math.round(2048 / ratio); }
        else { h = 2048; w = Math.round(2048 * ratio); }
      } else if (target.value === '4k') {
        if (w >= h) { w = 3840; h = Math.round(3840 / ratio); }
        else { h = 3840; w = Math.round(3840 * ratio); }
      }
      if (target.value !== 'custom') {
        wInput.value = String(Math.min(8192, Math.max(16, Math.round(w))));
        hInput.value = String(Math.min(8192, Math.max(16, Math.round(h))));
      }
    };
    target.onchange = applyTarget;
    wInput.oninput = () => { if (keepRatio.checked && wInput.valueAsNumber > 0) hInput.value = String(Math.round(wInput.valueAsNumber / ratio)); target.value = 'custom'; };
    hInput.oninput = () => { if (keepRatio.checked && hInput.valueAsNumber > 0) wInput.value = String(Math.round(hInput.valueAsNumber * ratio)); target.value = 'custom'; };
    mode.onchange = () => { aiFields.hidden = mode.value === 'traditional'; };
    mode.value = 'traditional';
    target.value = '2x';
    aiFields.hidden = true;
    applyTarget();

    byId('image-upscale-form').onsubmit = (event) => {
      event.preventDefault();
      void run(async () => {
        const w = wInput.valueAsNumber, h = hInput.valueAsNumber;
        if (mode.value === 'traditional') {
          const out = makeCanvas(w, h);
          const ctx = out.getContext('2d');
          ctx.imageSmoothingEnabled = true;
          ctx.imageSmoothingQuality = 'high';
          ctx.drawImage(img, 0, 0, w, h);
          const b64 = await canvasToBase64(out, 'image/png');
          await importAndPlace('image', `upscale-${w}x${h}.png`, b64, node);
          await saveCanvas();
          byId('image-upscale-dialog').close();
          showNotice?.(text('imageOpDone'));
        } else {
          const channel = byId('upscale-channel').value;
          const model = byId('upscale-model').value;
          if (!model) throw new Error(text('modelNeeded'));
          const promptText = byId('upscale-prompt').value.trim() ||
            `${mode.value === 'detail' ? 'AI detail reconstruction upscale' : 'High resolution AI upscale'} to ${w}x${h}`;
          const created = addNodes([
            { kind: 'text', text: promptText, ...nextOrigin(node, 0, -170), width: 256, height: 130 },
            {
              kind: 'generator', ...nextOrigin(node, 290, 0), width: 316, height: 252,
              generator: {
                category: 'image', channel: channel === 'local-simulation' ? 'local-simulation' : 'provider',
                providerId: channel === 'local-simulation' ? null : channel, model, count: 1, scenario: 'success',
                parameters: JSON.stringify({ size: `${w}x${h}` }),
              },
            },
          ]);
          await saveCanvas();
          await submitNodes([node.id, ...created.map((n) => n.id)]);
          byId('image-upscale-dialog').close();
        }
      });
    };
    openDialog('image-upscale-dialog');
  }

  // 5. Outpaint
  async function openOutpaint(node) {
    const asset = resolveAsset(node);
    if (!asset) return;
    const img = await loadImage(mediaUrl(asset));
    const canvas = byId('outpaint-preview-canvas');
    fillChannels(byId('outpaint-channel'), byId('outpaint-model'));
    const padInputs = ['top', 'right', 'bottom', 'left'].map((d) => byId(`outpaint-${d}`));

    const redraw = () => {
      const [top, right, bottom, left] = padInputs.map((i) => Math.max(0, Number(i.value) || 0));
      const w = img.naturalWidth + left + right;
      const h = img.naturalHeight + top + bottom;
      canvas.width = w;
      canvas.height = h;
      const ctx = canvas.getContext('2d');
      const css = getComputedStyle(document.documentElement);
      ctx.clearRect(0, 0, w, h);
      ctx.fillStyle = css.getPropertyValue('--bg-2').trim();
      ctx.fillRect(0, 0, w, h);
      ctx.drawImage(img, left, top);
      ctx.strokeStyle = css.getPropertyValue('--accent-border').trim();
      ctx.lineWidth = Math.max(2, w / 250);
      ctx.strokeRect(left, top, img.naturalWidth, img.naturalHeight);
      byId('outpaint-dims').textContent = `${img.naturalWidth}×${img.naturalHeight} → ${w}×${h}`;
      return { top, right, bottom, left, w, h };
    };
    for (const inp of padInputs) inp.oninput = redraw;
    redraw();

    byId('image-outpaint-form').onsubmit = (event) => {
      event.preventDefault();
      void run(async () => {
        const { top, left, w, h } = redraw();
        const padded = makeCanvas(w, h);
        padded.getContext('2d').drawImage(img, left, top);
        const mask = makeCanvas(w, h);
        const mctx = mask.getContext('2d');
        mctx.fillStyle = '#ffffff';
        mctx.fillRect(0, 0, w, h);
        mctx.clearRect(left, top, img.naturalWidth, img.naturalHeight);

        const paddedAsset = await importAndPlace('image', `outpaint-src-${w}x${h}.png`, await canvasToBase64(padded, 'image/png'), node, 0, 190);
        const maskAsset = await importAndPlace('mask', `outpaint-mask-${w}x${h}.png`, await canvasToBase64(mask, 'image/png'), node, 240, 190);

        const channel = byId('outpaint-channel').value;
        const model = byId('outpaint-model').value;
        if (model) {
          const promptText = byId('outpaint-prompt').value.trim() || 'Seamlessly extend the image outward';
          const created = addNodes([
            { kind: 'text', text: promptText, ...nextOrigin(node, 0, -170), width: 256, height: 130 },
            {
              kind: 'generator', ...nextOrigin(node, 310, 0), width: 316, height: 252,
              generator: {
                category: 'image', channel: channel === 'local-simulation' ? 'local-simulation' : 'provider',
                providerId: channel === 'local-simulation' ? null : channel, model, count: 1, scenario: 'success',
                parameters: JSON.stringify({ size: `${w}x${h}` }),
              },
            },
          ]);
          await saveCanvas();
          await submitNodes([paddedAsset.node.id, maskAsset.node.id, ...created.map((n) => n.id)]);
        } else {
          await saveCanvas();
          showNotice?.(text('imageOpDone'));
        }
        byId('image-outpaint-dialog').close();
      });
    };
    openDialog('image-outpaint-dialog');
  }

  // 6. Background Removal
  async function openBgRemove(node) {
    const asset = resolveAsset(node);
    if (!asset) return;
    const img = await loadImage(mediaUrl(asset));
    const canvas = byId('bgremove-preview-canvas');
    canvas.width = img.naturalWidth;
    canvas.height = img.naturalHeight;
    const tmp = makeCanvas(img.naturalWidth, img.naturalHeight);
    const tctx = tmp.getContext('2d', { willReadFrequently: true });
    tctx.drawImage(img, 0, 0);
    const src = tctx.getImageData(0, 0, tmp.width, tmp.height);
    let keyColor = [src.data[0], src.data[1], src.data[2]];

    const mode = byId('bgremove-mode');
    const tol = byId('bgremove-tolerance');
    const feather = byId('bgremove-feather');
    fillChannels(byId('bgremove-channel'), byId('bgremove-model'));

    const renderMatte = () => {
      const ctx = canvas.getContext('2d');
      const out = ctx.createImageData(src.width, src.height);
      const t = Number(tol.value), f = Math.max(1, Number(feather.value));
      for (let i = 0; i < src.data.length; i += 4) {
        const dist = Math.hypot(src.data[i] - keyColor[0], src.data[i + 1] - keyColor[1], src.data[i + 2] - keyColor[2]);
        out.data[i] = src.data[i];
        out.data[i + 1] = src.data[i + 1];
        out.data[i + 2] = src.data[i + 2];
        if (dist <= t) out.data[i + 3] = 0;
        else if (dist < t + f) out.data[i + 3] = Math.round(src.data[i + 3] * ((dist - t) / f));
        else out.data[i + 3] = src.data[i + 3];
      }
      ctx.putImageData(out, 0, 0);
    };
    canvas.onclick = (event) => {
      const rect = canvas.getBoundingClientRect();
      const x = Math.min(src.width - 1, Math.max(0, Math.floor((event.clientX - rect.left) * (src.width / rect.width))));
      const y = Math.min(src.height - 1, Math.max(0, Math.floor((event.clientY - rect.top) * (src.height / rect.height))));
      const idx = (y * src.width + x) * 4;
      keyColor = [src.data[idx], src.data[idx + 1], src.data[idx + 2]];
      renderMatte();
    };
    mode.onchange = () => {
      byId('bgremove-local-fields').hidden = mode.value !== 'local';
      byId('bgremove-ai-fields').hidden = mode.value !== 'ai';
    };
    tol.oninput = renderMatte;
    feather.oninput = renderMatte;
    mode.value = 'local';
    mode.onchange();
    renderMatte();

    byId('image-bgremove-form').onsubmit = (event) => {
      event.preventDefault();
      void run(async () => {
        if (mode.value === 'local') {
          renderMatte();
          await importAndPlace('image', 'bg-removed.png', await canvasToBase64(canvas, 'image/png'), node);
          await saveCanvas();
          byId('image-bgremove-dialog').close();
          showNotice?.(text('imageOpDone'));
        } else {
          const channel = byId('bgremove-channel').value;
          const model = byId('bgremove-model').value;
          if (!model) throw new Error(text('modelNeeded'));
          const created = addNodes([
            { kind: 'text', text: 'Remove background with clean transparent cutout', ...nextOrigin(node, 0, -170), width: 256, height: 130 },
            {
              kind: 'generator', ...nextOrigin(node, 290, 0), width: 316, height: 252,
              generator: {
                category: 'image', channel: channel === 'local-simulation' ? 'local-simulation' : 'provider',
                providerId: channel === 'local-simulation' ? null : channel, model, count: 1, scenario: 'success',
                parameters: JSON.stringify({ outputFormat: 'png' }),
              },
            },
          ]);
          await saveCanvas();
          await submitNodes([node.id, ...created.map((n) => n.id)]);
          byId('image-bgremove-dialog').close();
        }
      });
    };
    openDialog('image-bgremove-dialog');
  }

  // 7. Local Format Conversion (PNG / JPEG / WebP / TIFF / EXR)
  async function openConvert(node) {
    const asset = resolveAsset(node);
    if (!asset) return;
    const img = await loadImage(mediaUrl(asset));
    byId('convert-source-preview').src = mediaUrl(asset);
    const fmt = byId('convert-format');
    const qField = byId('convert-quality-field');
    const qInput = byId('convert-quality');
    const exrWarn = byId('convert-exr-warning');
    byId('convert-meta').textContent = `${asset.name} · ${img.naturalWidth} × ${img.naturalHeight}`;

    const syncUi = () => {
      qField.hidden = !['jpeg', 'webp'].includes(fmt.value);
      exrWarn.hidden = fmt.value !== 'exr';
    };
    fmt.onchange = syncUi;
    fmt.value = 'png';
    syncUi();

    byId('image-convert-form').onsubmit = (event) => {
      event.preventDefault();
      void run(async () => {
        const w = img.naturalWidth, h = img.naturalHeight;
        const canvas = makeCanvas(w, h);
        const ctx = canvas.getContext('2d');
        if (fmt.value === 'jpeg') { ctx.fillStyle = '#ffffff'; ctx.fillRect(0, 0, w, h); }
        ctx.drawImage(img, 0, 0);
        const baseName = asset.name.replace(/\.[^.]+$/, '') || 'converted';
        if (fmt.value === 'tiff' || fmt.value === 'exr') {
          const rgba = new Uint8Array(ctx.getImageData(0, 0, w, h).data.buffer);
          const result = await call('images.encodeRgba', {
            manifestPath: activeManifest(),
            format: fmt.value,
            fileName: `${baseName}.${fmt.value}`,
            rgbaBase64: bytesToBase64(rgba),
            width: w,
            height: h,
          });
          addNodes([{ kind: 'asset', assetId: result.asset.assetId, ...nextOrigin(node), width: 224, height: 164 }]);
        } else {
          const mime = `image/${fmt.value}`;
          const quality = Number(qInput.value) / 100;
          await importAndPlace('image', `${baseName}.${fmt.value}`, await canvasToBase64(canvas, mime, quality), node);
        }
        await saveCanvas();
        byId('image-convert-dialog').close();
        showNotice?.(text('imageOpDone'));
      });
    };
    openDialog('image-convert-dialog');
  }

  return {
    isImageNode: (node) => !!resolveAsset(node),
    openPreview: (node) => openPreviewOrCompare(node),
    openCompare: (nodeA, nodeB) => openPreviewOrCompare(nodeA, nodeB),
    openEdit: (node) => openEdit(node),
    openMaskEditor: (node) => void run(() => openMaskEditor(node)),
    openUpscale: (node) => void run(() => openUpscale(node)),
    openOutpaint: (node) => void run(() => openOutpaint(node)),
    openBgRemove: (node) => void run(() => openBgRemove(node)),
    openConvert: (node) => void run(() => openConvert(node)),
  };
}
