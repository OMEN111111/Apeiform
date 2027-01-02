export const AGENT_TASK_TYPES = ['blender_model', 'blender_model_batch', 'assembly', 'material', 'acceptance', 'free'];
export const AGENT_STATUSES = ['idle', 'running', 'succeeded', 'failed', 'cancelled'];
const BATCH_ITEM_STATUSES = ['pending', 'queued', 'running', 'succeeded', 'failed', 'cancelled'];

const templateAliases = [
  ['arch_wall', /拱门|拱券|arch/i],
  ['window_wall', /窗|window/i],
  ['pillar', /柱|pillar|column/i],
  ['steps', /台阶|阶梯|楼梯|steps?|stairs?/i],
  ['wall_segment', /墙段|墙体|墙面|wall/i],
  ['box_block', /体块|灰盒|方块|box|block/i],
];

export function defaultAgentTaskData(overrides = {}) {
  return {
    taskType: 'blender_model',
    instructions: '',
    channelId: '',
    modelId: '',
    reasoningEffort: '',
    status: 'idle',
    progress: 0,
    summary: null,
    error: null,
    sessionId: null,
    turnId: null,
    internalManifestId: null,
    runCount: 0,
    runId: null,
    ...overrides,
  };
}

export function normalizeAgentTaskData(data) {
  const merged = defaultAgentTaskData(data ?? {});
  const batchItems = Array.isArray(merged.batchItems)
    ? merged.batchItems.slice(0, 8).map((item) => ({
      code: String(item?.code ?? ''),
      name: String(item?.name ?? ''),
      templateType: String(item?.templateType ?? 'box_block'),
      length: Number(item?.length) > 0 ? Number(item.length) : 1,
      width: Number(item?.width) > 0 ? Number(item.width) : 0.4,
      height: Number(item?.height) > 0 ? Number(item.height) : 1,
      instructions: String(item?.instructions ?? ''),
      status: BATCH_ITEM_STATUSES.includes(item?.status) ? item.status : 'pending',
      attempts: Math.max(0, Number.isFinite(Number(item?.attempts)) ? Math.round(Number(item.attempts)) : 0),
      itemId: item?.itemId ?? null,
      taskId: item?.taskId ?? null,
      exportedAssetId: item?.exportedAssetId ?? null,
      previewAssetId: item?.previewAssetId ?? null,
      exportRelativePath: item?.exportRelativePath ?? null,
      error: item?.error ?? null,
    }))
    : null;
  return {
    ...merged,
    taskType: AGENT_TASK_TYPES.includes(merged.taskType) ? merged.taskType : 'free',
    status: AGENT_STATUSES.includes(merged.status) ? merged.status : 'idle',
    progress: Math.min(100, Math.max(0, Number.isFinite(Number(merged.progress)) ? Math.round(Number(merged.progress)) : 0)),
    instructions: typeof merged.instructions === 'string' ? merged.instructions : '',
    channelId: typeof merged.channelId === 'string' ? merged.channelId : '',
    modelId: typeof merged.modelId === 'string' ? merged.modelId : '',
    reasoningEffort: typeof merged.reasoningEffort === 'string' ? merged.reasoningEffort : '',
    runCount: Math.max(0, Number.isFinite(Number(merged.runCount)) ? Math.round(Number(merged.runCount)) : 0),
    batchItems,
  };
}

export function parseModelingInstructions(text = '', fallbackName = '模块') {
  const source = String(text ?? '');
  const dims = source.match(/(\d+(?:\.\d+)?)\s*(?:m|米)?\s*[x×*]\s*(\d+(?:\.\d+)?)\s*(?:m|米)?\s*[x×*]\s*(\d+(?:\.\d+)?)/i);
  const length = dims ? Number(dims[1]) : 1;
  const width = dims ? Number(dims[2]) : 0.4;
  const height = dims ? Number(dims[3]) : 1;
  const named = source.match(/(?:长|length)\s*[:：=]?\s*(\d+(?:\.\d+)?)[^\d]+(?:宽|width)\s*[:：=]?\s*(\d+(?:\.\d+)?)[^\d]+(?:高|height)\s*[:：=]?\s*(\d+(?:\.\d+)?)/i);
  const l = named ? Number(named[1]) : length;
  const w = named ? Number(named[2]) : width;
  const h = named ? Number(named[3]) : height;
  const templateType = templateAliases.find(([, pattern]) => pattern.test(source))?.[0] ?? 'box_block';
  return {
    templateType,
    length: Number.isFinite(l) && l > 0.01 && l <= 500 ? l : 1,
    width: Number.isFinite(w) && w > 0.01 && w <= 500 ? w : 0.4,
    height: Number.isFinite(h) && h > 0.01 && h <= 500 ? h : 1,
    name: fallbackName.trim() || '模块',
  };
}

