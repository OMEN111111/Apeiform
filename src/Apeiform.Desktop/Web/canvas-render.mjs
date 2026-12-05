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

const light = {
  fill: [.98, .99, .96, 1], group: [.84, .90, .81, .48],
  ink: '#1d2a22', muted: '#526456', line: '#b2c3ad', accent: '#345d32',
  fault: '#a53925', grid: '#c2cfc0', node: '#e8efe3',
};
const dark = {
  fill: [.15, .18, .16, 1], group: [.21, .27, .20, .49],
  ink: '#eef4ee', muted: '#abbab0', line: '#516256', accent: '#c4ef93',
  fault: '#ffb5a2', grid: '#34473b', node: '#1d271f',
};

export function createCanvasRenderer(surface, lineLayer, gpuLayer, textLayer, drawControls) {
  let drawGpu = webgl(gpuLayer);
  const links = lineLayer.getContext('2d');
  const labels = textLayer.getContext('2d');
  const thumbs = new Map();
  let dirty = false;
  let lastFrame;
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
    const { scene, viewport, selected, edges, assetMap, text, preview } = frame;
    const controlIds = drawControls?.(frame);
    const colors = document.documentElement.dataset.theme === 'light' ? light : dark;
    const z = viewport.zoom;
    const positions = (node) => {
      const bounds = cardBounds(node);
      const geometry = preview?.get(node.id);
      return { x: (geometry?.x ?? bounds.x) * z + viewport.x, y: (geometry?.y ?? bounds.y) * z + viewport.y,
        width: (geometry?.width ?? bounds.width) * z, height: (geometry?.height ?? bounds.height) * z };
    };
    const restrict = { x: -4, y: -4, width: width + 8, height: height + 8 };
    const grid = 28 * z * Math.max(1, Math.ceil(13 / (28 * z)));
    links.fillStyle = colors.grid;
    links.beginPath();
    const positiveMod = (value) => ((value % grid) + grid) % grid;
    for (let x = positiveMod(viewport.x); x < width; x += grid) {
      for (let y = positiveMod(viewport.y); y < height; y += grid) links.rect(x, y, 1.2, 1.2);
    }
    links.fill();
    const selection = new Map(selected.map((id, index) => [id, index + 1]));
    if (edges !== 'none') {
      links.lineWidth = z < .25 ? .75 : 1.4;
      links.strokeStyle = colors.line;
      links.beginPath();
      for (const edge of scene.edges) {
        if ((edges === 'selected' && !selection.has(edge.from) && !selection.has(edge.to)) ||
            ((edges === 'text' || edges === 'reference') && edge.kind !== edges) ||
            !scene.visibleIds.has(edge.from) || !scene.visibleIds.has(edge.to)) continue;
        const from = positions(scene.nodes.get(edge.from));
        const to = positions(scene.nodes.get(edge.to));
        const x1 = from.x + from.width, x2 = to.x, y1 = from.y + from.height / 2, y2 = to.y + to.height / 2;
        if (Math.min(x1, x2) > width || Math.max(x1, x2) < 0 || Math.min(y1, y2) > height || Math.max(y1, y2) < 0) continue;
        const radius = Math.max(28, Math.abs(x2 - x1) * .4);
        links.moveTo(x1, y1);
        links.bezierCurveTo(x1 + radius, y1, x2 - radius, y2, x2, y2);
      }
      links.stroke();
    }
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
        labels.fillStyle = `rgba(${r * 255},${g * 255},${b * 255},${a})`;
        labels.fillRect(rect.x, rect.y, rect.width, rect.height);
      }
    }
    for (const [node, rect] of visible) {
      const { x, y, width: w, height: h } = rect;
      const rank = selection.get(node.id);
      const failed = ['failed', 'cancelled', 'unknown', 'blocked'].includes(node.outputStatus)
        || ['failed', 'cancelled', 'unknown', 'blocked'].includes(node.taskStatus);
      labels.strokeStyle = rank ? colors.accent : (failed ? colors.fault : colors.line);
      labels.lineWidth = rank ? 2 : .8;
      labels.strokeRect(x, y, w, h);
      if (controlIds?.has(node.id)) continue;
      if (rank && z >= .3) {
        labels.fillStyle = colors.accent;
        labels.font = 'bold 11px system-ui';
        labels.fillRect(x + w - 24, y + 1, 23, 22);
        labels.fillStyle = colors.fill[0] > .5 ? '#ffffff' : '#19251a';
        labels.fillText(String(rank), x + w - 19, y + 16, 18);
        if (!(node.kind === 'group' && node.collapsed))
          labels.fillRect(x + w - 8, y + h - 8, 6, 6);
      }
      if (z < .27 || w < 44 || h < 15) continue;
      const asset = assetMap.get(node.assetId);
      const kind = asset?.kind ?? node.category ?? node.generator?.category;
      const state = node.outputStatus ?? node.taskStatus;
      const label = node.kind === 'task-output'
        ? text(state ? `status-${state}` : 'node-task-output')
        : node.kind === 'asset' && kind ? text(`kind${kind[0].toUpperCase() + kind.slice(1)}`)
          : text(node.kind === 'generator' ? (node.generator?.providerId ? 'channel' : 'simulation') : `node-${node.kind}`);
      const title = node.title || asset?.name || (node.kind === 'generator' ? text(node.multiViewGen ? 'generator-multiview' : `generator-${kind}`)
        : node.kind === 'task-output' ? text(`kind${kind ? kind[0].toUpperCase() + kind.slice(1) : 'Image'}`)
          : text(`node-${node.kind}`));
      const inset = Math.min(12, w * .12);
      const tagY = y + Math.min(19, h * .47);
      const titleY = y + Math.min(41, h * .77);
      labels.save();
      labels.beginPath();
      labels.rect(x + 1, y + 1, w - 2, h - 2);
      labels.clip();
      if (h > 32) {
        labels.font = '11px system-ui';
        labels.fillStyle = failed ? colors.fault : colors.muted;
        labels.fillText(label, x + inset, tagY, Math.max(1, w - inset * 2 - (rank ? 18 : 0)));
      }
      const titleSize = z > .6 ? 14 : 11;
      labels.fillStyle = colors.ink;
      labels.font = `600 ${titleSize}px system-ui`;
      labels.fillText(title, x + inset, titleY, Math.max(1, w - inset * 2));
      if (h >= 74 && w >= 94 && z >= .5) {
        if ((kind === 'image' || kind === 'mask' || kind === 'video') && node.assetId && !asset?.missing) {
          const image = thumbnail(node.assetId, asset?.sha256, kind === 'video');
          const wMax = w - inset * 2, hMax = h - (titleY - y) - inset - 8;
          if (image?.complete && image.naturalWidth && hMax > 0) {
            const scale = Math.min(wMax / image.naturalWidth, hMax / image.naturalHeight);
            const tw = image.naturalWidth * scale, th = image.naturalHeight * scale;
            labels.drawImage(image, x + (w - tw) / 2, titleY + 8, tw, th);
          } else {
            labels.fillStyle = colors.node;
            labels.fillRect(x + inset, titleY + 8, wMax, hMax);
          }
        } else {
          const detail = node.text || node.generator?.model || node.error || (asset?.missing ? text('missing') :
            node.kind === 'asset' && !node.assetId ? text('chooseProjectAsset') : '');
          if (detail) {
            labels.fillStyle = colors.muted;
            labels.font = '12px system-ui';
            const rows = detail.split(/\r?\n/).slice(0, Math.max(0, Math.min(5, Math.floor((h - 44) / 17))));
            rows.forEach((line, i) => labels.fillText(line, x + inset, titleY + 18 + i * 17, w - inset * 2));
          }
        }
      }
      labels.restore();
    }
  }

  return { invalidate };
}
