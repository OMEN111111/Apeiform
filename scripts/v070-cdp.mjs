import { readFile, writeFile } from 'node:fs/promises';
import { resolve } from 'node:path';

const [portText, command, ...args] = process.argv.slice(2);
if (!portText || !command) {
  console.error('Usage: v070-cdp.mjs <port> <wait-ready|eval-file|click|run-agent|wait-agent|set-permission|fit|zoom-node|call-bridge|wait-tasks|wait-group|screenshot-web> ...');
  process.exit(2);
}
const port = Number(portText);

async function connect(timeoutMs = 30000) {
  const started = Date.now();
  let lastError = null;
  while (Date.now() - started < timeoutMs) {
    try {
      const targets = await fetch(`http://127.0.0.1:${port}/json/list`).then((response) => response.json());
      const page = targets.find((target) => target.type === 'page' && target.webSocketDebuggerUrl && !target.url.startsWith('devtools://'));
      if (!page) throw new Error('No WebView2 page target');
      const socket = new WebSocket(page.webSocketDebuggerUrl);
      await new Promise((resolveOpen, rejectOpen) => {
        socket.addEventListener('open', resolveOpen, { once: true });
        socket.addEventListener('error', () => rejectOpen(new Error('CDP WebSocket failed')), { once: true });
      });
      let sequence = 0;
      const pending = new Map();
      socket.addEventListener('message', (event) => {
        const message = JSON.parse(String(event.data));
        if (!message.id || !pending.has(message.id)) return;
        const { resolve: resolveCall, reject, timeout } = pending.get(message.id);
        pending.delete(message.id);
        clearTimeout(timeout);
        if (message.error) reject(new Error(message.error.message || 'CDP call failed'));
        else resolveCall(message.result);
      });
      const send = (method, params = {}) => new Promise((resolveCall, reject) => {
        const id = ++sequence;
        const timeout = setTimeout(() => {
          pending.delete(id);
          reject(new Error(`CDP timeout: ${method}`));
        }, 30000);
        pending.set(id, { resolve: resolveCall, reject, timeout });
        socket.send(JSON.stringify({ id, method, params }));
      });
      await send('Runtime.enable');
      return { send, close: () => socket.close() };
    } catch (error) {
      lastError = error;
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 300));
    }
  }
  throw new Error(`Unable to connect to WebView2 CDP on ${port}: ${lastError?.message || 'timeout'}`);
}

async function evaluate(send, expression) {
  const response = await send('Runtime.evaluate', {
    expression,
    awaitPromise: true,
    returnByValue: true,
    userGesture: true,
  });
  if (response.exceptionDetails) {
    const detail = response.exceptionDetails.exception?.description || response.exceptionDetails.text || 'evaluation failed';
    throw new Error(detail);
  }
  return response.result?.value;
}

function bridgeExpression(method, payload = null) {
  return `(async () => {
    const bridge = await import('./bridge.mjs');
    return await bridge.request(${JSON.stringify(method)}, ${JSON.stringify(payload)});
  })()`;
}