export function nextModelingItemCode(runCount = 1, timestamp = Date.now()) {
  const offset = Math.max(0, Number.isFinite(Number(runCount)) ? Math.round(Number(runCount)) : 0) * 37;
  const digits = String((Math.trunc(timestamp) + offset) % 10000).padStart(4, '0');
  return `A${digits}`;
}

function inferTemplateType(text) {
  return templateAliases.find(([, pattern]) => pattern.test(text))?.[0] ?? 'box_block';
}

export function parseBatchModelingInstructions(text = '') {
  const lines = String(text ?? '').split(/\r?\n/)
    .map((line) => line.trim().replace(/^(?:[-*]|\d+[.)、])\s*/, ''))
    .filter(Boolean);
  const items = [];
  const errors = [];
  for (let index = 0; index < lines.length && items.length < 8; index++) {
    const line = lines[index];
    const parts = line.split('|').map((part) => part.trim());
    let code = '';
    let name = '';
    let templateType = '';
    let dimensionsText = line;
    let detail = line;
    if (parts.length >= 4) {
      code = parts[0];
      name = parts[1];
      templateType = parts[2];
      dimensionsText = parts[3];
      detail = parts.slice(4).join(' | ') || name;
    } else {
      const codeMatch = line.match(/^([ABM]\d{2,4})\b/i);
      code = codeMatch?.[1]?.toUpperCase() ?? '';
      name = line.replace(/^[ABM]\d{2,4}\s*/i, '').split(/[，,。；;]/)[0].trim().slice(0, 60);
    }
    if (!/^[ABM]\d{2,4}$/i.test(code)) code = `A${String(index + 1).padStart(2, '0')}`;
    code = code.toUpperCase();
    if (!name) name = `模块 ${code}`;
    const explicitTemplate = BlenderTemplateNames.has(templateType) ? templateType : '';
    const parsed = parseModelingInstructions(`${templateType} ${name} ${dimensionsText} ${detail}`, name);
    const dimsMatch = String(dimensionsText).match(/(\d+(?:\.\d+)?)\s*(?:m|米)?\s*[x×*]\s*(\d+(?:\.\d+)?)\s*(?:m|米)?\s*[x×*]\s*(\d+(?:\.\d+)?)/i);
    if (!dimsMatch) {
      errors.push(`${code}: 需要“长x宽x高m”尺寸`);
      continue;
    }
    items.push({
      code,
      name: name.slice(0, 80),
      templateType: explicitTemplate || inferTemplateType(`${templateType} ${name} ${detail}`),
      length: parsed.length,
      width: parsed.width,
      height: parsed.height,
      instructions: detail.trim().slice(0, 1200) || name,
      status: 'pending',
      attempts: 0,
      itemId: null,
      taskId: null,
      exportedAssetId: null,
      previewAssetId: null,
      exportRelativePath: null,
      error: null,
    });
  }
  if (!lines.length) errors.push('请至少填写一个模块');
  if (lines.length > 8) errors.push('一次批量建模最多 8 个模块');
  const duplicateCodes = items.map((item) => item.code).filter((code, index, list) => list.indexOf(code) !== index);
  if (duplicateCodes.length) errors.push(`模块代码重复：${[...new Set(duplicateCodes)].join('、')}`);
  return { items, errors };
}

const BlenderTemplateNames = new Set(['wall_segment', 'arch_wall', 'pillar', 'steps', 'window_wall', 'box_block']);

export function channelNodeAvailability(channel) {
  if (!channel) return { available: false, reason: '未选择本地 Agent 渠道' };
  if (!channel.added) return { available: false, reason: '渠道尚未添加到设置' };
  if (!channel.enabled) return { available: false, reason: '渠道已在设置中停用' };
  if (!channel.implemented) return { available: false, reason: '此渠道的接入尚未完成' };
  if (!channel.installed) return { available: false, reason: '本机尚未安装该渠道' };
  if (channel.authState === 'LoggedOut') return { available: false, reason: '渠道尚未登录' };
  if (!channel.supportsMcpInjection) return { available: false, reason: '此渠道暂不支持把任务结果写回画布' };
  if (channel.available === false || (channel.available == null && channel.status !== 'ready')) {
    return { available: false, reason: channel.unavailableReason || channel.warnings?.[0] || '渠道当前不可用，请先在设置页验证' };
  }
  return { available: true, reason: '' };
}

