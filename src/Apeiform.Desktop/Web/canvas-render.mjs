import { cardBounds, intersection } from './canvas-model.mjs';

const vertex = `#version 300 es
layout(location=0) in vec4 rect;
layout(location=1) in vec4 tint;
uniform vec2 size;
out vec4 color;
void main() {
  vec2 corner = vec2((gl_VertexID == 1 || gl_VertexID == 3) ? 1.0 : 0.0, gl_VertexID >= 2 ? 1.0 : 0.0);
  vec2 pixel = rect.xy + corner * rect.zw;
  gl_Position = vec4(pixel / size * vec2(2.0, -2.0) + vec2(-1.0, 1.0), 0.0, 1.0);
  color = tint;
}`;
const fragment = `#version 300 es
precision mediump float;
in vec4 color;
out vec4 pixel;
void main() { pixel = color; }`;

function webgl(canvas) {
  try {
    const gl = canvas.getContext('webgl2', { alpha: true, antialias: false });
    if (!gl) return null;
    const program = gl.createProgram();
    for (const [type, source] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]]) {
      const shader = gl.createShader(type);
      gl.shaderSource(shader, source);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) return null;
      gl.attachShader(program, shader);
      gl.deleteShader(shader);
    }
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return null;
    const size = gl.getUniformLocation(program, 'size');
    const buffer = gl.createBuffer();
    gl.useProgram(program);
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
    for (let i = 0; i < 2; i++) {
      gl.enableVertexAttribArray(i);
      gl.vertexAttribPointer(i, 4, gl.FLOAT, false, 32, i * 16);
      gl.vertexAttribDivisor(i, 1);
    }
    gl.enable(gl.BLEND);
    gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    gl.clearColor(0, 0, 0, 0);
    return (rectangles, width, height) => {
      if (gl.isContextLost()) return false;
      gl.viewport(0, 0, canvas.width, canvas.height);
      gl.clear(gl.COLOR_BUFFER_BIT);
      gl.uniform2f(size, width, height);
      gl.bufferData(gl.ARRAY_BUFFER, rectangles, gl.DYNAMIC_DRAW);
      gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, rectangles.length / 8);
      return true;
    };
  } catch {
    return null;
  }
}

function parseColorVec4(value) {
  const s = (value || '').trim();
  if (s.startsWith('#')) {
    const hex = s.slice(1);
    const full = hex.length === 3 ? hex.split('').map((c) => c + c).join('') : hex;
    const n = parseInt(full.slice(0, 6), 16);
    const a = full.length === 8 ? parseInt(full.slice(6, 8), 16) / 255 : 1;
    if (!Number.isNaN(n)) return [((n >> 16) & 255) / 255, ((n >> 8) & 255) / 255, (n & 255) / 255, a];
  }
  const m = s.match(/rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,/]+([\d.]+)%?)?\s*\)/i);
  if (m) {
    const a = m[4] == null ? 1 : (s.includes('%') ? Number(m[4]) / 100 : Number(m[4]));
    return [Number(m[1]) / 255, Number(m[2]) / 255, Number(m[3]) / 255, a];
  }
  return [0.11, 0.12, 0.14, 1];
}

function readCanvasTokens() {
  const style = getComputedStyle(document.documentElement);
  const v = (name) => style.getPropertyValue(name).trim();
  const fillCss = v('--bg-2');
  const groupCss = v('--canvas-group-bg');
  return {
    fillCss,
    fill: parseColorVec4(fillCss),
    group: parseColorVec4(groupCss),
    groupBorder: v('--canvas-group-border'),
    ink: v('--text-primary'),
    muted: v('--text-secondary'),
    onAccent: v('--text-on-accent'),
    borderDefault: v('--border-solid-default'),
    accent: v('--accent'),
    accentBorder: v('--accent-border'),
    fault: v('--error-text'),
    warning: v('--warning-border'),
    success: v('--success-border'),
    info: v('--info-border'),
    gridDot: v('--canvas-grid-dot'),
    gridMajor: v('--canvas-grid-major'),
    nodeThumb: v('--bg-media'),
    portBg: v('--port-bg'),
    portBorder: v('--port-border'),
    fontSans: v('--font-sans') || 'sans-serif',
    edges: {
      default: v('--edge-default'),
      text: v('--edge-text'),
      reference: v('--edge-reference'),
      generator: v('--edge-generator'),
      workflow: v('--edge-workflow') || v('--edge-default'),
      gate: v('--edge-gate') || v('--warning-border'),
      selected: v('--edge-selected'),
      flow: v('--edge-flow'),
      error: v('--edge-error'),
    },
    categories: {
      text: v('--node-cat-text'),
      asset: v('--node-cat-asset'),
      generator: v('--node-cat-generator'),
      'task-output': v('--node-cat-output'),
      multiview: v('--node-cat-multiview'),
      'keyframe-pair': v('--node-cat-multiview'),
      manifest: v('--node-cat-manifest'),
      stage: v('--node-cat-stage') || v('--node-cat-dcc'),
      gate: v('--node-cat-gate') || v('--warning-text'),
      agent: v('--node-cat-agent') || v('--accent'),
      'dcc-task': v('--node-cat-dcc'),
      assembly: v('--node-cat-dcc'),
    },
  };
}

