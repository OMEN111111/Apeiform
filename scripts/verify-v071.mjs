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
assert.match(localeSource, /settingsCompDryRunLabel: '干跑演练模式/);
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
assert.match(versioned[0], /<Version>0\.7\.1<\/Version>/);
assert.match(versioned[1], /`v0\.7\.1`/);
assert.match(versioned[2], /`v0\.7\.1`/);
assert.match(versioned[3], /^# 更新日志\s+## v0\.7\.1/m);
for (const source of versioned.slice(4)) {
  assert.match(source, /0\.7\.1/);
}
for (const legacyFile of ['src/Apeiform.Mcp/Program.cs', 'src/Apeiform.Desktop/MainWindow.Bridge.cs',
  'src/Apeiform.Desktop/Web/settings-pane.mjs', 'src/Apeiform.Desktop/Web/app.mjs']) {
  assert.doesNotMatch(await read(legacyFile), /0\.7\.0/);
}

console.log('verify-v071.mjs: simulation removal, real-feature retention, legacy fallback, MCP, and version assertions passed.');