export function outputKindsForTask(taskType) {
  if (taskType === 'blender_model' || taskType === 'blender_model_batch' || taskType === 'assembly' || taskType === 'acceptance') return ['model'];
  if (taskType === 'material') return ['image', 'model'];
  return ['text', 'image', 'model', 'video'];
}

export function buildAgentPrompt({
  taskType,
  instructions,
  agentNodeId,
  agentRunId = null,
  manifestId = null,
  itemId = null,
  modeling = null,
  batchItems = [],
  sources = [],
}) {
  const cleanInstructions = String(instructions ?? '').trim() || '按所选源节点完成任务。';
  const sourceLines = sources.length
    ? sources.map((source) => `- ${source.kind || '节点'}「${source.title || source.id}」${source.assetId ? `，资产 ${source.assetId}` : ''}，节点 ${source.id}`).join('\n')
    : '- 无额外源节点';
  if (taskType === 'blender_model') {
    const dims = modeling ?? parseModelingInstructions(cleanInstructions);
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行 Blender 建模任务。',
      `Agent 节点 ID：${agentNodeId}`,
      `内部建模数据：manifestId=${manifestId}，itemId=${itemId}`,
      `模板：${dims.templateType}；尺寸（米）：${dims.length} × ${dims.width} × ${dims.height}`,
      `要求：${cleanInstructions}`,
      '源节点：',
      sourceLines,
      '必须调用 apeiform_blender_model_item，并传入 agentNodeId、manifestId、itemId、templateType、exportFormat="glb"、writeBackManifest=true。不要修改或删除源节点。工具会自动新建并连接模型节点。',
    ].join('\n');
  }
  if (taskType === 'blender_model_batch') {
    const lines = batchItems.map((item) => {
      const template = item.templateType || inferTemplateType(`${item.name} ${item.instructions}`);
      return `- itemId=${item.itemId}；代码=${item.code}；名称=${item.name}；模板=${template}；尺寸=${item.length}×${item.width}×${item.height}m；说明=${item.instructions || item.name}`;
    });
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行批量模块建模。',
      `Agent 节点 ID：${agentNodeId}`,
      `内部建模数据：manifestId=${manifestId}`,
      `要求：${cleanInstructions}`,
      '模块队列（必须严格按此顺序建模）：',
      ...lines,
      '必须一次调用 apeiform_blender_model_items，传入 agentNodeId、manifestId、exportFormat="glb"、writeBackManifest=true、retryFailed=true，并把上面的每个模块作为 items 条目（包含 itemId、itemCode、templateType、resultTitle）。该工具会逐模块排队执行、失败自动重试一次、继续其余模块，并为每个成功模块自动新建并连接模型节点。不要逐个改调单模块工具，不要创建或修改源节点。',
    ].join('\n');
  }
  if (taskType === 'assembly') {
    const models = sources.filter((source) => source.assetId && (source.assetKind === 'model' || source.kind === 'task-output'));
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行模块组装。',
      `Agent 节点 ID：${agentNodeId}${agentRunId ? `；本次运行 ID：${agentRunId}` : ''}`,
      `要求：${cleanInstructions}`,
      '源模型资产：',
      ...models.map((source) => `- ${source.title || source.id}，assetId=${source.assetId}`),
      '必须调用 apeiform_blender_assemble_models，并为每个源模型填写 position、rotationDeg、scale。若说明要求无缝拼接或把台阶对准拱门/入口，请按模块实际尺寸计算位置，并选择能保持该对齐关系的 gridUnitMeters（例如 0.1m 或 0.25m）；传入 agentNodeId、agentRunId、referenceNote、gridUnitMeters、snapToGrid=true、alignToGround=true、exportFormat="glb"、resultTitle。不要修改或删除源节点。工具会在隔离 Blender 中真实施加变换与吸附、导出、入库并新建模型节点。',
    ].join('\n');
  }
  if (taskType === 'material') {
    const models = sources.filter((source) => source.assetId && source.assetKind === 'model');
    const references = sources.filter((source) => source.assetId && source.assetKind === 'image');
    const pbrSources = references.flatMap((source) => {
      const title = String(source.title || '');
      const kind = /base\s*color/i.test(title) ? 'baseColor'
        : /normal/i.test(title) ? 'normal'
        : /roughness/i.test(title) ? 'roughness'
          : null;
      return kind ? [{ kind, assetId: source.assetId, title }] : [];
    });
    const hasBaseColor = pbrSources.some((item) => item.kind === 'baseColor');
    const textureGuidance = hasBaseColor
      ? `已连入 PBR 贴图节点。对每个源模型调用工具时都传入 textureAssets=${JSON.stringify(pbrSources.map(({ kind, assetId }) => ({ kind, assetId })))}，不要传 textureKinds、providerId、modelId 或 referenceAssetIds，不要重新生成贴图；工具会复用同一组贴图节点并连接到每个模型。`
      : models.length > 1
        ? '有多个源模型：先对第一个模型调用工具生成 BaseColor/Normal/Roughness 三张贴图；随后把第一次返回的 textureAssets 原样传给其余模型逐个调用工具，复用同一组贴图，不要重复生成贴图。'
        : '调用工具时传入 textureKinds=["baseColor","normal","roughness"] 生成完整 BaseColor/Normal/Roughness PBR 贴图组。';
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行材质制作。',
      `Agent 节点 ID：${agentNodeId}${agentRunId ? `；本次运行 ID：${agentRunId}` : ''}`,
      `要求：${cleanInstructions}`,
      '源模型与参考资产：',
      ...models.map((source) => `- ${source.title || source.id}，assetId=${source.assetId}`),
      ...references.map((source) => `- 参考图 ${source.title || source.id}，assetId=${source.assetId}`),
      textureGuidance,
      '对每个源模型必须调用 apeiform_blender_apply_materials，传入 sourceModelAssetId、prompt、agentNodeId、agentRunId、exportFormat="glb"、resultTitle；referenceAssetIds 仅在所选图片渠道支持图片输入时传入，默认最便宜的本地工作流若只接收文本则不传参考图。不要伪造贴图或模型；未配置图片渠道或生成失败时如实报告。工具会复用现有图片生成渠道、按 BaseColor/Normal/Roughness 规范命名并真实绑定 Principled BSDF、入库并新建去重后的图片节点组与模型节点。',
    ].join('\n');
  }
  if (taskType === 'acceptance') {
    const models = sources.filter((source) => source.assetId && source.assetKind === 'model');
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行 Blender 验收导出。',
      `Agent 节点 ID：${agentNodeId}${agentRunId ? `；本次运行 ID：${agentRunId}` : ''}`,
      `要求：${cleanInstructions}`,
      '待验收模型：',
      ...models.map((source) => `- ${source.title || source.id}，assetId=${source.assetId}`),
      '必须调用 apeiform_blender_acceptance_export，传入 sourceModelAssetId、agentNodeId、agentRunId、renderPreview=true、resultTitle。工具会在隔离 Blender 中整理 Apeiform_Acceptance 集合、导出 GLB 与 FBX、生成预览 PNG、打包贴图保存 .blend，并把三条文件路径与实测尺寸回写到新建模型节点。不要用文字结果代替文件。',
    ].join('\n');
  }
  const taskLabel = '自由任务';
  return [
    `请作为 Apeiform 画布里的 Agent 节点执行「${taskLabel}」。`,
    `Agent 节点 ID：${agentNodeId}${agentRunId ? `；本次运行 ID：${agentRunId}` : ''}`,
    `要求：${cleanInstructions}`,
    '源节点：',
    sourceLines,
    '请复用 Apeiform MCP 与现有渠道能力完成工作；只通过现有图片、模型、视频或文本节点提交结果，不要创建生产阶段、确认门或资产清单节点。不要修改或删除源节点。',
  ].join('\n');
}

export function resultNodePlan({
  taskType,
  title,
  exportedAssetId,
  previewAssetId,
  exportRelativePath,
  measuredLength,
  measuredWidth,
  measuredHeight,
  summary,
  blendRelativePath,
  glbRelativePath,
  fbxRelativePath,
}) {
  if (!['blender_model', 'assembly', 'acceptance'].includes(taskType)) return [];
  if (!exportedAssetId) return [];
  return [{
    kind: 'asset',
    title: title || (taskType === 'assembly' ? '组装模型' : taskType === 'acceptance' ? '验收导出' : '建模结果'),
    assetId: exportedAssetId,
    agentResult: {
      taskType,
      previewAssetId: previewAssetId || null,
      exportRelativePath: exportRelativePath || null,
      measuredLength: measuredLength ?? null,
      measuredWidth: measuredWidth ?? null,
      measuredHeight: measuredHeight ?? null,
      summary: summary || null,
      blendRelativePath: blendRelativePath || null,
      glbRelativePath: glbRelativePath || null,
      fbxRelativePath: fbxRelativePath || null,
    },
  }];
}
