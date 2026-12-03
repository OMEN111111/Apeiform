import { viewsForMode } from './multiview-config.mjs';

function isDigitsOnly(str) {
  return /^-?(?:0|[1-9]\d{0,30})$/.test(str);
}

export function scanWorkflowRawIntegers(rawJson) {
  const result = new Map();
  if (typeof rawJson !== 'string' || !rawJson) return result;
  let i = 0;
  const n = rawJson.length;
  const skipWs = () => { while (i < n && /\s/.test(rawJson[i])) i++; };
  const readString = () => {
    if (rawJson[i] !== '"') return null;
    i++;
    let out = '';
    while (i < n) {
      const ch = rawJson[i++];
      if (ch === '"') return out;
      if (ch === '\\' && i < n) {
        const esc = rawJson[i++];
        if (esc === 'u' && i + 4 <= n) {
          out += String.fromCharCode(parseInt(rawJson.slice(i, i + 4), 16));
          i += 4;
        } else {
          out += esc === 'n' ? '\n' : esc === 'r' ? '\r' : esc === 't' ? '\t' : esc;
        }
      } else {
        out += ch;
      }
    }
    return out;
  };
  const readRawPrimitive = () => {
    const start = i;
    while (i < n && !',]} \t\r\n'.includes(rawJson[i])) i++;
    return rawJson.slice(start, i);
  };
  const skipValue = () => {
    skipWs();
    if (i >= n) return;
    const ch = rawJson[i];
    if (ch === '"') { readString(); return; }
    if (ch === '{') {
      i++;
      while (i < n) {
        skipWs();
        if (rawJson[i] === '}') { i++; return; }
        readString(); skipWs(); if (rawJson[i] === ':') i++;
        skipValue(); skipWs();
        if (rawJson[i] === ',') i++;
        else if (rawJson[i] === '}') { i++; return; }
      }
      return;
    }
    if (ch === '[') {
      i++;
      while (i < n) {
        skipWs();
        if (rawJson[i] === ']') { i++; return; }
        skipValue(); skipWs();
        if (rawJson[i] === ',') i++;
        else if (rawJson[i] === ']') { i++; return; }
      }
      return;
    }
    readRawPrimitive();
  };

  skipWs();
  if (rawJson[i] !== '{') return result;
  i++;
  while (i < n) {
    skipWs();
    if (rawJson[i] === '}') break;
    const nodeId = readString();
    skipWs();
    if (rawJson[i] === ':') i++;
    skipWs();
    if (rawJson[i] === '{') {
      i++;
      while (i < n) {
        skipWs();
        if (rawJson[i] === '}') { i++; break; }
        const prop = readString();
        skipWs();
        if (rawJson[i] === ':') i++;
        skipWs();
        if (prop === 'inputs' && rawJson[i] === '{') {
          i++;
          while (i < n) {
            skipWs();
            if (rawJson[i] === '}') { i++; break; }
            const inputName = readString();
            skipWs();
            if (rawJson[i] === ':') i++;
            skipWs();
            const ch = rawJson[i];
            if (ch === '"' || ch === '{' || ch === '[') {
              skipValue();
            } else {
              const rawToken = readRawPrimitive();
              if (nodeId && inputName && isDigitsOnly(rawToken)) {
                result.set(`${nodeId}.${inputName}`, rawToken);
              }
            }
            skipWs();
            if (rawJson[i] === ',') i++;
          }
        } else {
          skipValue();
        }
        skipWs();
        if (rawJson[i] === ',') i++;
      }
    } else {
      skipValue();
    }
    skipWs();
    if (rawJson[i] === ',') i++;
  }
  return result;
}

export function parseWorkflowSafe(rawJson) {
  const graph = JSON.parse(rawJson);
  const rawIntegers = scanWorkflowRawIntegers(rawJson);
  return { graph, rawIntegers };
}

