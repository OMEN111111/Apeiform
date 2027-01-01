import assert from 'node:assert/strict';
import { access, readFile, readdir } from 'node:fs/promises';
import { resolve } from 'node:path';
import { newCanvasNode } from '../src/Apeiform.Desktop/Web/node-editor.mjs';
import { canRunProviderBinding } from '../src/Apeiform.Desktop/Web/providers-pane.mjs';

const root = resolve(import.meta.dirname, '..');
const read = (path) => readFile(resolve(root, path), 'utf8');
const exists = (path) => access(resolve(root, path));

async function sourceFiles(directory) {
  const files = [];
  for (const entry of await readdir(resolve(root, directory), { withFileTypes: true })) {
    if (entry.name === 'bin' || entry.name === 'obj') continue;
    const relative = `${directory}/${entry.name}`;
    if (entry.isDirectory()) files.push(...await sourceFiles(relative));
    else if (entry.isFile()) files.push(relative);
  }
  return files;
}

const productFiles = await sourceFiles('src');
const sourceEntries = await Promise.all(productFiles.map(async (path) => [path, await read(path)]));
for (const [path, source] of sourceEntries) {
  assert.doesNotMatch(source, /local-simulation|sim-standard|sim-fast|SimulationArtifacts|Apeiform\.Simulation\.WebM/i,
    `${path} still contains an executable local simulation identifier`);
  assert.doesNotMatch(source, /\bscenario\b/i, `${path} still contains a simulation scenario field`);
}

await assert.rejects(exists('src/Apeiform.Backend/SimulationArtifacts.cs'));
await assert.rejects(exists('src/Apeiform.Backend/Media/simulation.webm'));

const imageGenerator = newCanvasNode('image', (key) => key);
const modelGenerator = newCanvasNode('model', (key) => key);
const videoGenerator = newCanvasNode('video', (key) => key);
const multiViewGenerator = newCanvasNode('multiview-gen', (key) => key);
for (const node of [imageGenerator, modelGenerator, videoGenerator, multiViewGenerator]) {
  assert.equal(node.generator.channel, 'provider');
  assert.equal(node.generator.providerId, null);
  assert.equal('scenario' in node.generator, false);
}

const [
  indexHtml,
  nodeEditorSource,
  imageToolsSource,
  modelToolsSource,
  videoToolsSource,
  tasksPaneSource,
  canvasRenderSource,
  localeSource,
  schedulerSource,
  mcpCatalogSource,
  mcpExecutorSource,
  settingsSource,
] = await Promise.all([
  read('src/Apeiform.Desktop/Web/index.html'),
  read('src/Apeiform.Desktop/Web/node-editor.mjs'),
  read('src/Apeiform.Desktop/Web/image-tools.mjs'),
  read('src/Apeiform.Desktop/Web/model-tools.mjs'),
  read('src/Apeiform.Desktop/Web/video-tools.mjs'),
  read('src/Apeiform.Desktop/Web/tasks-pane.mjs'),
  read('src/Apeiform.Desktop/Web/canvas-render.mjs'),
  read('src/Apeiform.Desktop/Web/locale.mjs'),
  read('src/Apeiform.Backend/GenerationScheduler.cs'),
  read('src/Apeiform.Backend/Mcp/McpToolCatalog.cs'),
  read('src/Apeiform.Backend/Mcp/McpToolExecutor.cs'),
  read('src/Apeiform.Desktop/Web/settings-pane.mjs'),
]);

assert.doesNotMatch(indexHtml, /data-node-control="scenario"/);
assert.doesNotMatch(localeSource, /\bsimulation\s*:|\bscenario\w*\s*:/);
assert.doesNotMatch(settingsSource, /dry-run simulation/i);
assert.doesNotMatch(localeSource, /settingsCompDryRunLabel|settingsCompDryRunOk|干跑校验通过/);
assert.match(localeSource, /settingsCompExecFailed:/);
assert.match(localeSource, /chooseChannel:/);
assert.match(nodeEditorSource, /generator: \{ category: 'image', channel: 'provider', providerId: null, model: null, count: 1 \}/);
assert.doesNotMatch(imageToolsSource, /simulation|sim-standard|sim-fast/);
assert.doesNotMatch(modelToolsSource, /simulation|sim-standard|sim-fast/);
assert.doesNotMatch(videoToolsSource, /simulation|sim-standard|sim-fast/);
assert.match(tasksPaneSource, /legacyChannelRemoved/);
assert.match(tasksPaneSource, /!hasProvider \? 'legacyChannelRemoved'/);
assert.match(tasksPaneSource, /busy\(\) \|\| !hasProvider \|\| !runnable/);
assert.match(canvasRenderSource, /channelUnset/);
assert.match(nodeEditorSource, /channel: 'provider'/);
assert.match(await read('src/Apeiform.Desktop/Web/app.mjs'), /channelNeeded/);
assert.match(await read('src/Apeiform.Desktop/Web/app.mjs'), /providerId: null, model: null, count: taskSettings\.count \?\? 1/);
assert.match(await read('src/Apeiform.Desktop/Web/providers-pane.mjs'), /canRunProviderBinding/);

