import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { copyFile, mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const root = resolve(import.meta.dirname, '..');
const read = (path) => readFile(resolve(root, path), 'utf8');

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

const [
  programCs,
  legacyMigratorCs,
  providerRegistryCs,
  setupInstallCs,
  agentsCs,
  registryStoreCs,
  sessionManagerCs,
  t3AdapterCs,
  codexAdapterCs,
  openCodeAdapterCs,
  dshAdapterCs,
  serviceStateCs,
  bridgeCs,
  indexHtml,
  styleCss,
  nodeEditorMjs,
  settingsPaneMjs,
  providersPaneMjs,
  agentPaneMjs,
  agentNodeMjs,
  appMjs,
  localeMjs,
  buildProps,
  mcpProgramCs,
  readme,
  project,
  changelog,
] = await Promise.all([
  read('src/Apeiform.Desktop/Program.cs'),
  read('src/Apeiform.Backend/LegacyDataMigrator.cs'),
  read('src/Apeiform.Backend/ProviderRegistry.cs'),
  read('packaging/SetupInstall.cs'),
  read('src/Apeiform.Contracts/Agents.cs'),
  read('src/Apeiform.Storage/AgentChannelRegistryStore.cs'),
  read('src/Apeiform.Backend/Agents/AgentSessionManager.cs'),
  read('src/Apeiform.Backend/Agents/T3CodeAdapter.cs'),
  read('src/Apeiform.Backend/Agents/CodexAdapter.cs'),
  read('src/Apeiform.Backend/Agents/OpenCodeAdapter.cs'),
  read('src/Apeiform.Backend/Agents/DshAdapter.cs'),
  read('src/Apeiform.Backend/ServiceState.cs'),
  read('src/Apeiform.Desktop/MainWindow.Bridge.cs'),
  read('src/Apeiform.Desktop/Web/index.html'),
  read('src/Apeiform.Desktop/Web/style.css'),
  read('src/Apeiform.Desktop/Web/node-editor.mjs'),
  read('src/Apeiform.Desktop/Web/settings-pane.mjs'),
  read('src/Apeiform.Desktop/Web/providers-pane.mjs'),
  read('src/Apeiform.Desktop/Web/agent-pane.mjs'),
  read('src/Apeiform.Desktop/Web/agent-node.mjs'),
  read('src/Apeiform.Desktop/Web/app.mjs'),
  read('src/Apeiform.Desktop/Web/locale.mjs'),
  read('Directory.Build.props'),
  read('src/Apeiform.Mcp/Program.cs'),
  read('README.md'),
  read('PROJECT.md'),
  read('CHANGELOG.md'),
]);

// 1. Node parameters visible by default + floating details button outside node header
assert.doesNotMatch(nodeEditorMjs, /markDetail\(prompt\)/, 'Text node prompt must NOT be hidden inside details');
assert.doesNotMatch(nodeEditorMjs, /markDetail\(card\.querySelector\('\[data-node-control="asset-fields"\]'\)\)/, 'Asset picker must NOT be hidden inside details');
assert.doesNotMatch(nodeEditorMjs, /markDetail\(card\.querySelector\('\[data-node-control="generator-fields"\]'\)\)/, 'Generator parameters must NOT be hidden inside details');
assert.doesNotMatch(nodeEditorMjs, /markDetail\(agentTaskType/, 'Agent task type must NOT be hidden inside details');
assert.doesNotMatch(nodeEditorMjs, /markDetail\(agentChannel/, 'Agent channel must NOT be hidden inside details');
assert.doesNotMatch(nodeEditorMjs, /markDetail\(agentModel/, 'Agent model must NOT be hidden inside details');
assert.doesNotMatch(nodeEditorMjs, /markDetail\(agentInstructions/, 'Agent instructions must NOT be hidden inside details');
assert.match(nodeEditorMjs, /markDetail\(detailFull\)/);
assert.match(indexHtml, /<button class="node-history-fab"[\s\S]*?<button type="button" class="node-details-btn"[\s\S]*?<header class="canvas-node-header">/);
assert.doesNotMatch(indexHtml, /<header class="canvas-node-header">[\s\S]*?data-node-control="details-btn"[\s\S]*?<\/header>/, 'details-btn must be outside canvas-node-header');
assert.match(styleCss, /\.node-details-btn \{[\s\S]*?position: absolute;[\s\S]*?top: -15px;[\s\S]*?right: -12px;/);
assert.match(styleCss, /\.canvas-node-card\[data-selected="true"\] > \.node-details-btn:not\(\[hidden\]\)/);
assert.match(styleCss, /\.canvas-node-card:has\(> \.node-details-btn:not\(\[hidden\]\)\) > \.node-history-fab/);
assert.match(nodeEditorMjs, /rank\.hidden = false;/, 'Rank badge must be visible by default even when unselected');
assert.match(nodeEditorMjs, /if \(resizeHandle\) resizeHandle\.hidden = initialNode\.kind === 'group';/, 'Group header pill must not render cramped resize handle');
assert.match(nodeEditorMjs, /rect\.height = 42;/, 'Expanded group header pill height must be 42px to prevent clipping');
assert.match(styleCss, /\.canvas-node-header \[data-node-control="rank"\]\[data-selected-rank="false"\]/);

// 2. API channel & full dual-directory migration, ACL hardening, SQLite VACUUM INTO, and portable-over-setup guard
assert.match(programCs, /LegacyDataMigrator\.TryMigrateMissingData\(launch\.DataDirectory, launch\.FallbackLegacyDataDirectory\)/);
assert.match(programCs, /HasUnmigratedLegacyData/);
assert.match(programCs, /if \(!launch\.ExplicitDataDirectory\)/);
assert.match(programCs, /MessageBoxButtons\.YesNo/, 'Unmigrated legacy data must block silent entry into empty directory');
assert.match(legacyMigratorCs, /ProviderRegistry\.TryMigrateLegacyProviders/);
assert.match(legacyMigratorCs, /AgentChannelRegistryStore\.TryBackupDatabase/);
assert.doesNotMatch(legacyMigratorCs, /"-shm"/, 'SQLite migration must not copy raw -shm file');
assert.match(legacyMigratorCs, /if \(!TryCopyDirectoryTree\(subDir, destSub\)\)[\s\S]*?return false;/, 'TryCopyDirectoryTree must propagate subdirectory failures');
assert.match(legacyMigratorCs, /managed-comfy/);
assert.match(providerRegistryCs, /UnmappedMemberHandling = JsonUnmappedMemberHandling\.Skip/);
assert.match(providerRegistryCs, /accounts\.json\.bak/);
assert.match(providerRegistryCs, /ApplyOwnerOnlyFileAcl/);
assert.match(providerRegistryCs, /raw == "\[\]"/, 'Empty [] target accounts.json must allow recovery from legacy directory');
assert.match(registryStoreCs, /VACUUM INTO/);
assert.match(registryStoreCs, /ApplyOwnerOnlyFileAcl/);
assert.match(setupInstallCs, /File\.Exists\(manifest\) && Attributes\(portable\) != null/);

// 3. Feedback placement: no top banner in Local Agent Channels; inline per-card feedback with close button & auto-dismiss
assert.doesNotMatch(indexHtml, /id="settings-agent-feedback"/, 'Top agent feedback banner must be removed');
assert.doesNotMatch(indexHtml, /<details open class="settings-group">\s*<summary data-i18n="settingsAgentChannelsGroup">/, 'Agent channels list must not be wrapped in dropdown');
assert.match(settingsPaneMjs, /function setCardFeedback\(/);
assert.match(settingsPaneMjs, /settings-card-feedback/);
assert.match(settingsPaneMjs, /settings-feedback-close/);
assert.match(settingsPaneMjs, /8000/);

// 4. Vague copy elimination & real verification
const productFiles = await sourceFiles('src');
for (const path of productFiles) {
  const src = await read(path);
  assert.doesNotMatch(src, /已识别，首次使用时验证|首次使用成功后完成验证|本机没有可自动列出的模型|尚未核验渠道登录状态|（未核验）|待实机验证|本机未订阅|未订阅 \/ 未实现|no subscription on this machine|verified on first use|first successful use|pending validation/i,
    `${path} still contains vague or personalized status copy`);
}
assert.match(sessionManagerCs, /string\.IsNullOrWhiteSpace\(replyText\.ToString\(\)\)/, 'VerifyChannelAsync must require non-empty reply text');
assert.match(styleCss, /\.agent-status-dot\[data-status="untested"\]/, 'Untested model status dot must be visually distinct from live-verified green');
assert.match(settingsPaneMjs, /const modelParamDrafts = new Map\(\)/, 'Model parameter edits must preserve unsaved drafts across re-renders');
assert.match(settingsPaneMjs, /settings-agent-list-error/, 'List probe errors must not be attributed to an unrelated channel card');
assert.match(serviceStateCs, /"agents\.channels\.verify"/);
assert.match(serviceStateCs, /"agents\.channels\.models\.save"/);
assert.match(bridgeCs, /"agents\.channels\.verify"/);
assert.match(bridgeCs, /"agents\.channels\.models\.save"/);
assert.match(sessionManagerCs, /VerifyChannelAsync\(/);
assert.match(sessionManagerCs, /Reply with OK only\./);
assert.match(settingsPaneMjs, /call\('agents\.channels\.verify'/);
assert.match(settingsPaneMjs, /settingsChVerifyCostNote/);

// 5. Local Agent Channel card UI structure & wired per-model parameters
assert.match(agentsCs, /record AgentModelParamCapabilities\(/);
assert.match(agentsCs, /record AgentModelConfig\(/);
assert.match(registryStoreCs, /SchemaVersion = 7/);
assert.match(registryStoreCs, /model_configs_json TEXT NOT NULL DEFAULT '\[\]'/);
assert.match(registryStoreCs, /SaveModelConfigs\(/);
assert.match(registryStoreCs, /RecordVerificationResult\(/);
assert.match(settingsPaneMjs, /const ALL_REASONING_EFFORTS = \['low', 'medium', 'high', 'xhigh', 'max'\]/);
assert.match(settingsPaneMjs, /settings-ch-drawer/);
assert.match(settingsPaneMjs, /settings-model-add-row/);
assert.match(settingsPaneMjs, /settings-effort-chips/);
assert.match(settingsPaneMjs, /caps\.supportsMaxOutputTokens/);
assert.match(settingsPaneMjs, /caps\.supportsImageInput/);
assert.match(settingsPaneMjs, /caps\.supportsReasoningEffort/);
assert.match(codexAdapterCs, /effort = _reasoningEffort/);
assert.match(codexAdapterCs, /type = "localImage"/);
assert.match(t3AdapterCs, /"--option"/);
assert.match(openCodeAdapterCs, /limitObj\["output"\]/);
assert.match(openCodeAdapterCs, /modelOpts\["reasoningEffort"\]/);
assert.match(dshAdapterCs, /contextWindow:/);
assert.match(sessionManagerCs, /agent-context-exceeded/);
assert.match(styleCss, /\.agent-status-dot\[data-status="error"\]/);

// 6. Agent node strictly filters to added && enabled channels + reasoning effort wired
assert.match(nodeEditorMjs, /const enabledChannels = allChannels\.filter\(\(channel\) => channel\.added && channel\.enabled\)/);
assert.match(nodeEditorMjs, /agent-effort-wrap/);
assert.match(agentNodeMjs, /reasoningEffort:/);
assert.match(agentPaneMjs, /agent-composer-effort/);
assert.match(agentPaneMjs, /reasoningEffort:/);
assert.match(appMjs, /reasoningEffort: task\.reasoningEffort \|\| ''/);
assert.match(appMjs, /onChannelsChanged: \(list\) => \{\s*agentPane\.setChannels\(list\);\s*refreshNodes\(\);/);

// 7. Open-source cleanliness, keyframe-pair entry, Blender guide, providers loading tone & tab cleanup
assert.match(indexHtml, /data-add-kind="keyframe-pair"/, 'Add menu must include keyframe-pair entry');
assert.doesNotMatch(dshAdapterCs, /"magpie"|group\/glm-5\.3-flash/, 'DshAdapter must not hardcode private fallback provider/model');
assert.doesNotMatch(localeMjs, /group\/deepseek|group\/model/, 'Locale placeholders must not leak private routing group examples');
assert.doesNotMatch(changelog, /file:\/\/\/[a-zA-Z]:/i, 'CHANGELOG must not contain local file:/// absolute paths');
assert.match(providersPaneMjs, /feedback\(text\('checkingProvider'\), 'info'\)/, 'Providers loading feedback must use info tone, not green success');
assert.match(providersPaneMjs, /clearFeedback,/);
assert.match(settingsPaneMjs, /onTabChanged\?\.\(tabId\)/);
assert.doesNotMatch(t3AdapterCs, /"[^"\r\n]*fail-closed[^"\r\n]*"/i, 'User-facing error must not leak fail-closed jargon');
assert.doesNotMatch(agentPaneMjs, /if \(!isModelSelectable\(m\)\) opt\.disabled = true/, 'Agent panel model select must omit unselectable placeholders');
for (const path of productFiles) {
  const src = await read(path);
  assert.doesNotMatch(src, /C:\\Users\\|SamediH|D:\\Software\\|D:\\Program\\/i, `${path} contains personal path or identifier`);
}

// 8. Version synchronized (0.7.4 -> 0.7.5)
assert.match(buildProps, /<Version>0\.7\.[45]<\/Version>/);
assert.match(mcpProgramCs, /\?\? "0\.7\.[45]"/);
assert.match(bridgeCs, /\?\? "0\.7\.[45]"/);
assert.match(settingsPaneMjs, /\|\| '0\.7\.[45]'/);
assert.match(appMjs, /appVersion: '0\.7\.[45]'/);
assert.match(appMjs, /appVersion \|\| '0\.7\.[45]'/);
assert.match(indexHtml, /Apeiform v0\.7\.[45]/);
assert.match(readme, /`v0\.7\.[45]`/);
assert.match(project, /`v0\.7\.[45]`/);
assert.match(changelog, /^# 更新日志\s+## v0\.7\.[45]/m);

console.log('verify-v074.mjs: static checks passed; running behavioral migration, ACL, .bak fallback, and Setup guard regressions...');

// 9. Behavioral regression tests (real filesystem dual-dir migration, empty [], WAL VACUUM INTO, owner-only ACL, .bak fallback, Setup portable-over-setup rejection)
const tempHarness = await mkdtemp(join(tmpdir(), 'apeiform-v074-beh-'));
try {
  const backendBinDir = resolve(root, 'src/Apeiform.Backend/bin/Release/net10.0');
  const csproj = `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Apeiform.Contracts"><HintPath>${resolve(backendBinDir, 'Apeiform.Contracts.dll')}</HintPath></Reference>
    <Reference Include="Apeiform.Storage"><HintPath>${resolve(backendBinDir, 'Apeiform.Storage.dll')}</HintPath></Reference>
    <Reference Include="Apeiform.Backend"><HintPath>${resolve(backendBinDir, 'Apeiform.Backend.dll')}</HintPath></Reference>
  </ItemGroup>
</Project>`;
  const harnessCs = `using System.Security.AccessControl;
using System.Security.Principal;
using Apeiform.Backend;
using Apeiform.Contracts;
using Apeiform.Storage;

string work = Path.Combine(Path.GetTempPath(), "apeiform-v074-run-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
try
{
    static void AssertOwnerOnlyAcl(string filePath)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var id = WindowsIdentity.GetCurrent();
        var sid = id.User!;
        var sec = new FileInfo(filePath).GetAccessControl();
        if (!sec.AreAccessRulesProtected)
            throw new Exception($"ACL inheritance was NOT disabled on {filePath}");
        var rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Length != 1 || rules[0].IdentityReference != sid)
            throw new Exception($"Expected strictly single owner rule on {filePath}, got {rules.Length}");
    }

    string legacy = Path.Combine(work, "legacy");
    Directory.CreateDirectory(Path.Combine(legacy, "providers"));
    string oldJson = """
    [
      {
        "profile": {
          "id": "11111111-1111-1111-1111-111111111111",
          "revision": "22222222-2222-2222-2222-222222222222",
          "name": "SyntheticChannelA",
          "kind": "json-api",
          "category": "image",
          "endpoint": "https://example.invalid/v1/",
          "header": "Authorization",
          "hasCredential": true,
          "unknownLegacyProp": 123,
          "models": [{ "id": "m1", "name": "M1" }],
          "api": { "submitPath": "images", "requestTemplate": "{}", "resultPath": "/data", "resultExtension": ".png" }
        },
        "credential": "Bearer synthetic-only"
      }
    ]
    """;
    File.WriteAllText(Path.Combine(legacy, "providers", "accounts.json"), oldJson);
    File.WriteAllBytes(Path.Combine(legacy, "providers", "queue.key"), new byte[32]);
    File.WriteAllText(Path.Combine(legacy, "settings.json"), "{\\"language\\":\\"zh-CN\\"}");
    File.WriteAllText(Path.Combine(legacy, "recent-projects.json"), "[]");
    File.WriteAllText(Path.Combine(legacy, "task-projects.json"), "[]");
    Directory.CreateDirectory(Path.Combine(legacy, "managed-comfy", "nested"));
    File.WriteAllText(Path.Combine(legacy, "managed-comfy", "nested", "ok.txt"), "ok");

    using (var legacyAgents = new AgentChannelRegistryStore(legacy))
    {
        legacyAgents.SaveModelConfigs("codex", [new AgentModelConfig("gpt-test", "GPT Test", true, ContextWindow: 128000, ReasoningEfforts: ["low", "high"])], "gpt-test", true);
        legacyAgents.RecordVerificationResult("codex", "gpt-test", true, null);
    }
    AssertOwnerOnlyAcl(Path.Combine(legacy, "agent-registry.sqlite"));

    // Case A: Empty target directory -> full migration + owner-only ACLs + WAL-folded sqlite (no -shm)
    string targetEmpty = Path.Combine(work, "target-empty");
    Directory.CreateDirectory(targetEmpty);
    if (!LegacyDataMigrator.HasUnmigratedLegacyData(targetEmpty, legacy))
        throw new Exception("Expected HasUnmigratedLegacyData=true before migration.");
    if (!LegacyDataMigrator.TryMigrateMissingData(targetEmpty, legacy))
        throw new Exception("Expected TryMigrateMissingData=true on empty target.");
    if (LegacyDataMigrator.TryMigrateMissingData(targetEmpty, legacy))
        throw new Exception("Expected TryMigrateMissingData to be idempotent.");
    if (LegacyDataMigrator.HasUnmigratedLegacyData(targetEmpty, legacy))
        throw new Exception("Expected HasUnmigratedLegacyData=false after migration.");
    if (File.Exists(Path.Combine(targetEmpty, "agent-registry.sqlite-shm")))
        throw new Exception("SQLite migration must NOT copy -shm file.");
    AssertOwnerOnlyAcl(Path.Combine(targetEmpty, "providers", "accounts.json"));
    AssertOwnerOnlyAcl(Path.Combine(targetEmpty, "providers", "queue.key"));
    AssertOwnerOnlyAcl(Path.Combine(targetEmpty, "agent-registry.sqlite"));
    using (var checkAgents = new AgentChannelRegistryStore(targetEmpty))
    {
        var codex = checkAgents.Get("codex") ?? throw new Exception("Missing migrated codex row.");
        if (codex.VerifiedOk != true || codex.ModelConfigs?.Any(m => m.ModelId == "gpt-test" && m.ContextWindow == 128000) != true)
            throw new Exception("Migrated SQLite VACUUM INTO snapshot lost data.");
    }

    // Case B: Target directory already contains empty [] accounts.json -> recovers legacy accounts
    string targetEmptyArr = Path.Combine(work, "target-empty-array");
    Directory.CreateDirectory(Path.Combine(targetEmptyArr, "providers"));
    File.WriteAllText(Path.Combine(targetEmptyArr, "providers", "accounts.json"), "[]");
    if (!LegacyDataMigrator.HasUnmigratedLegacyData(targetEmptyArr, legacy))
        throw new Exception("Expected HasUnmigratedLegacyData=true when target accounts.json is [].");
    if (!ProviderRegistry.TryMigrateLegacyProviders(targetEmptyArr, legacy))
        throw new Exception("Expected empty [] accounts.json to be recovered from legacy.");
    var regB = new ProviderRegistry(targetEmptyArr);
    if (regB.List().Length != 1)
        throw new Exception("Expected 1 recovered provider after [] replacement.");

    // Case C: Corrupt primary accounts.json -> falls back to .bak
    File.Copy(Path.Combine(targetEmpty, "providers", "accounts.json"), Path.Combine(targetEmpty, "providers", "accounts.json.bak"), true);
    File.WriteAllText(Path.Combine(targetEmpty, "providers", "accounts.json"), "{corrupt");
    var regC = new ProviderRegistry(targetEmpty);
    if (regC.List().Length != 1)
        throw new Exception("Expected .bak fallback recovery to return 1 provider.");

    Console.WriteLine("BEHAVIORAL_MIGRATION_OK");
}
finally
{
    try { Directory.Delete(work, recursive: true); } catch { }
}
`;
  await writeFile(join(tempHarness, 'VerifyBeh.csproj'), csproj, 'utf8');
  await writeFile(join(tempHarness, 'Program.cs'), harnessCs, 'utf8');
  const behOutDir = join(tempHarness, 'out');
  execFileSync('dotnet', ['build', join(tempHarness, 'VerifyBeh.csproj'), '-c', 'Release', '-m:1', '--output', behOutDir], {
    cwd: tempHarness,
    stdio: 'pipe',
  });
  const sqliteCandidates = [
    resolve(root, 'src/Apeiform.Desktop/bin/Release/net10.0-windows/sqlite3.dll'),
    resolve(root, 'src/Apeiform.Desktop/bin/Release/net10.0-windows/win-x64/sqlite3.dll'),
  ];
  let sqliteCopied = false;
  for (const cand of sqliteCandidates) {
    try {
      await copyFile(cand, join(behOutDir, 'sqlite3.dll'));
      sqliteCopied = true;
      break;
    } catch { }
  }
  assert.equal(sqliteCopied, true, 'sqlite3.dll must exist in Release desktop output for behavioral SQLite test');
  const behOut = execFileSync('dotnet', [join(behOutDir, 'VerifyBeh.dll')], { cwd: behOutDir, encoding: 'utf8' });
  assert.match(behOut, /BEHAVIORAL_MIGRATION_OK/);

  // Case D: SetupInstall rejects portable.txt extracted onto Setup directory (.apeiform-install.sha256)
  const cscPath = join(process.env.SystemRoot || 'C:\\Windows', 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe');
  const setupTestCs = `using System;
using System.IO;
internal static class Setup {
  internal static string Text(string zh, string en) { return zh; }
  public static int Main(string[] args) {
    string dir = args[0];
    try {
      SetupInstall.IsUpgrade(dir);
      Console.Error.WriteLine("UNEXPECTED_SUCCESS");
      return 2;
    } catch (Exception ex) {
      if (ex.Message.Contains("portable.txt")) {
        Console.WriteLine("SETUP_PORTABLE_REJECT_OK");
        return 0;
      }
      Console.Error.WriteLine("WRONG_ERROR: " + ex.Message);
      return 3;
    }
  }
}`;
  const setupTestFile = join(tempHarness, 'SetupTest.cs');
  const setupTestExe = join(tempHarness, 'SetupTest.exe');
  await writeFile(setupTestFile, setupTestCs, 'utf8');
  execFileSync(cscPath, [
    '/nologo', '/target:exe', '/platform:x64',
    '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.IO.Compression.dll',
    `/out:${setupTestExe}`,
    setupTestFile,
    resolve(root, 'packaging/SetupInstall.cs'),
  ], { stdio: 'pipe' });
  const mixedInstallDir = join(tempHarness, 'mixed-setup-dir');
  await mkdir(mixedInstallDir, { recursive: true });
  await writeFile(join(mixedInstallDir, '.apeiform-install.sha256'), '0'.repeat(64) + '\tApeiform.exe\n', 'utf8');
  await writeFile(join(mixedInstallDir, 'portable.txt'), 'Apeiform portable mode', 'utf8');
  const setupOut = execFileSync(setupTestExe, [mixedInstallDir], { encoding: 'utf8' });
  assert.match(setupOut, /SETUP_PORTABLE_REJECT_OK/);
} finally {
  await rm(tempHarness, { recursive: true, force: true }).catch(() => {});
}

console.log('verify-v074.mjs: all v0.7.4 static + behavioral migration/ACL/.bak/Setup assertions passed.');
