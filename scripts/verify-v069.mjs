import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import {
  buildAgentPrompt,
  channelNodeAvailability,
  nextModelingItemCode,
  outputKindsForTask,
  parseModelingInstructions,
  resultNodePlan,
} from '../src/Apeiform.Desktop/Web/agent-node.mjs';

const root = resolve(import.meta.dirname, '..');
const indexHtml = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/index.html'), 'utf8');
const appSource = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/app.mjs'), 'utf8');
const settingsSource = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/settings-pane.mjs'), 'utf8');
const providersSource = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/providers-pane.mjs'), 'utf8');
const localeSource = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/locale.mjs'), 'utf8');
const styleSource = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/style.css'), 'utf8');
const nodeEditorSource = await readFile(resolve(root, 'src/Apeiform.Desktop/Web/node-editor.mjs'), 'utf8');
const mcpExecutorSource = await readFile(resolve(root, 'src/Apeiform.Backend/Mcp/McpToolExecutor.cs'), 'utf8');

const modeling = parseModelingInstructions('拱门墙段 2.4×0.4×3.5m，带檐口', 'A01');
assert.equal(modeling.templateType, 'arch_wall');
assert.deepEqual([modeling.length, modeling.width, modeling.height], [2.4, 0.4, 3.5]);
assert.match(nextModelingItemCode(7, 123456789), /^[ABM]\d{2,4}$/);

const modelingPrompt = buildAgentPrompt({
  taskType: 'blender_model',
  instructions: '拱门墙段 2.4×0.4×3.5m',
  agentNodeId: 'agent-1',
  manifestId: 'manifest-1',
  itemId: 'item-1',
  modeling,
  sources: [{ id: 'image-1', kind: 'asset', title: '模块图', assetId: 'asset-1' }],
});
assert.match(modelingPrompt, /apeiform_blender_model_item/);
assert.match(modelingPrompt, /agentNodeId/);
assert.match(modelingPrompt, /arch_wall/);

const assemblyPrompt = buildAgentPrompt({ taskType: 'assembly', instructions: '按参考图组装', agentNodeId: 'agent-2' });
assert.match(assemblyPrompt, /模块组装/);
assert.match(assemblyPrompt, /apeiform_blender_assemble_models/);
const materialPrompt = buildAgentPrompt({ taskType: 'material', instructions: '制作石材 PBR', agentNodeId: 'agent-3' });
assert.match(materialPrompt, /材质制作/);
assert.match(materialPrompt, /apeiform_blender_apply_materials/);
const freePrompt = buildAgentPrompt({ taskType: 'free', instructions: '整理说明', agentNodeId: 'agent-4' });
assert.match(freePrompt, /自由任务/);

assert.deepEqual(outputKindsForTask('blender_model'), ['model']);
assert.deepEqual(outputKindsForTask('assembly'), ['model']);
assert.deepEqual(outputKindsForTask('material'), ['image', 'model']);
assert.deepEqual(outputKindsForTask('free'), ['text', 'image', 'model', 'video']);

const plan = resultNodePlan({
  taskType: 'blender_model',
  title: '建筑模块',
  exportedAssetId: 'asset-model',
  previewAssetId: 'asset-preview',
  exportRelativePath: 'modeling/modules/A01/A01.glb',
  measuredLength: 2.4,
  measuredWidth: 0.4,
  measuredHeight: 3.5,
  summary: '建模完成',
});
assert.equal(plan.length, 1);
assert.equal(plan[0].kind, 'asset');
assert.equal(plan[0].agentResult.previewAssetId, 'asset-preview');
assert.equal(plan[0].agentResult.measuredHeight, 3.5);

assert.equal(channelNodeAvailability({
  added: true, enabled: true, implemented: true, installed: true, authState: 'LoggedIn',
  supportsMcpInjection: true, status: 'ready', models: [],
}).available, true);
const t3Unavailable = channelNodeAvailability({
  added: true, enabled: true, implemented: true, installed: true, authState: 'LoggedIn',
  supportsMcpInjection: false, status: 'ready', models: [],
});
assert.equal(t3Unavailable.available, false);
assert.match(t3Unavailable.reason, /不支持/);

const picker = indexHtml.match(/<div id="node-picker"[\s\S]*?<section id="registered-workflows"/)?.[0] ?? '';
const menuItems = [...picker.matchAll(/data-add-kind="([^"]+)" data-i18n="([^"]+)"/g)].map((match) => match[1]);
assert.deepEqual(menuItems, [
  'text', 'image-asset', 'image', 'multiview', 'multiview-gen', 'model',
  'model-asset', 'video-asset', 'video', 'agent', 'group',
]);
assert.doesNotMatch(picker, /manifest|stage|gate|workflow-template/);

assert.doesNotMatch(indexHtml, /<dialog id="(?:providers|component-confirm)-/);
assert.doesNotMatch(settingsSource, /openProvidersDialog/);
assert.doesNotMatch(providersSource, /openDialog\('providers/);
assert.match(indexHtml, /id="settings-providers-inline"/);
assert.match(indexHtml, /id="settings-providers-inline"[^>]*open/);
assert.match(indexHtml, /id="settings-component-confirm-host"/);
const settingsPanes = [...indexHtml.matchAll(/data-settings-pane="([^"]+)"[\s\S]*?(?=<section class="settings-pane"|<\/div>\s*<\/div>\s*<\/dialog>)/g)];
assert.equal(settingsPanes.length, 5);
for (const match of settingsPanes) {
  assert.match(match[0], /<details\b/, `settings pane ${match[1]} should expose expandable groups`);
}
assert.match(providersSource, /profile\.enabled !== false && profile\.id === binding\.id/);
assert.match(providersSource, /profile\.category === category && profile\.enabled !== false/);
assert.match(providersSource, /profile\.enabled !== false && profile\.kind === 'comfyui'/);
assert.match(providersSource, /get\('list-feedback'\)/);
assert.match(providersSource, /secondary settings-sm-btn/);
assert.match(localeSource, /'generator-multiview': '多视图生成器'/);
assert.match(localeSource, /'generator-multiview': 'Multi-view generator'/);
assert.match(styleSource, /\.agent-node-progress\[hidden\]\s*\{\s*display:\s*none;/);
assert.match(styleSource, /progress::-webkit-progress-bar/);
assert.doesNotMatch(styleSource, /\.settings-ch-remove-btn\s*\{[^}]*margin-left:\s*auto/s);
assert.match(nodeEditorSource, /agentProgressWrap\.hidden = task\.status === 'idle' && !progressText/);
assert.match(mcpExecutorSource, /onProjectEvent\?\.Invoke\("canvas\.saved", grant\.ManifestPath, canvasId\)/);
assert.match(appSource, /runNodeTask/);
assert.match(appSource, /ensureInternalModelingData/);
assert.match(appSource, /resultNodePlan/);

console.log('verify-v069.mjs: all synthetic UI and Agent-node assertions passed.');