const validProfile = { id: 'provider-1', revision: 'revision-1', enabled: true };
assert.equal(canRunProviderBinding(null, [validProfile]), false);
assert.equal(canRunProviderBinding(undefined, [validProfile]), false);
assert.equal(canRunProviderBinding({ id: 'provider-1', revision: 'revision-1' }, []), false);
assert.equal(canRunProviderBinding({ id: 'provider-1', revision: 'revision-1' }, [validProfile]), true);
assert.equal(canRunProviderBinding({ id: 'provider-1', revision: 'revision-2' }, [validProfile]), false);
assert.equal(canRunProviderBinding({ id: 'provider-1', revision: 'revision-1' },
  [{ ...validProfile, enabled: false }]), false);

assert.match(schedulerSource, /legacy-channel-removed/);
assert.match(schedulerSource, /settings\.Channel != "provider"/);
assert.match(schedulerSource, /StartProvider\(store, active, notify\)/);
assert.doesNotMatch(schedulerSource, /SimulationArtifacts|sim-fast|Scenario/);
assert.match(mcpExecutorSource, /new GeneratorSettings\("image", "provider", null, 1\)/);
assert.doesNotMatch(mcpCatalogSource, /"scenario"/);
assert.equal((mcpCatalogSource.match(/"channel": \{ "type": "string", "enum": \["provider"\] \}/g) ?? []).length, 2);

assert.match(await read('src/Apeiform.Backend/ProviderRegistry.cs'), /json-api/);
assert.match(await read('src/Apeiform.Backend/GenerationScheduler.Providers.cs'), /AdvanceProvider/);
assert.match(await read('src/Apeiform.Backend/Blender/BlenderModelingService.cs'), /RunAcceptanceExportAsync/);
assert.match(await read('src/Apeiform.Backend/Blender/BlenderTemplateScripts.cs'), /arch_wall/);
assert.match(await read('src/Apeiform.Desktop/Web/image-tools.mjs'), /ctx\.imageSmoothingQuality = 'high'/);

const openCodeAdapterSource = await read('src/Apeiform.Backend/Agents/OpenCodeAdapter.cs');
const acpClientSource = await read('src/Apeiform.Backend/Agents/AcpClient.cs');
const agentSessionManagerSource = await read('src/Apeiform.Backend/Agents/AgentSessionManager.cs');
const agentCliDetectorSource = await read('src/Apeiform.Backend/Agents/AgentCliDetector.cs');
const serviceStateSource = await read('src/Apeiform.Backend/ServiceState.cs');
assert.match(openCodeAdapterSource, /OPENCODE_CONFIG_CONTENT/);
assert.match(openCodeAdapterSource, /BuildEnvironment\(modelId, options\?\.McpServer\)/);
assert.match(openCodeAdapterSource, /serverEnv\[key\] = "\{env:" \+ key \+ "\}"/);
assert.match(openCodeAdapterSource, /ModelId => string\.IsNullOrWhiteSpace\(modelId\)/);
assert.equal(openCodeAdapterSource.includes('^[\\w.\\-@:]+(?:/[\\w.\\-@:]+)*$'), true,
  'OpenCode model parser must accept nested provider/model paths such as magpie/group/*');
