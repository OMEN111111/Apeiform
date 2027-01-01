import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import {
  AGENT_TASK_TYPES,
  buildAgentPrompt,
  parseBatchModelingInstructions,
  resultNodePlan,
} from '../src/Apeiform.Desktop/Web/agent-node.mjs';
import { inferToolRisk } from '../src/Apeiform.Desktop/Web/agent-pane.mjs';

const root = resolve(import.meta.dirname, '..');
const read = (path) => readFile(resolve(root, path), 'utf8');
const [
  indexHtml,
  appSource,
  nodeEditorSource,
  localeSource,
  styleSource,
  agentPaneSource,
  schedulerSource,
  schedulerAgentToolsSource,
  catalogSource,
  executorSource,
  blenderServiceSource,
  blenderScriptsSource,
  graphValidationSource,
  demoScriptSource,
] = await Promise.all([
  read('src/Apeiform.Desktop/Web/index.html'),
  read('src/Apeiform.Desktop/Web/app.mjs'),
  read('src/Apeiform.Desktop/Web/node-editor.mjs'),
  read('src/Apeiform.Desktop/Web/locale.mjs'),
  read('src/Apeiform.Desktop/Web/style.css'),
  read('src/Apeiform.Desktop/Web/agent-pane.mjs'),
  read('src/Apeiform.Backend/GenerationScheduler.cs'),
  read('src/Apeiform.Backend/GenerationScheduler.AgentTools.cs'),
  read('src/Apeiform.Backend/Mcp/McpToolCatalog.cs'),
  read('src/Apeiform.Backend/Mcp/McpToolExecutor.cs'),
  read('src/Apeiform.Backend/Blender/BlenderModelingService.cs'),
  read('src/Apeiform.Backend/Blender/BlenderTemplateScripts.cs'),
  read('src/Apeiform.Storage/ProjectCanvasGraph.cs'),
  read('scripts/demo-v070.ps1'),
]);

assert.ok(AGENT_TASK_TYPES.includes('blender_model_batch'));
assert.ok(AGENT_TASK_TYPES.includes('acceptance'));

const batchText = [
  'A01 | 基座墙段 | wall_segment | 2.4x0.4x1.2m | 浅灰石材基座',
  'A02 | 拱门墙段 | arch_wall | 2.4x0.4x3.5m | 拱门与檐口',
  'A03 | 入口台阶 | steps | 2.4x1.2x0.45m | 三级台阶',
].join('\n');
const parsed = parseBatchModelingInstructions(batchText);
assert.equal(parsed.errors.length, 0);
assert.equal(parsed.items.length, 3);
assert.deepEqual(parsed.items.map((item) => item.code), ['A01', 'A02', 'A03']);
assert.deepEqual(parsed.items.map((item) => item.templateType), ['wall_segment', 'arch_wall', 'steps']);
assert.deepEqual(parsed.items.map((item) => item.length), [2.4, 2.4, 2.4]);
assert.equal(parsed.items[1].height, 3.5);
assert.match(parseBatchModelingInstructions('A01 | 只有文字').errors[0], /长x宽x高/);

const batchPrompt = buildAgentPrompt({
  taskType: 'blender_model_batch',
  instructions: batchText,
  agentNodeId: 'agent-1',
  manifestId: 'manifest-1',
  batchItems: parsed.items.map((item, index) => ({ ...item, itemId: `item-${index + 1}` })),
});
assert.match(batchPrompt, /apeiform_blender_model_items/);
assert.match(batchPrompt, /retryFailed=true/);
assert.match(batchPrompt, /逐模块排队执行/);
assert.match(batchPrompt, /itemId=item-2/);

const assemblyPrompt = buildAgentPrompt({ taskType: 'assembly', instructions: '组装', agentNodeId: 'agent-2' });
assert.match(assemblyPrompt, /gridUnitMeters（例如 0\.1m 或 0\.25m）/);
assert.match(assemblyPrompt, /snapToGrid=true/);
assert.match(assemblyPrompt, /alignToGround=true/);