export function serializeWorkflowWithRawIntegers(graph, rawIntegers) {
  if (!rawIntegers?.size) return JSON.stringify(graph);
  const markers = new Map();
  const clone = structuredClone(graph);
  for (const [key, rawToken] of rawIntegers) {
    const dot = key.indexOf('.');
    if (dot <= 0) continue;
    const nodeId = key.slice(0, dot);
    const inputName = key.slice(dot + 1);
    const inputs = clone[nodeId]?.inputs;
    if (!inputs || !(inputName in inputs)) continue;
    const val = inputs[inputName];
    if (typeof val === 'number' || (typeof val === 'string' && isDigitsOnly(val))) {
      const marker = `__APEIFORM_RAW_INT_${markers.size}__`;
      markers.set(JSON.stringify(marker), rawToken);
      inputs[inputName] = marker;
    }
  }
  let json = JSON.stringify(clone);
  for (const [quotedMarker, rawToken] of markers) {
    json = json.replaceAll(quotedMarker, rawToken);
  }
  return json;
}

export function isBigIntegerField(inputName, rawToken, spec) {
  if (typeof rawToken === 'string' && isDigitsOnly(rawToken) && rawToken.length >= 15) return true;
  if (spec?.type === 'int' && /seed/i.test(inputName)) return true;
  if ((rawToken !== undefined || spec?.type === 'int') && /^seed$|^noise_seed$/i.test(inputName)) return true;
  return false;
}

export function workflowEndpoints(model) {
  if (!model) return [];
  if (model.outputEndpoints?.length) return model.outputEndpoints.map((ep) => ({
    node: ep.node, label: ep.label ?? '', expectedCount: ep.expectedCount ?? null,
  }));
  return (model.outputs ?? []).map((node) => ({ node, label: '', expectedCount: null }));
}

export function analyzeWorkflow(rawJson) {
  const { graph, rawIntegers } = parseWorkflowSafe(rawJson);
  const entries = Object.entries(graph ?? {}).filter(([, node]) => node && typeof node.class_type === 'string' && node.inputs && typeof node.inputs === 'object');
  const links = new Map();
  const depended = new Set();
  for (const [nodeId, node] of entries) {
    for (const [inputName, value] of Object.entries(node.inputs ?? {})) {
      if (Array.isArray(value) && value.length === 2 && typeof value[0] === 'string' && Number.isInteger(value[1])) {
        const fromNode = value[0];
        const fromSlot = value[1];
        depended.add(fromNode);
        const srcNode = graph[fromNode];
        links.set(`${nodeId}.${inputName}`, {
          fromNode,
          fromSlot,
          fromClass: srcNode?.class_type ?? null,
          missing: !srcNode,
        });
      }
    }
  }

  // Trace positive / negative conditioning back to text encoder nodes
  const roleMap = new Map();
  const walkBack = (nodeId, role, visited = new Set()) => {
    if (!nodeId || visited.has(nodeId)) return;
    visited.add(nodeId);
    const node = graph[nodeId];
    if (!node) return;
    if (/TextEncode|Prompt|String/i.test(node.class_type)) {
      if (!roleMap.has(nodeId)) roleMap.set(nodeId, role);
    }
    for (const value of Object.values(node.inputs ?? {})) {
      if (Array.isArray(value) && value.length === 2 && typeof value[0] === 'string') {
        walkBack(value[0], role, visited);
      }
    }
  };
  for (const [, node] of entries) {
    for (const [inputName, value] of Object.entries(node.inputs ?? {})) {
      if (!Array.isArray(value) || value.length !== 2 || typeof value[0] !== 'string') continue;
      if (/^positive$/i.test(inputName) || /_pos$/i.test(inputName)) walkBack(value[0], 'positive');
      else if (/^negative$/i.test(inputName) || /_neg$/i.test(inputName)) walkBack(value[0], 'negative');
    }
  }

  const inferredBindings = [];
  let posIdx = 0, negIdx = 0, imgIdx = 0, maskIdx = 0;
  for (const [nodeId, node] of entries) {
    const cls = node.class_type;
    if (/LoadImageMask/i.test(cls) && typeof node.inputs.image === 'string') {
      inferredBindings.push({ node: nodeId, input: 'image', source: 'mask', index: maskIdx++, required: true });
    } else if (/LoadImage/i.test(cls) && typeof node.inputs.image === 'string') {
      inferredBindings.push({ node: nodeId, input: 'image', source: 'image', index: imgIdx++, required: true });
    } else if (/TextEncode/i.test(cls) && typeof node.inputs.text === 'string') {
      const role = roleMap.get(nodeId) ?? 'positive';
      inferredBindings.push({
        node: nodeId,
        input: 'text',
        source: role,
        index: role === 'negative' ? negIdx++ : posIdx++,
        required: role !== 'negative',
      });
    }
  }

  const candidateOutputs = entries
    .filter(([nodeId, node]) => node.class_type !== 'PreviewImage' && (!depended.has(nodeId) || /Save/i.test(node.class_type)))
    .map(([nodeId, node]) => ({ node: nodeId, classType: node.class_type }));

  return { graph, rawIntegers, entries, links, roleMap, inferredBindings, candidateOutputs };
}

