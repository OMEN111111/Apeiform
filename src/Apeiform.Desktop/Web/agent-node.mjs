export const AGENT_TASK_TYPES = ['blender_model', 'assembly', 'material', 'free'];
export const AGENT_STATUSES = ['idle', 'running', 'succeeded', 'failed', 'cancelled'];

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
  return {
    ...merged,
    taskType: AGENT_TASK_TYPES.includes(merged.taskType) ? merged.taskType : 'free',
    status: AGENT_STATUSES.includes(merged.status) ? merged.status : 'idle',
    progress: Math.min(100, Math.max(0, Number.isFinite(Number(merged.progress)) ? Math.round(Number(merged.progress)) : 0)),
    instructions: typeof merged.instructions === 'string' ? merged.instructions : '',
    channelId: typeof merged.channelId === 'string' ? merged.channelId : '',
    modelId: typeof merged.modelId === 'string' ? merged.modelId : '',
    runCount: Math.max(0, Number.isFinite(Number(merged.runCount)) ? Math.round(Number(merged.runCount)) : 0),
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

export function channelNodeAvailability(channel) {
  if (!channel) return { available: false, reason: '未选择本地 Agent 渠道' };
  if (!channel.added) return { available: false, reason: '渠道尚未添加到设置' };
  if (!channel.enabled) return { available: false, reason: '渠道已在设置中停用' };
  if (!channel.implemented) return { available: false, reason: '此渠道的接入尚未完成' };
  if (!channel.installed) return { available: false, reason: '本机尚未安装该渠道' };
  if (channel.authState === 'LoggedOut') return { available: false, reason: '渠道尚未登录' };
  if (channel.authState === 'Unknown') return { available: false, reason: '尚未核验渠道登录状态' };
  if (!channel.supportsMcpInjection) return { available: false, reason: '此渠道暂不支持把任务结果写回画布' };
  if (!['ready', 'catalog_confirmed'].includes(channel.status)) {
    return { available: false, reason: channel.warnings?.[0] || '渠道当前不可运行' };
  }
  return { available: true, reason: '' };
}

export function outputKindsForTask(taskType) {
  if (taskType === 'blender_model' || taskType === 'assembly') return ['model'];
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
  if (taskType === 'assembly') {
    const models = sources.filter((source) => source.assetId && (source.assetKind === 'model' || source.kind === 'task-output'));
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行模块组装。',
      `Agent 节点 ID：${agentNodeId}${agentRunId ? `；本次运行 ID：${agentRunId}` : ''}`,
      `要求：${cleanInstructions}`,
      '源模型资产：',
      ...models.map((source) => `- ${source.title || source.id}，assetId=${source.assetId}`),
      '必须调用 apeiform_blender_assemble_models，并为每个源模型填写 position、rotationDeg、scale（按参考图/说明决定）；传入 agentNodeId、agentRunId、referenceNote、exportFormat="glb"、resultTitle。不要修改或删除源节点。工具会在隔离 Blender 中真实拼装、导出、入库并新建模型节点。',
    ].join('\n');
  }
  if (taskType === 'material') {
    const models = sources.filter((source) => source.assetId && source.assetKind === 'model');
    const references = sources.filter((source) => source.assetId && source.assetKind === 'image');
    return [
      '请作为 Apeiform 画布里的 Agent 节点执行材质制作。',
      `Agent 节点 ID：${agentNodeId}${agentRunId ? `；本次运行 ID：${agentRunId}` : ''}`,
      `要求：${cleanInstructions}`,
      '源模型与参考资产：',
      ...models.map((source) => `- ${source.title || source.id}，assetId=${source.assetId}`),
      ...references.map((source) => `- 参考图 ${source.title || source.id}，assetId=${source.assetId}`),
      '必须调用 apeiform_blender_apply_materials，传入 sourceModelAssetId、prompt、referenceAssetIds、textureKinds（至少 ["baseColor"]，按渠道能力可加 normal/roughness）、agentNodeId、agentRunId、exportFormat="glb"、resultTitle。不要伪造贴图或模型；未配置图片渠道或生成失败时如实报告。工具会复用现有图片生成渠道、真实绑定贴图、入库并新建图片节点组与模型节点。',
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
}) {
  if (taskType !== 'blender_model' && taskType !== 'assembly') return [];
  if (!exportedAssetId) return [];
  return [{
    kind: 'asset',
    title: title || (taskType === 'assembly' ? '组装模型' : '建模结果'),
    assetId: exportedAssetId,
    agentResult: {
      taskType,
      previewAssetId: previewAssetId || null,
      exportRelativePath: exportRelativePath || null,
      measuredLength: measuredLength ?? null,
      measuredWidth: measuredWidth ?? null,
      measuredHeight: measuredHeight ?? null,
      summary: summary || null,
    },
  }];
}