const materialPrompt = buildAgentPrompt({
  taskType: 'material',
  instructions: '石材',
  agentNodeId: 'agent-3',
  sources: [
    { id: 'm1', kind: 'asset', assetId: 'a1', assetKind: 'model', title: 'A01' },
    { id: 'm2', kind: 'asset', assetId: 'a2', assetKind: 'model', title: 'A02' },
  ],
});
assert.match(materialPrompt, /复用同一组贴图/);
assert.match(materialPrompt, /BaseColor\/Normal\/Roughness/);
const textureMaterialPrompt = buildAgentPrompt({
  taskType: 'material',
  instructions: '复用贴图',
  agentNodeId: 'agent-3b',
  sources: [
    { id: 'm1', kind: 'asset', assetId: 'a1', assetKind: 'model', title: 'A01' },
    { id: 't1', kind: 'asset', assetId: 'bc', assetKind: 'image', title: 'BaseColor 贴图' },
    { id: 't2', kind: 'asset', assetId: 'nm', assetKind: 'image', title: 'Normal 贴图' },
    { id: 't3', kind: 'asset', assetId: 'rg', assetKind: 'image', title: 'Roughness 贴图' },
  ],
});
assert.match(textureMaterialPrompt, /textureAssets=\[\{"kind":"baseColor","assetId":"bc"\}/);
assert.match(textureMaterialPrompt, /不要重新生成贴图/);

const acceptancePrompt = buildAgentPrompt({ taskType: 'acceptance', instructions: '验收', agentNodeId: 'agent-4' });
assert.match(acceptancePrompt, /apeiform_blender_acceptance_export/);
assert.match(acceptancePrompt, /GLB 与 FBX/);
assert.match(acceptancePrompt, /回写到新建模型节点/);

const acceptancePlan = resultNodePlan({
  taskType: 'acceptance',
  title: '验收',
  exportedAssetId: 'asset-1',
  previewAssetId: 'preview-1',
  exportRelativePath: 'modeling/acceptance/run/model.glb',
  glbRelativePath: 'modeling/acceptance/run/model.glb',
  fbxRelativePath: 'modeling/acceptance/run/model.fbx',
  blendRelativePath: 'modeling/acceptance/run/model.blend',
});
assert.equal(acceptancePlan.length, 1);
assert.equal(acceptancePlan[0].agentResult.taskType, 'acceptance');
assert.equal(acceptancePlan[0].agentResult.fbxRelativePath, 'modeling/acceptance/run/model.fbx');

assert.match(indexHtml, /data-node-control="agent-task-type"[\s\S]*value="blender_model_batch"/);
assert.match(indexHtml, /value="acceptance"/);
assert.match(indexHtml, /data-node-control="agent-batch-list"/);
assert.match(indexHtml, /data-node-control="agent-batch-items"[^>]*role="list"/);
assert.match(localeSource, /agentTask_blender_model_batch: '批量 Blender 建模'/);
assert.match(localeSource, /agentTask_acceptance: '验收导出'/);
assert.match(localeSource, /agentBatchHint:/);
assert.match(nodeEditorSource, /agentBatchItems\.replaceChildren/);
assert.match(nodeEditorSource, /agentResultPath\.textContent = exportLines\.join/);
assert.match(appSource, /ensureInternalModelingBatchData/);
assert.match(appSource, /syncBatchAgentItems/);
assert.match(appSource, /blender_model_batch/);
assert.match(await read('src/Apeiform.Desktop/Web/canvas-editor.mjs'), /dynamic\?\.kind !== 'task-output'/);

assert.match(schedulerSource, /fanOutSingleOutputRequests/);
assert.doesNotMatch(schedulerSource, /模块 \{requestIndex \+ 1\}/);
assert.match(schedulerSource, /OutputIndex = requestIndex/);
assert.match(schedulerSource, /BuildFanOutInputs/);
assert.match(schedulerSource, /本次只生成第 \{index \+ 1\} 项/);
assert.match(schedulerSource, /禁止四宫格、拼图、分镜/);
assert.match(schedulerAgentToolsSource, /ProviderRegistry\.IsWorkflow\(item\.Kind\) && item\.Kind == "comfyui" \? 0/);

assert.match(catalogSource, /"apeiform_blender_model_items"/);
assert.match(catalogSource, /"apeiform_blender_acceptance_export"/);
assert.match(catalogSource, /"gridUnitMeters"/);
assert.match(executorSource, /HandleBlenderModelItemsAsync/);
assert.match(executorSource, /HandleBlenderAcceptanceExportAsync/);
assert.match(executorSource, /rawArgs/);
assert.match(executorSource, /emitEvents: false/);
assert.match(executorSource, /blender_batch_all_failed/);
assert.match(executorSource, /覆盖已有产物：使用 \{textureAssets!\.Length\} 张已有贴图绑定源模型/);
assert.match(executorSource, /RequireManifestOwnedByCanvas\(manifestId, canvas\.CanvasId\)/);
assert.match(executorSource, /FindFreeNodePosition/);
assert.match(executorSource, /string prefix = \$"modeling\/acceptance\/\{runId:N\}"/);
assert.match(executorSource, /\$"\{prefix\}\/model\.fbx"/);
assert.match(executorSource, /\$"\{prefix\}\/preview\.png"/);
assert.match(blenderServiceSource, /RunAcceptanceExportAsync/);
assert.match(blenderServiceSource, /blender_invalid_snap_grid/);
assert.match(blenderScriptsSource, /def snap_axis\(value, grid\)/);
assert.match(blenderScriptsSource, /Apeiform_BaseColor/);
assert.match(blenderScriptsSource, /bpy\.ops\.file\.pack_all\(\)/);
assert.match(blenderScriptsSource, /AcceptanceExportScript/);
assert.match(blenderScriptsSource, /Apeiform_Acceptance/);
assert.match(graphValidationSource, /AgentTaskCatalog\.IsValidBatchStatus/);

assert.match(styleSource, /\.agent-batch-row\s*\{/);
assert.match(styleSource, /\.agent-result-path\s*\{[^}]*white-space:\s*pre-wrap/s);
assert.match(styleSource, /\.agent-node-actions\s*\{[^}]*position:\s*sticky/s);
assert.doesNotMatch(styleSource, /\.provider-actions\s*\{[^}]*margin-bottom:\s*-/s);
assert.doesNotMatch(styleSource, /\.provider-actions\s*\{[^}]*bottom:\s*-/s);

const styleWithoutTokens = styleSource.replace(/:root\s*\{[\s\S]*?\}/g, '');
assert.equal(styleWithoutTokens.match(/#[0-9a-fA-F]{3,8}\b/g)?.length ?? 0, 0, 'hard-coded hex color outside :root');
assert.equal(styleWithoutTokens.match(/rgba?\([^)]*\)/g)?.length ?? 0, 0, 'hard-coded rgb color outside :root');
for (const source of [appSource, nodeEditorSource, agentPaneSource]) {
  assert.doesNotMatch(source, /\.innerHTML\s*=|\.outerHTML\s*=|insertAdjacentHTML\s*\(/, 'unsafe HTML injection');
}

assert.equal(inferToolRisk('apeiform_blender_apply_materials', '生成 PBR 贴图并绑定到源模型'), 'L2');
assert.equal(inferToolRisk('apeiform_blender_apply_materials', '覆盖已有产物：使用 3 张已有贴图绑定源模型'), 'L2');
assert.equal(inferToolRisk('apeiform_blender_assemble_models', 'Blender 模块组装覆盖已有模型'), 'L2');
assert.equal(inferToolRisk('apeiform_blender_model_items', '回写已确认条目'), 'L2');
assert.equal(inferToolRisk('apeiform_blender_acceptance_export', 'Blender 验收导出覆盖已有产物'), 'L2');
assert.equal(inferToolRisk('apeiform_blender_execute_python', '任意 Python'), 'L3');
assert.match(appSource, /reserveFreeNodePosition/);
assert.match(nodeEditorSource, /hasModelViewport/);
assert.match(appSource, /if \(out\.label && String\(out\.label\) !== String\(out\.targetSlot\)\) continue;/);
assert.match(demoScriptSource, /Sort-Object \{ \[DateTimeOffset\]\$_\.createdAt \}/);

console.log('verify-v070.mjs: pipeline, batch modeling, snap, export, UI, and quality assertions passed.');