assert.match(openCodeAdapterSource, /Source: "opencode-models"/);
assert.match(acpClientSource, /start\.Environment\[key\] = value/);
assert.match(agentSessionManagerSource, /AgentProviderKind\.OpenCodeAcp/);
assert.match(agentSessionManagerSource, /DshHeadless or AgentProviderKind\.CodexAppServer or AgentProviderKind\.OpenCodeAcp/);
assert.match(agentSessionManagerSource, /AgentProviderKind\.OpenCodeAcp => "opencode-models"/);
assert.match(agentSessionManagerSource, /kind == AgentProviderKind\.OpenCodeAcp[\s\S]{0,320}models\.Any\(m => m\.Verified\) \? "ready" : "auth_unknown"/);
assert.match(agentSessionManagerSource, /CodexAppServer or AgentProviderKind\.OpenCodeAcp/);
assert.doesNotMatch(agentCliDetectorSource, /登录态无法通过零额度命令直接确认/);
assert.match(serviceStateSource, /ListModelsForUiAsync\(RequirePayload<AgentListModelsRequest>/);
assert.match(serviceStateSource, /request\.ProjectPath/);

const versioned = await Promise.all([
  read('Directory.Build.props'),
  read('README.md'),
  read('PROJECT.md'),
  read('CHANGELOG.md'),
  read('src/Apeiform.Mcp/Program.cs'),
  read('src/Apeiform.Desktop/MainWindow.Bridge.cs'),
  read('src/Apeiform.Desktop/Web/settings-pane.mjs'),
  read('src/Apeiform.Desktop/Web/app.mjs'),
  read('src/Apeiform.Desktop/Web/index.html'),
]);
assert.match(versioned[0], /<Version>0\.7\.[23]<\/Version>/);
assert.match(versioned[1], /`v0\.7\.[23]`/);
assert.match(versioned[2], /`v0\.7\.[23]`/);
assert.match(versioned[3], /^# 更新日志\s+## v0\.7\.[23]/m);
for (const source of versioned.slice(4)) {
  assert.match(source, /0\.7\.[23]/);
}
for (const legacyFile of ['src/Apeiform.Mcp/Program.cs', 'src/Apeiform.Desktop/MainWindow.Bridge.cs',
  'src/Apeiform.Desktop/Web/settings-pane.mjs', 'src/Apeiform.Desktop/Web/app.mjs']) {
  assert.doesNotMatch(await read(legacyFile), /0\.7\.1/);
}

const settingsHtml = await read('src/Apeiform.Desktop/Web/index.html');
const settingsPaneSource = await read('src/Apeiform.Desktop/Web/settings-pane.mjs');
const providersPaneSource = await read('src/Apeiform.Desktop/Web/providers-pane.mjs');
const settingsLocaleSource = await read('src/Apeiform.Desktop/Web/locale.mjs');
const changelogSource = await read('CHANGELOG.md');
const contractsAgents = await read('src/Apeiform.Contracts/Agents.cs');
const registrySource = await read('src/Apeiform.Storage/AgentChannelRegistryStore.cs');
const t3AdapterSource = await read('src/Apeiform.Backend/Agents/T3CodeAdapter.cs');
const blenderServiceSource = await read('src/Apeiform.Backend/Blender/BlenderModelingService.cs');
const bridgeSource = await read('src/Apeiform.Desktop/MainWindow.Bridge.cs');
const styleSource = await read('src/Apeiform.Desktop/Web/style.css');

assert.match(settingsHtml, /data-settings-tab="mcp"[^>]*data-i18n="settingsTabMcp"/);
assert.match(settingsHtml, /data-settings-pane="mcp"[\s\S]*?id="settings-mcp-section"[\s\S]*?id="settings-blender-section"/);
assert.match(settingsHtml, /id="wizard-save-only-btn"[^>]*data-i18n="wizardSaveOnlyBtn"/);
assert.match(settingsHtml, /id="settings-data-copy"[\s\S]*?id="settings-data-open"[\s\S]*?id="settings-project-copy"[\s\S]*?id="settings-project-open"/);
assert.match(settingsPaneSource, /function setResult\(/);
assert.match(settingsPaneSource, /element\('details', 'settings-action-log'\)/);
assert.doesNotMatch(settingsPaneSource, /\.open\s*=\s*true/);
assert.match(settingsPaneSource, /function runComponentAction\(/);
assert.match(settingsPaneSource, /dryRun: false/);
assert.doesNotMatch(settingsPaneSource, /openComponentModal|executeComponentPlan|compDryRunCheck|scrollIntoView/);
assert.doesNotMatch(settingsPaneSource, /window\.open/);
assert.match(settingsPaneSource, /wizardStepBlockReason/);
assert.match(settingsPaneSource, /wizardSaveOnlyBtn/);
assert.match(settingsPaneSource, /ManualModelId|manualModelId/);
assert.doesNotMatch(settingsPaneSource, /warnings\[0\]/);
assert.match(settingsPaneSource, /for \(const warning of ch\.warnings\)/);
assert.match(settingsPaneSource, /m\.source !== 'manual-model'/);
assert.match(settingsPaneSource, /savingBlender/);
assert.match(settingsPaneSource, /function blenderReadiness/);
assert.match(settingsPaneSource, /showBlenderResult\('warning', readiness\.reasons\.join\('、'\)\)/);
assert.match(settingsPaneSource, /try \{\s*const picked = await request\('desktop\.pickBlender'\)/);
assert.match(settingsPaneSource, /if \(activeTab === 'about'\) \{\s*setResult\(aboutFeedbackEl, ok, detail, log\);\s*return;/);
assert.match(settingsPaneSource, /activeTab !== 'agents' \|\| channelId === 'blender-mcp'/);
assert.match(settingsPaneSource, /wizardChannelId !== 'opencode' && ch\.authState === 'unknown' && ch\.status !== 'ready'/);
assert.match(settingsPaneSource, /case 'codex-app-server': return text\('settingsChSourceCodex'\)/);
assert.match(settingsPaneSource, /case 'dsh-dump-config': return text\('settingsChSourceDsh'\)/);
assert.match(settingsPaneSource, /case 'opencode-models': return text\('settingsChSourceOpenCode'\)/);
assert.doesNotMatch(settingsLocaleSource, /12 模型|12-model/);
assert.doesNotMatch(settingsLocaleSource, /app-server|headless CLI|OPENCODE_CONFIG_CONTENT|--patch overlay|provider\/model/);
assert.doesNotMatch(agentSessionManagerSource, /OPENCODE_CONFIG_CONTENT|\{env:/);
assert.match(settingsLocaleSource, /settingsNotReady:/);
assert.match(settingsLocaleSource, /providerUnreachable:/);
assert.match(styleSource, /\.settings-action-result\[data-tone="warning"\]/);
const agentPaneForWarnings = await read('src/Apeiform.Desktop/Web/agent-pane.mjs');
assert.doesNotMatch(agentPaneForWarnings, /warnings\[0\]/);
assert.match(agentPaneForWarnings, /active\.warnings\.join/);
assert.match(providersPaneSource, /function armDelete\(/);
assert.match(providersPaneSource, /8000/);
assert.match(providersPaneSource, /providerSavedCheckModels/);
assert.doesNotMatch(providersPaneSource, /scrollIntoView/);
assert.match(providersPaneSource, /provider-delete-cancel/);
assert.match(providersPaneSource, /result\.reachable === false/);
assert.match(styleSource, /\.settings-path-line button \{[\s\S]*?white-space: nowrap;/);
assert.match(styleSource, /\.wizard-info-box \.field \{[\s\S]*?flex-direction: column;/);
const privateAccountToken = String.fromCharCode(83, 97, 109, 101, 100, 105, 72);
const privateCountLabel = '21 ' + String.fromCharCode(0x8d26, 0x53f7);
const privateCountLabelEn = '21 ' + String.fromCharCode(97, 99, 99, 111, 117, 110, 116, 115);
for (const token of [privateAccountToken, privateCountLabel, privateCountLabelEn]) {
  assert.equal((changelogSource + settingsLocaleSource).includes(token), false);
  assert.equal(sourceEntries.some(([, source]) => source.includes(token)), false,
    `product source still contains personal identifier token ${token}`);
}
assert.doesNotMatch(settingsLocaleSource, /用户确认目录|待首次验证|已知模型目录|干跑校验通过/);
assert.match(contractsAgents, /string\? ManualModelId = null/);
assert.match(registrySource, /manual_model_id TEXT/);
assert.match(registrySource, /SchemaVersion = 6/);
assert.match(t3AdapterSource, /已识别，首次使用时验证/);
assert.doesNotMatch(t3AdapterSource, /用户确认目录|待首次验证|已知模型目录/);
assert.match(t3AdapterSource, /ListModelsAsync\(string\? projectRoot/);
assert.match(t3AdapterSource, /!liveVerified && !tripleConfirmed && !isManualModel/);
assert.match(t3AdapterSource, /FindLiveProvider/);
assert.match(t3AdapterSource, /snap\.LiveProviderIds\.Count == 1/);
assert.match(t3AdapterSource, /provider::model/);
assert.doesNotMatch(t3AdapterSource, /手动模型请填写 provider\/model/);
assert.match(agentSessionManagerSource, /ListModelsAsync\(string providerId, string\? projectPath = null/);
assert.match(contractsAgents, /AgentListModelsRequest\(string ProviderId, string\? ProjectPath = null\)/);
assert.match(blenderServiceSource, /LaunchInteractiveAsync/);
assert.match(bridgeSource, /"blender\.launch"/);
assert.match(bridgeSource, /"desktop\.openDataFolder"/);
assert.match(bridgeSource, /"desktop\.openProjectFolder"/);
assert.match(bridgeSource, /saveReq with \{ ProjectPath = saveReq\.ProjectPath \?\? activeManifest \}/);

console.log('verify-v072.mjs: simulation removal, OpenCode MCP injection, legacy fallback, MCP, and version assertions passed.');