export function resolveWorkflowSlots(model, selectedNodes, assetsById, schemaOverride = null) {
  const bindings = model?.bindings ?? [];
  const categorized = (model?.bindingVersion ?? 1) >= 2;
  const hasNegativeBinding = bindings.some((b) => b.source === 'negative');
  const schema = schemaOverride ?? model?.schema ?? {};
  const graph = model?.workflow ? JSON.parse(model.workflow) : {};

  const inputs = [];
  for (const node of selectedNodes ?? []) {
    if (!node || node.kind === 'generator' || node.kind === 'group') continue;
    if (node.kind === 'text') {
      if (!node.text?.trim()) continue;
      inputs.push({
        nodeId: node.id,
        kind: 'text',
        textRole: node.textRole ?? 'normal',
        text: node.text,
        label: node.title || node.text.trim().slice(0, 28),
      });
    } else if (node.kind === 'asset') {
      if (!node.assetId) continue;
      const asset = assetsById?.get(node.assetId);
      inputs.push({
        nodeId: node.id,
        kind: 'asset',
        assetKind: asset?.kind ?? 'image',
        label: node.title || asset?.name || node.assetId.slice(0, 8),
        missing: !asset || !!asset.missing,
      });
    } else if (node.kind === 'multiview') {
      const byView = new Map((node.multiView?.slots ?? []).map((s) => [s.view, s]));
      for (const view of viewsForMode(node.multiView?.mode)) {
        const slot = byView.get(view);
        if (!slot?.assetId) continue;
        const asset = assetsById?.get(slot.assetId);
        inputs.push({
          nodeId: node.id,
          inputKey: `${node.id}:${view}`,
          kind: 'asset',
          assetKind: asset?.kind ?? 'image',
          label: `${node.title || 'MV'} · ${view}`,
          missing: !asset || !!asset.missing,
        });
      }
    } else if (node.kind === 'task-output') {
      const asset = node.assetId ? assetsById?.get(node.assetId) : null;
      inputs.push({
        nodeId: node.id,
        inputKey: node.id,
        kind: 'task-output',
        assetKind: asset?.kind ?? node.category ?? 'image',
        label: node.title || asset?.name || node.id.slice(0, 8),
        missing: node.assetId ? !asset || !!asset.missing : false,
      });
    }
  }

  const consumed = new Set();
  const slots = [];
  const errors = [];
  for (const binding of bindings) {
    let pool;
    if (binding.source === 'positive') {
      pool = inputs.filter((i) => i.kind === 'text' && i.textRole !== 'negative');
    } else if (binding.source === 'negative') {
      pool = inputs.filter((i) => i.kind === 'text' && i.textRole === 'negative');
    } else if (binding.source === 'text') {
      pool = inputs.filter((i) => i.kind === 'text' && (!hasNegativeBinding || i.textRole !== 'negative'));
    } else if (categorized) {
      pool = inputs.filter((i) => i.kind !== 'text' && i.assetKind === binding.source);
    } else {
      pool = inputs.filter((i) => i.kind !== 'text');
    }
    const chosen = pool[binding.index] ?? null;
    const required = binding.required !== false;
    const defaultValue = graph[binding.node]?.inputs?.[binding.input];
    if (!chosen) {
      const mismatched = categorized && !['text', 'positive', 'negative'].includes(binding.source) &&
        inputs.some((i) => !consumed.has(i.inputKey ?? i.nodeId) && i.kind !== 'text' && i.assetKind !== binding.source &&
          !bindings.some((other) => other.source === i.assetKind));
      let status = required ? (mismatched ? 'type-mismatch' : 'missing') : 'default';
      if (status === 'missing' || status === 'type-mismatch') {
        errors.push({ node: binding.node, input: binding.input, source: binding.source, index: binding.index, status });
      }
      slots.push({ ...binding, required, chosen: null, status, defaultValue });
      continue;
    }
    if (!['text', 'positive', 'negative'].includes(binding.source) && chosen.assetKind !== binding.source) {
      errors.push({ node: binding.node, input: binding.input, source: binding.source, index: binding.index, status: 'type-mismatch', actualKind: chosen.assetKind });
      slots.push({ ...binding, required, chosen, status: 'type-mismatch', defaultValue });
      continue;
    }
    consumed.add(chosen.inputKey ?? chosen.nodeId);
    slots.push({ ...binding, required, chosen, status: 'matched', defaultValue });
  }
  const unmapped = inputs.filter((i) => !consumed.has(i.inputKey ?? i.nodeId));
  for (const extra of unmapped) {
    errors.push({ status: 'unmapped', inputNode: extra });
  }
  return { slots, unmapped, errors, schema };
}