const terminal = new Set(['succeeded', 'failed', 'partial', 'cancelled', 'blocked', 'unknown', 'interrupted']);
let connection;
try {
  connection = await connect();
  const { send, close } = connection;
  let result;
  if (command === 'wait-ready') {
    result = await evaluate(send, `({ ready: document.readyState, hasCanvas: !!document.getElementById('canvas-view'), hasBridge: !!globalThis.chrome?.webview })`);
  } else if (command === 'eval-file') {
    const expression = await readFile(resolve(args[0]), 'utf8');
    result = await evaluate(send, expression);
  } else if (command === 'click') {
    result = await evaluate(send, `(() => { const el = document.querySelector(${JSON.stringify(args[0])}); if (!el) return false; el.click(); return true; })()`);
  } else if (command === 'set-permission') {
    result = await evaluate(send, `(() => { const el = document.getElementById('agent-perm-mode-select'); if (!el) return false; el.value = ${JSON.stringify(args[0])}; el.dispatchEvent(new Event('change', { bubbles: true })); return el.value; })()`);
  } else if (command === 'fit') {
    result = await evaluate(send, `(() => { const el = document.getElementById('fit-canvas'); if (!el) return false; el.click(); return true; })()`);
  } else if (command === 'zoom-node') {
    const [nodeId, delta = '-600'] = args;
    result = await evaluate(send, `(() => {
      const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
      if (!card) return false;
      const rect = card.getBoundingClientRect();
      const x = Math.max(1, rect.left + rect.width / 2);
      const y = Math.max(1, rect.top + rect.height / 2);
      const event = new WheelEvent('wheel', { deltaY: ${Number(delta)}, clientX: x, clientY: y, bubbles: true, cancelable: true });
      card.dispatchEvent(event);
      return { x, y, zoom: document.getElementById('zoom-value')?.textContent || '' };
    })()`);
  } else if (command === 'focus-node') {
    const [manifestPath, canvasId, nodeId, targetZoomText = '0.95'] = args;
    await evaluate(send, `(() => { const button = document.getElementById('save-button'); if (button) button.click(); return true; })()`);
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 800));
    const project = await evaluate(send, bridgeExpression('projects.open', { manifestPath }));
    const canvas = (project?.canvases ?? []).find((item) => item.canvasId === canvasId);
    const graph = canvas?.graph;
    const node = (graph?.nodes ?? []).find((item) => item.id === nodeId);
    if (!graph || !node) throw new Error(`Node ${nodeId} is not present in the saved canvas graph.`);
    const viewport = graph.viewport;
    const stageRect = await evaluate(send, `(() => { const rect = document.getElementById('canvas-stage').getBoundingClientRect(); return { left: rect.left, top: rect.top, width: rect.width, height: rect.height }; })()`);
    const clientX = stageRect.left + viewport.x + (node.x + node.width / 2) * viewport.zoom;
    const clientY = stageRect.top + viewport.y + (node.y + node.height / 2) * viewport.zoom;
    if (clientX < stageRect.left || clientX > stageRect.left + stageRect.width ||
        clientY < stageRect.top || clientY > stageRect.top + stageRect.height) {
      throw new Error(`Node ${nodeId} center is outside the visible canvas after save.`);
    }
    const currentZoom = Number(viewport.zoom) || 0.3;
    const stageCenterX = stageRect.left + stageRect.width / 2;
    const stageCenterY = stageRect.top + stageRect.height / 2;
    const panX = stageCenterX - clientX;
    const panY = stageCenterY - clientY;
    if (Math.abs(panX) > 2 || Math.abs(panY) > 2) {
      await evaluate(send, `(() => {
        const stage = document.getElementById('canvas-stage');
        const startX = ${stageRect.left + 12};
        const startY = ${stageRect.top + 12};
        const init = { bubbles: true, cancelable: true, button: 1, buttons: 4, pointerId: 9, clientX: startX, clientY: startY };
        stage.dispatchEvent(new PointerEvent('pointerdown', init));
        window.dispatchEvent(new PointerEvent('pointermove', { ...init, clientX: startX + ${panX}, clientY: startY + ${panY} }));
        window.dispatchEvent(new PointerEvent('pointerup', { ...init, buttons: 0, clientX: startX + ${panX}, clientY: startY + ${panY} }));
        return true;
      })()`);
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 250));
    }
    let targetZoom = Math.max(currentZoom, Number(targetZoomText) || 0.95);
    targetZoom = Math.min(
      targetZoom,
      Math.max(currentZoom, (stageRect.width - 80) / node.width),
      Math.max(currentZoom, (stageRect.height - 80) / node.height),
    );
    const deltaY = Math.max(-900, Math.min(0, -Math.log(targetZoom / currentZoom) / 0.00145));
    result = await evaluate(send, `(() => {
      const stage = document.getElementById('canvas-stage');
      const event = new WheelEvent('wheel', {
        deltaY: ${deltaY},
        clientX: ${stageCenterX},
        clientY: ${stageCenterY},
        bubbles: true,
        cancelable: true,
      });
      stage.dispatchEvent(event);
      return { clientX: ${clientX}, clientY: ${clientY} };
    })()`);
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 450));
    result = await evaluate(send, `(() => ({
      zoom: document.getElementById('zoom-value')?.textContent || '',
      cardFound: !!document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']'),
    }))()`);
  } else if (command === 'run-agent') {
    const nodeId = args[0];
    result = await evaluate(send, `(() => {
      const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
      const button = card?.querySelector('[data-node-control="agent-run-btn"]');
      if (!button) return { ok: false, reason: 'agent-run-button-not-found' };
      button.click();
      return { ok: true, disabled: button.disabled, status: card.dataset.agentStatus || '' };
    })()`);
  } else if (command === 'wait-agent') {
    const [nodeId, timeoutText = '900000'] = args;
    const timeoutMs = Number(timeoutText);
    const started = Date.now();
    let status = '';
    while (Date.now() - started < timeoutMs) {
      status = await evaluate(send, `document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']')?.dataset.agentStatus || ''`);
      if (['succeeded', 'failed', 'cancelled'].includes(status)) break;
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 800));
    }
    if (!['succeeded', 'failed', 'cancelled'].includes(status)) throw new Error(`Agent node ${nodeId} did not reach a terminal state (last=${status || 'missing'})`);
    result = await evaluate(send, `(() => {
      const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
      const agent = card?.querySelector('[data-node-control="agent-summary"]');
      const error = card?.querySelector('[data-node-control="agent-error"]');
      return { status: card?.dataset.agentStatus || '', summary: agent && !agent.hidden ? agent.textContent : '', error: error && !error.hidden ? error.textContent : '' };
    })()`);
  } else if (command === 'run-agent-wait') {
    const [nodeId, timeoutText = '1200000', allowedPermissionTool = ''] = args;
    const timeoutMs = Number(timeoutText);
    await evaluate(send, `(() => {
      const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
      const header = card?.querySelector('.canvas-node-header');
      if (!header) return false;
      const rect = header.getBoundingClientRect();
      const init = { bubbles: true, cancelable: true, button: 0, pointerId: 1, clientX: rect.left + 24, clientY: rect.top + Math.min(18, rect.height / 2) };
      header.dispatchEvent(new PointerEvent('pointerdown', init));
      header.dispatchEvent(new PointerEvent('pointerup', init));
      return true;
    })()`);
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 350));
    let clicked = null;
    for (let attempt = 0; attempt < 40; attempt++) {
      clicked = await evaluate(send, `(() => {
        const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
        const button = card?.querySelector('[data-node-control="agent-run-btn"]');
        if (!button) return { ok: false, reason: 'agent-run-button-not-found', disabled: true };
        if (button.disabled) return { ok: false, reason: 'agent-run-button-disabled', disabled: true };
        button.click();
        return { ok: true, disabled: false };
      })()`);
      if (clicked?.ok) break;
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 300));
    }
    if (!clicked?.ok) throw new Error(clicked?.reason || 'Unable to click Agent run');
    const started = Date.now();
    let status = '';
    const approved = [];
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 1800));
    status = await evaluate(send, `document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']')?.dataset.agentStatus || ''`);
    if (!status || status === 'idle') {
      let retryClick = null;
      for (let attempt = 0; attempt < 30; attempt++) {
        retryClick = await evaluate(send, `(() => {
          const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
          const button = card?.querySelector('[data-node-control="agent-run-btn"]');
          if (!button) return { ok: false, reason: 'agent-run-button-not-found' };
          if (button.disabled) return { ok: false, reason: 'agent-run-button-disabled' };
          button.click();
          return { ok: true };
        })()`);
        if (retryClick?.ok) break;
        await new Promise((resolveDelay) => setTimeout(resolveDelay, 300));
      }
      if (!retryClick?.ok) throw new Error(retryClick?.reason || 'Unable to click Agent run');
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 1600));
      status = await evaluate(send, `document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']')?.dataset.agentStatus || ''`);
      if (!status || status === 'idle') throw new Error('Agent run did not start');
    }
    while (Date.now() - started < timeoutMs) {
      status = await evaluate(send, `document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']')?.dataset.agentStatus || ''`);
      if (['succeeded', 'failed', 'cancelled'].includes(status)) break;
      if (allowedPermissionTool) {
        const approval = await evaluate(send, `(() => {
          const cards = [...document.querySelectorAll('#agent-perm-slot .agent-perm-card[data-state="pending"]')];
          for (const card of cards) {
            const tool = card.querySelector('.agent-perm-tool')?.textContent?.trim() || '';
            const risk = card.dataset.risk || '';
            if (tool !== ${JSON.stringify(allowedPermissionTool)} || risk !== 'L2') continue;
            const button = card.querySelector('.agent-perm-actions button.primary');
            if (!button) continue;
            const title = card.querySelector('.agent-perm-subtitle')?.textContent?.trim() || tool;
            button.click();
            return { approved: true, tool, title, risk };
          }
          const unexpected = cards.find((card) => card.dataset.risk === 'L3');
          return unexpected ? { approved: false, blocked: 'L3 permission requested' } : { approved: false };
        })()`);
        if (approval?.blocked) throw new Error(approval.blocked);
        if (approval?.approved) approved.push(approval);
      }
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 650));
    }
    if (!['succeeded', 'failed', 'cancelled'].includes(status)) throw new Error(`Agent node ${nodeId} did not reach a terminal state (last=${status || 'missing'})`);
    const detail = await evaluate(send, `(() => {
      const card = document.querySelector('[data-node-id=' + JSON.stringify(${JSON.stringify(nodeId)}) + ']');
      const agent = card?.querySelector('[data-node-control="agent-summary"]');
      const error = card?.querySelector('[data-node-control="agent-error"]');
      return { status: card?.dataset.agentStatus || '', summary: agent && !agent.hidden ? agent.textContent : '', error: error && !error.hidden ? error.textContent : '' };
    })()`);
    result = { ...detail, approved };
  } else if (command === 'call-bridge') {
    const [method, payloadFile] = args;
    let payload = null;
    if (payloadFile) payload = JSON.parse(await readFile(resolve(payloadFile), 'utf8'));
    result = await evaluate(send, bridgeExpression(method, payload));
  } else if (command === 'wait-tasks') {
    const [manifestPath, canvasId, taskIdsText, timeoutText = '900000'] = args;
    const taskIds = taskIdsText.split(',').map((id) => id.trim()).filter(Boolean);
    const timeoutMs = Number(timeoutText);
    const started = Date.now();
    let summaries = [];
    while (Date.now() - started < timeoutMs) {
      let queue;
      try {
        queue = await evaluate(send, bridgeExpression('tasks.list', { manifestPath, canvasId }));
      } catch (error) {
        if (!/Another process has this project open|busy|try again/i.test(String(error?.message || error))) throw error;
        await new Promise((resolveDelay) => setTimeout(resolveDelay, 1000));
        continue;
      }
      const byId = new Map((queue?.tasks ?? []).map((task) => [task.taskId, task]));
      summaries = taskIds.map((id) => byId.get(id)).filter(Boolean);
      if (summaries.length === taskIds.length && summaries.every((task) => terminal.has(task.status))) break;
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 1000));
    }
    if (summaries.length !== taskIds.length || summaries.some((task) => !terminal.has(task.status))) {
      throw new Error(`Tasks did not finish: ${JSON.stringify(summaries.map((task) => ({ taskId: task.taskId, status: task.status })))}`);
    }
    result = summaries.map((task) => ({
      taskId: task.taskId,
      status: task.status,
      errorCode: task.errorCode || null,
      error: task.error || null,
      outputs: (task.outputs ?? []).map((output) => ({
        nodeId: output.nodeId,
        assetId: output.assetId,
        status: output.status,
        label: output.label,
        outputIndex: output.outputIndex,
      })),
    }));
  } else if (command === 'wait-group') {
    const [manifestPath, canvasId, groupId, expectedText, timeoutText = '900000'] = args;
    const expected = Number(expectedText);
    const timeoutMs = Number(timeoutText);
    const started = Date.now();
    let matched = [];
    while (Date.now() - started < timeoutMs) {
      let queue;
      try {
        queue = await evaluate(send, bridgeExpression('tasks.list', { manifestPath, canvasId }));
      } catch (error) {
        if (!/Another process has this project open|busy|try again/i.test(String(error?.message || error))) throw error;
        await new Promise((resolveDelay) => setTimeout(resolveDelay, 1000));
        continue;
      }
      matched = (queue?.tasks ?? []).filter((task) => task.requestId === groupId || task.submissionGroupId === groupId);
      if (matched.length >= expected && matched.every((task) => terminal.has(task.status))) break;
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 1000));
    }
    if (matched.length < expected || matched.some((task) => !terminal.has(task.status))) {
      throw new Error(`Task group ${groupId} did not finish: ${JSON.stringify(matched.map((task) => ({ taskId: task.taskId, status: task.status })))}`);
    }
    result = matched.map((task) => ({
      taskId: task.taskId,
      requestId: task.requestId,
      submissionGroupId: task.submissionGroupId || null,
      status: task.status,
      errorCode: task.errorCode || null,
      error: task.error || null,
      outputs: (task.outputs ?? []).map((output) => ({
        nodeId: output.nodeId,
        assetId: output.assetId,
        status: output.status,
        label: output.label,
        outputIndex: output.outputIndex,
      })),
    }));
  } else if (command === 'click-at') {
    const [xText, yText, modifier = ''] = args;
    const x = Number(xText), y = Number(yText);
    let mask = 0;
    if (modifier.includes('alt')) mask |= 1;
    if (modifier.includes('ctrl')) mask |= 2;
    if (modifier.includes('meta')) mask |= 4;
    if (modifier.includes('shift')) mask |= 8;
    await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y, modifiers: mask });
    await send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', buttons: 1, clickCount: 1, modifiers: mask });
    await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', buttons: 0, clickCount: 1, modifiers: mask });
    result = { x, y, modifier };
  } else if (command === 'drag') {
    const [x1Text, y1Text, x2Text, y2Text, modifier = ''] = args;
    const x1 = Number(x1Text), y1 = Number(y1Text), x2 = Number(x2Text), y2 = Number(y2Text);
    let mask = 0;
    if (modifier.includes('alt')) mask |= 1;
    if (modifier.includes('ctrl')) mask |= 2;
    if (modifier.includes('meta')) mask |= 4;
    if (modifier.includes('shift')) mask |= 8;
    await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: x1, y: y1, modifiers: mask });
    await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: x1, y: y1, button: 'left', buttons: 1, clickCount: 1, modifiers: mask });
    for (let step = 1; step <= 12; step++) {
      const x = Math.round(x1 + (x2 - x1) * step / 12);
      const y = Math.round(y1 + (y2 - y1) * step / 12);
      await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y, button: 'left', buttons: 1, modifiers: mask });
      await new Promise((resolveDelay) => setTimeout(resolveDelay, 20));
    }
    await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: x2, y: y2, button: 'left', buttons: 0, clickCount: 1, modifiers: mask });
    result = { x1, y1, x2, y2, modifier };
  } else if (command === 'screenshot-web') {
    const capture = await send('Page.captureScreenshot', { format: 'png', fromSurface: true });
    await writeFile(resolve(args[0]), Buffer.from(capture.data, 'base64'));
    result = { saved: resolve(args[0]) };
  } else if (command === 'type-text') {
    const text = args.join(' ');
    await send('Input.insertText', { text });
    result = { length: text.length };
  } else {
    throw new Error(`Unknown command: ${command}`);
  }
  console.log(typeof result === 'string' ? result : JSON.stringify(result, null, 2));
} finally {
  connection?.close?.();
}