const FAILED_STATES = new Set(['failed', 'cancelled', 'blocked', 'interrupted']);
const WARNING_STATES = new Set(['partial', 'partial-success', 'unknown']);
const RUNNING_STATES = new Set(['running']);
const QUEUED_STATES = new Set(['queued', 'waiting']);

export function createCanvasRenderer(surface, lineLayer, gpuLayer, textLayer, drawControls) {
  let drawGpu = webgl(gpuLayer);
  const links = lineLayer.getContext('2d');
  const labels = textLayer.getContext('2d');
  const thumbs = new Map();
  let tokens = null;
  let dirty = false;
  let lastFrame;
  let flowAnimId = 0;

  gpuLayer.addEventListener('webglcontextlost', (event) => { event.preventDefault(); invalidate(); });
  gpuLayer.addEventListener('webglcontextrestored', () => { drawGpu = webgl(gpuLayer); invalidate(); });

  function invalidate(frame = lastFrame) {
    lastFrame = frame;
    if (dirty || !frame) return;
    dirty = true;
    requestAnimationFrame(() => {
      dirty = false;
      draw(lastFrame);
    });
  }

  function scheduleFlowTick() {
    if (flowAnimId) return;
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) return;
    flowAnimId = requestAnimationFrame(() => {
      flowAnimId = 0;
      if (lastFrame) invalidate(lastFrame);
    });
  }

  function thumbnail(id, hash, isVideo = false) {
    if (typeof id !== 'string' || !/^[a-f0-9-]{36}$/i.test(id)) return null;
    const key = `${id}:${hash ?? ''}:${isVideo ? 'poster' : 'img'}`;
    if (thumbs.has(key)) return thumbs.get(key);
    if (thumbs.size >= 80) thumbs.delete(thumbs.keys().next().value);
    const image = new Image();
    image.crossOrigin = 'anonymous';
    image.decoding = 'async';
    image.addEventListener('load', () => invalidate(), { once: true });
    const params = [];
    if (isVideo) params.push('poster=1');
    if (hash) params.push(`v=${encodeURIComponent(hash)}`);
    image.src = `https://media.apeiform.local.invalid/${id}${params.length ? `?${params.join('&')}` : ''}`;
    thumbs.set(key, image);
    return image;
  }

  function draw(frame) {
    const { width, height } = surface.getBoundingClientRect();
    const ratio = Math.min(2, window.devicePixelRatio || 1);
    if (!width || !height) return;
    for (const layer of [lineLayer, gpuLayer, textLayer]) {
      const w = Math.round(width * ratio), h = Math.round(height * ratio);
      if (layer.width !== w) layer.width = w;
      if (layer.height !== h) layer.height = h;
    }
    if (!links || !labels) return;
    for (const ctx of [links, labels]) {
      ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
      ctx.clearRect(0, 0, width, height);
    }
    const colors = tokens ?? (tokens = readCanvasTokens());
    const { scene, viewport, selected, edges, assetMap, text, preview, agentHighlights } = frame;
    const controlIds = drawControls?.(frame);
    const z = viewport.zoom;
    const positions = (node) => {
      const bounds = cardBounds(node);
      const geometry = preview?.get(node.id);
      return {
        x: (geometry?.x ?? bounds.x) * z + viewport.x,
        y: (geometry?.y ?? bounds.y) * z + viewport.y,
        width: (geometry?.width ?? bounds.width) * z,
        height: (geometry?.height ?? bounds.height) * z,
      };
    };
    const restrict = { x: -4, y: -4, width: width + 8, height: height + 8 };

    // Dual-level adaptive dot grid (minor 28px world fades smoothly at low zoom, major every 4 cells)
    const positiveMod = (value, step) => ((value % step) + step) % step;
    const baseStep = 28 * z;
    const majorStep = baseStep * 4 * Math.max(1, Math.ceil(48 / (baseStep * 4)));
    if (baseStep >= 9.5) {
      links.save();
      links.globalAlpha = Math.min(1, (baseStep - 9) / 9);
      links.fillStyle = colors.gridDot;
      links.beginPath();
      for (let x = positiveMod(viewport.x, baseStep); x < width; x += baseStep) {
        for (let y = positiveMod(viewport.y, baseStep); y < height; y += baseStep) {
          links.rect(x - 0.5, y - 0.5, 1, 1);
        }
      }
      links.fill();
      links.restore();
    }
    links.fillStyle = colors.gridMajor;
    links.beginPath();
    for (let x = positiveMod(viewport.x, majorStep); x < width; x += majorStep) {
      for (let y = positiveMod(viewport.y, majorStep); y < height; y += majorStep) {
        links.rect(x - 0.85, y - 0.85, 1.7, 1.7);
      }
    }
    links.fill();

    // Categorized edges with selection highlight, dimming & animated running flow
    const selection = new Map(selected.map((id, index) => [id, index + 1]));
    const hasSelection = selection.size > 0;
    const connectedIn = new Set();
    const connectedOut = new Set();
    for (const edge of scene.edges) {
      if (!scene.visibleIds.has(edge.from) || !scene.visibleIds.has(edge.to)) continue;
      connectedOut.add(edge.from);
      connectedIn.add(edge.to);
    }
    let hasRunningFlow = false;
    if (edges !== 'none') {
      const flowOffset = -((performance.now() * 0.032) % 24);
      for (const edge of scene.edges) {
        if ((edges === 'selected' && !selection.has(edge.from) && !selection.has(edge.to)) ||
            ((edges === 'text' || edges === 'reference') && edge.kind !== edges) ||
            !scene.visibleIds.has(edge.from) || !scene.visibleIds.has(edge.to)) continue;
        const fromNode = scene.nodes.get(edge.from);
        const toNode = scene.nodes.get(edge.to);
        if (!fromNode || !toNode) continue;
        const from = positions(fromNode);
        const to = positions(toNode);
        const x1 = from.x + from.width, x2 = to.x, y1 = from.y + from.height / 2, y2 = to.y + to.height / 2;
        if (Math.min(x1, x2) > width || Math.max(x1, x2) < 0 || Math.min(y1, y2) > height || Math.max(y1, y2) < 0) continue;

        const radius = Math.max(28, Math.abs(x2 - x1) * 0.4);
        const isSelectedEdge = selection.has(edge.from) || selection.has(edge.to);
        const toStatus = toNode.outputStatus ?? toNode.taskStatus;
        const isFailedEdge = FAILED_STATES.has(toStatus);
        const isRunningEdge = RUNNING_STATES.has(toStatus);
        const baseColor = isFailedEdge
          ? colors.edges.error
          : isSelectedEdge
            ? colors.edges.selected
            : (colors.edges[edge.kind] || colors.edges.default);

        links.save();
        links.lineCap = 'round';
        links.lineWidth = z < 0.25 ? 0.9 : (isSelectedEdge ? 2.1 : 1.5);
        links.strokeStyle = baseColor;
        links.globalAlpha = isSelectedEdge || isRunningEdge || isFailedEdge
          ? 0.95
          : (hasSelection ? 0.28 : 0.72);
        if (isFailedEdge) links.setLineDash([5, 4]);
        if (isSelectedEdge && z >= 0.35) {
          links.shadowColor = colors.edges.selected;
          links.shadowBlur = 6;
        }
        links.beginPath();
        links.moveTo(x1, y1);
        links.bezierCurveTo(x1 + radius, y1, x2 - radius, y2, x2, y2);
        links.stroke();

        // Running data-flow pulse overlay
        if (isRunningEdge && z >= 0.25) {
          hasRunningFlow = true;
          links.shadowBlur = 0;
          links.setLineDash([6, 18]);
          links.lineDashOffset = flowOffset;
          links.strokeStyle = colors.edges.flow;
          links.lineWidth = 2.2;
          links.globalAlpha = 0.95;
          links.beginPath();
          links.moveTo(x1, y1);
          links.bezierCurveTo(x1 + radius, y1, x2 - radius, y2, x2, y2);
          links.stroke();
        }

        // Direction endpoint dot at destination port
        if (z >= 0.35) {
          links.setLineDash([]);
          links.shadowBlur = 0;
          links.fillStyle = baseColor;
          links.globalAlpha = isSelectedEdge || isRunningEdge ? 1 : (hasSelection ? 0.32 : 0.8);
          links.beginPath();
          links.arc(x2, y2, isSelectedEdge ? 3.2 : 2.5, 0, Math.PI * 2);
          links.fill();
        }
        links.restore();
      }
    }

    // Low-zoom WebGL/Canvas2D node cards
    const visible = [];
    const buffer = [];
    for (const node of scene.visible) {
      if (controlIds?.has(node.id) && (node.kind !== 'group' || node.collapsed)) continue;
      const rect = positions(node);
      if (!intersection(rect, restrict)) continue;
      const { x, y, width: w, height: h } = rect;
      visible.push([node, rect]);
      buffer.push(x, y, w, h, ...(node.kind === 'group' ? colors.group : colors.fill));
    }
    if (!drawGpu?.(new Float32Array(buffer), width, height)) {
      for (const [node, rect] of visible) {
        const [r, g, b, a] = node.kind === 'group' ? colors.group : colors.fill;
        labels.fillStyle = `rgba(${Math.round(r * 255)},${Math.round(g * 255)},${Math.round(b * 255)},${a})`;
        labels.fillRect(rect.x, rect.y, rect.width, rect.height);
      }
    }
    for (const [node, rect] of visible) {
      const { x, y, width: w, height: h } = rect;
      const rank = selection.get(node.id);
      const status = node.outputStatus ?? node.taskStatus ?? node.agent?.status ?? node.stage?.status ?? node.gate?.status;
      const failed = FAILED_STATES.has(status) || status === 'rejected' || status === 'blocked';
      const warning = WARNING_STATES.has(status) || status === 'awaiting_review' || (node.kind === 'gate' && status === 'pending');
      const running = RUNNING_STATES.has(status) || status === 'in_progress';
      const queued = QUEUED_STATES.has(status);
      const approved = status === 'approved' || status === 'completed';
      const catColor = colors.categories[node.kind] || colors.categories.text;
      const agentHl = agentHighlights?.get(node.id);

      labels.strokeStyle = rank
        ? colors.accentBorder
        : (agentHl === 'added'
          ? colors.categories.manifest
          : (agentHl === 'modified'
            ? colors.accentBorder
            : (failed ? colors.fault : (approved ? colors.success : (warning ? colors.warning : (running ? colors.accentBorder : (queued ? colors.info : (node.kind === 'group' ? colors.groupBorder : colors.borderDefault))))))));
      labels.lineWidth = rank || running || agentHl ? 2 : 1;
      labels.strokeRect(x + 0.5, y + 0.5, Math.max(0, w - 1), Math.max(0, h - 1));
      if (controlIds?.has(node.id)) continue;

      // Top 2px category accent strip
      if (node.kind !== 'group' && w >= 24 && h >= 12) {
        labels.fillStyle = catColor;
        labels.fillRect(x + Math.min(8, w * 0.1), y + 0.5, Math.max(4, w - Math.min(16, w * 0.2)), 2);
      }

      // Low-zoom port anchors (colored by category when connected)
      if (node.kind !== 'group' && z >= 0.3 && h >= 28) {
        const py = y + h / 2;
        labels.lineWidth = 1.2;
        const ports = [
          [x, connectedIn.has(node.id)],
          [x + w, connectedOut.has(node.id)],
        ];
        for (const [px, connected] of ports) {
          labels.fillStyle = rank ? colors.accentBorder : colors.portBg;
          labels.strokeStyle = rank ? colors.accentBorder : (connected ? catColor : colors.portBorder);
          labels.beginPath();
          labels.arc(px, py, 3, 0, Math.PI * 2);
          labels.fill();
          labels.stroke();
        }
      }

      if (rank && z >= 0.3) {
        labels.fillStyle = colors.accent;
        labels.font = `600 11px ${colors.fontSans}`;
        labels.fillRect(x + w - 24, y + 2, 22, 20);
        labels.fillStyle = colors.onAccent;
        labels.fillText(String(rank), x + w - 17, y + 16, 16);
        if (!(node.kind === 'group' && node.collapsed)) {
          labels.fillStyle = colors.accentBorder;
          labels.fillRect(x + w - 8, y + h - 8, 6, 6);
        }
      }
      if (z < 0.27 || w < 44 || h < 15) continue;
      const asset = assetMap.get(node.assetId);
      const kind = asset?.kind ?? node.category ?? node.generator?.category;
      const label = node.kind === 'task-output'
        ? text(status ? `status-${status}` : 'node-task-output')
        : node.kind === 'asset' && kind ? text(`kind${kind[0].toUpperCase() + kind.slice(1)}`)
          : text(node.kind === 'generator' ? (node.generator?.providerId ? 'channel' : 'channelUnset') : `node-${node.kind}`);
      const legacyNode = node.kind === 'manifest' || node.kind === 'stage' || node.kind === 'gate';
      const outputKind = kind ?? 'image';
      const outputKindLabel = text(`kind${outputKind[0].toUpperCase()}${outputKind.slice(1)}`);
      const outputTitle = node.outputIndex != null
        ? `${outputKindLabel} ${node.outputIndex + 1}`
        : outputKindLabel;
      const title = legacyNode ? text('legacyNodeTitle')
        : node.title || (node.kind === 'task-output' ? outputTitle : asset?.name)
        || (node.kind === 'generator' ? text(node.multiViewGen ? 'generator-multiview' : `generator-${kind}`)
          : text(`node-${node.kind}`));
      const inset = Math.min(12, w * 0.12);
      const tagY = y + Math.min(20, h * 0.47);
      const titleY = y + Math.min(40, h * 0.77);
      labels.save();
      labels.beginPath();
      labels.rect(x + 1, y + 1, w - 2, h - 2);
      labels.clip();
      if (h > 32) {
        labels.font = `500 11px ${colors.fontSans}`;
        labels.fillStyle = failed ? colors.fault : (node.kind === 'group' ? colors.muted : catColor);
        labels.fillText(label, x + inset, tagY, Math.max(1, w - inset * 2 - (rank ? 18 : 0)));
      }
      const titleSize = z > 0.6 ? 13 : 11;
      labels.fillStyle = colors.ink;
      labels.font = `600 ${titleSize}px ${colors.fontSans}`;
      labels.fillText(title, x + inset, titleY, Math.max(1, w - inset * 2));
      if (h >= 74 && w >= 94 && z >= 0.5) {
        if ((kind === 'image' || kind === 'mask' || kind === 'video') && node.assetId && !asset?.missing) {
          const image = thumbnail(node.assetId, asset?.sha256, kind === 'video');
          const wMax = w - inset * 2, hMax = h - (titleY - y) - inset - 8;
          if (image?.complete && image.naturalWidth && hMax > 0) {
            const scale = Math.min(wMax / image.naturalWidth, hMax / image.naturalHeight);
            const tw = image.naturalWidth * scale, th = image.naturalHeight * scale;
            labels.drawImage(image, x + (w - tw) / 2, titleY + 8, tw, th);
          } else {
            labels.fillStyle = colors.nodeThumb;
            labels.fillRect(x + inset, titleY + 8, wMax, hMax);
          }
        } else {
          const detail = node.text || node.generator?.model || node.error || (asset?.missing ? text('missing') :
            node.kind === 'asset' && !node.assetId ? text('chooseProjectAsset') : '');
          if (detail) {
            labels.fillStyle = colors.muted;
            labels.font = `12px ${colors.fontSans}`;
            const rows = detail.split(/\r?\n/).slice(0, Math.max(0, Math.min(5, Math.floor((h - 44) / 17))));
            rows.forEach((line, i) => labels.fillText(line, x + inset, titleY + 18 + i * 17, w - inset * 2));
          }
        }
      }
      labels.restore();
    }
    if (hasRunningFlow) scheduleFlowTick();
  }

  return { invalidate };
}