export function inspectWorkflowHealth(model, overrides = null) {
  const warnings = [];
  if (!model?.workflow) return warnings;
  const { graph, links } = analyzeWorkflow(model.workflow);
  for (const [targetKey, link] of links) {
    if (link.missing) {
      warnings.push({ kind: 'missing-link', targetKey, fromNode: link.fromNode });
    }
  }
  const schema = model.schema ?? {};
  const hasSchema = Object.keys(schema).length > 0;
  if (!hasSchema) return warnings;

  let saved = {};
  try { saved = JSON.parse(overrides ?? '{}') || {}; } catch { saved = {}; }
  const boundKeys = new Set((model.bindings ?? []).map((b) => `${b.node}.${b.input}`));

  for (const [nodeId, node] of Object.entries(graph)) {
    const classType = node?.class_type;
    if (!classType) continue;
    const nodeSchema = schema[classType];
    if (!nodeSchema) {
      // Only warn if schema was probed and this non-Save/Preview class wasn't returned when explicitly probed
      continue;
    }
    for (const [inputName, origVal] of Object.entries(node.inputs ?? {})) {
      const fieldKey = `${nodeId}.${inputName}`;
      if (boundKeys.has(fieldKey) || (origVal !== null && typeof origVal === 'object')) continue;
      const spec = nodeSchema[inputName];
      const currentVal = saved[nodeId]?.[inputName] ?? origVal;
      if (spec?.type === 'choice' && Array.isArray(spec.choices)) {
        const valStr = currentVal == null ? '' : String(currentVal);
        if ((spec.choices.length > 0 || valStr !== '') && !spec.choices.includes(valStr)) {
          warnings.push({ kind: 'missing-choice', nodeId, classType, inputName, value: valStr });
        }
      }
    }
  }
  return warnings;
}
