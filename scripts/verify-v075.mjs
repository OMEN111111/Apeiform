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
  serviceContractsCs,
  serviceStateCs,
  backendClientCs,
  backendHostCs,
  programCs,
  singleInstanceCs,
  mainWindowCs,
  bridgeCs,
  appMjs,
  localeMjs,
  settingsPaneMjs,
  indexHtml,
  buildProps,
  mcpProgramCs,
  readme,
  project,
  changelog,
] = await Promise.all([
  read('src/Apeiform.Contracts/Service.cs'),
  read('src/Apeiform.Backend/ServiceState.cs'),
  read('src/Apeiform.Backend/BackendClient.cs'),
  read('src/Apeiform.Backend/BackendHost.cs'),
  read('src/Apeiform.Desktop/Program.cs'),
  read('src/Apeiform.Desktop/SingleInstance.cs'),
  read('src/Apeiform.Desktop/MainWindow.cs'),
  read('src/Apeiform.Desktop/MainWindow.Bridge.cs'),
  read('src/Apeiform.Desktop/Web/app.mjs'),
  read('src/Apeiform.Desktop/Web/locale.mjs'),
  read('src/Apeiform.Desktop/Web/settings-pane.mjs'),
  read('src/Apeiform.Desktop/Web/index.html'),
  read('Directory.Build.props'),
  read('src/Apeiform.Mcp/Program.cs'),
  read('README.md'),
  read('PROJECT.md'),
  read('CHANGELOG.md'),
]);

// 1. Static assertions: handshake auth verification, single instance, parent stdin lifetime binding, security boundary preserved
assert.match(serviceContractsCs, /bool UiAuthenticated = false/);
assert.match(serviceStateCs, /new ServiceStatus\(_instanceId, _generation\.PendingCount, _uiAuthenticationAvailable, isAuthenticatedUi\)/);
assert.match(backendClientCs, /if \(!status\.UiAuthenticated\)/);
assert.match(backendClientCs, /"ui-auth-mismatch"/);
assert.match(backendHostCs, /PipeProtocol\.VerifyUiProof\(uiAuthKey, request\)/);
assert.match(backendHostCs, /uiReplayGuard\.TryConsume\(seq\)/);
assert.match(programCs, /SingleInstance\.TryAcquire\(launch\.DataDirectory/);
assert.match(programCs, /--bind-parent-stdin/);
assert.match(programCs, /TrimStart\('\\uFEFF'\)/);
assert.match(singleInstanceCs, /Local\\\\Apeiform-UI-v1-/);
assert.match(singleInstanceCs, /PipeOptions\.CurrentUserOnly/);
assert.match(singleInstanceCs, /AbandonedMutexException/);
assert.match(mainWindowCs, /StandardInputEncoding = Encoding\.ASCII/);
assert.match(mainWindowCs, /start\.ArgumentList\.Add\("--bind-parent-stdin"\)/);
assert.match(mainWindowCs, /error\.Code is "ui-auth-unavailable" or "ui-auth-mismatch"/);
assert.match(mainWindowCs, /ActivateFromSecondInstance/);
assert.match(appMjs, /'ui-auth-required': 'uiAuthRequired'/);
assert.match(appMjs, /'ui-auth-mismatch': 'uiAuthMismatch'/);
assert.match(appMjs, /'ui-auth-unavailable': 'uiAuthUnavailable'/);
assert.match(appMjs, /desktopEvents\.addEventListener\('openProject'/);
assert.match(localeMjs, /uiAuthRequired:/);
assert.match(localeMjs, /uiAuthMismatch:/);
assert.match(localeMjs, /uiAuthUnavailable:/);

// 2. Human-readable error copy: zero internal UI-auth jargon anywhere in src/
const productFiles = await sourceFiles('src');
for (const path of productFiles) {
  const src = await read(path);
  assert.doesNotMatch(src, /经认证的 Apeiform 桌面 UI 通道|桌面 UI 认证|service 模式/, `${path} still contains internal auth jargon`);
  assert.doesNotMatch(src, /C:\\Users\\|SamediH|D:\\Software\\|D:\\Program\\/i, `${path} contains personal path or identifier`);
}

// 3. Version 0.7.5 synchronized everywhere
assert.match(buildProps, /<Version>0\.7\.5<\/Version>/);
assert.match(mcpProgramCs, /\?\? "0\.7\.5"/);
assert.match(bridgeCs, /\?\? "0\.7\.5"/);
assert.match(settingsPaneMjs, /\|\| '0\.7\.5'/);
assert.match(appMjs, /appVersion: '0\.7\.5'/);
assert.match(appMjs, /appVersion \|\| '0\.7\.5'/);
assert.match(indexHtml, /Apeiform v0\.7\.5/);
assert.match(readme, /`v0\.7\.5`/);
assert.match(project, /`v0\.7\.5`/);
assert.match(changelog, /^# 更新日志\s+## v0\.7\.5/m);

console.log('verify-v075.mjs: static checks passed; running behavioral desktop-auth, fail-closed, parent-lifetime, and single-instance regressions...');

// 4. Behavioral regression tests against real compiled Backend + Desktop binaries
const tempHarness = await mkdtemp(join(tmpdir(), 'apeiform-v075-beh-'));
try {
  const backendBinDir = resolve(root, 'src/Apeiform.Backend/bin/Release/net10.0');
  const desktopExe = resolve(root, 'src/Apeiform.Desktop/bin/Release/net10.0-windows/Apeiform.exe');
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

  const harnessCs = `using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apeiform.Backend;
using Apeiform.Contracts;

string desktopExe = args[0];
string work = Path.Combine(Path.GetTempPath(), "apeiform-v075-run-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);

static void Fail(string msg) => throw new Exception(msg);

static async Task AssertRejectsAsync(Func<Task> action, string expectedCode, string label)
{
    try
    {
        await action();
        Fail($"{label}: expected BackendException({expectedCode}), but succeeded.");
    }
    catch (BackendException ex) when (ex.Code == expectedCode)
    {
        if (ex.Message.Contains("经认证的 Apeiform 桌面 UI 通道", StringComparison.Ordinal))
            Fail($"{label}: error message still leaks internal jargon: {ex.Message}");
    }
    catch (BackendException ex)
    {
        Fail($"{label}: expected code {expectedCode}, got {ex.Code} ({ex.Message})");
    }
}

try
{
    // B0: Backward-compatible ServiceStatus JSON (old v0.7.4 host omits uiAuthenticated -> defaults to false)
    var legacyStatus = JsonSerializer.Deserialize<ServiceStatus>(
        """{"serviceInstanceId":"11111111-1111-1111-1111-111111111111","pendingJobs":0,"uiAuthenticationAvailable":true}""",
        new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new Exception("Failed to deserialize legacy ServiceStatus.");
    if (!legacyStatus.UiAuthenticationAvailable || legacyStatus.UiAuthenticated)
        Fail($"Expected UiAuthenticationAvailable=true, UiAuthenticated=false; got {legacyStatus}");

    // B1 + B2 + B3: Authenticated UI handshake, unauthenticated fail-closed, gate self-approval rejection, mismatched key handshake rejection
    string dataDir1 = Path.Combine(work, "data-1");
    string projDir1 = Path.Combine(work, "proj-1");
    Directory.CreateDirectory(dataDir1);
    Directory.CreateDirectory(projDir1);

    byte[] key1 = RandomNumberGenerator.GetBytes(32);
    byte[] key2 = RandomNumberGenerator.GetBytes(32);
    using var hostCts1 = new CancellationTokenSource();
    Task hostTask1 = BackendHost.RunAsync(dataDir1, hostCts1.Token, uiAuthKey: key1);
    await Task.Delay(350);

    try
    {
        // B1: Authenticated UI client with matching key1
        await using var uiClient = await BackendClient.ConnectAsync(dataDir1, () => { }, uiAuthKey: key1);
        ServiceStatus statusAuth = await uiClient.CallAsync<ServiceStatus>("service.status");
        if (!statusAuth.UiAuthenticationAvailable || !statusAuth.UiAuthenticated)
            Fail($"B1 failed: expected authenticated status, got {statusAuth}");

        ProjectSnapshot created = await uiClient.CallAsync<ProjectSnapshot>("projects.create", new CreateProjectRequest(projDir1, "AuthTestProj"));
        if (!File.Exists(created.ManifestPath))
            Fail("B1 failed: created project manifest does not exist.");

        ProjectSnapshot reopened = await uiClient.CallAsync<ProjectSnapshot>("projects.open", new OpenProjectRequest(created.ManifestPath));
        if (reopened.ProjectId != created.ProjectId)
            Fail("B1 failed: reopened project mismatch.");

        ProjectSnapshot withCanvas = await uiClient.CallAsync<ProjectSnapshot>("canvases.create", new CreateCanvasRequest(created.ManifestPath, "CanvasTwo"));
        if (withCanvas.Canvases.Length < 2)
            Fail("B1 failed: canvas create failed.");

        var channels = await uiClient.CallAsync<AgentChannelRecord[]>("agents.channels.list");
        if (channels.Length == 0)
            Fail("B1 failed: agents.channels.list returned empty.");

        var mcpStatus = await uiClient.CallAsync<McpServerStatusInfo>("mcp.status");
        if (mcpStatus.Transport != "stdio")
            Fail("B1 failed: unexpected mcp.status.");

        var manifestDoc = await uiClient.CallAsync<ManifestDocument>("manifest.create",
            new ManifestCreateRequest(created.ManifestPath, "M1"));
        if (manifestDoc.ManifestId == Guid.Empty)
            Fail("B1 failed: manifest.create failed.");

        // B2: Unauthenticated client (no UI key) MUST remain fail-closed on all guarded endpoints AND confirmation gates
        await using var unauthClient = await BackendClient.ConnectAsync(dataDir1, () => { }, uiAuthKey: null);
        ServiceStatus statusUnauth = await unauthClient.CallAsync<ServiceStatus>("service.status");
        if (!statusUnauth.UiAuthenticationAvailable || statusUnauth.UiAuthenticated)
            Fail($"B2 failed: unauthenticated client must get UiAuthenticated=false, got {statusUnauth}");

        string projDirDenied = Path.Combine(work, "proj-denied");
        Directory.CreateDirectory(projDirDenied);
        await AssertRejectsAsync(() => unauthClient.CallAsync<ProjectSnapshot>("projects.create", new CreateProjectRequest(projDirDenied, "Denied")), "ui-auth-required", "B2 projects.create");
        await AssertRejectsAsync(() => unauthClient.CallAsync<ProjectSnapshot>("projects.open", new OpenProjectRequest(created.ManifestPath)), "ui-auth-required", "B2 projects.open");
        await AssertRejectsAsync(() => unauthClient.CallAsync<ProjectSnapshot>("canvases.create", new CreateCanvasRequest(created.ManifestPath, "Denied")), "ui-auth-required", "B2 canvases.create");
        await AssertRejectsAsync(() => unauthClient.CallAsync<AgentChannelRecord[]>("agents.channels.list"), "ui-auth-required", "B2 agents.channels.list");
        await AssertRejectsAsync(() => unauthClient.CallAsync<McpServerStatusInfo>("mcp.status"), "ui-auth-required", "B2 mcp.status");
        await AssertRejectsAsync(() => unauthClient.CallAsync<BlenderStatusInfo>("blender.status"), "ui-auth-required", "B2 blender.status");
        await AssertRejectsAsync(() => unauthClient.CallAsync<bool>("service.shutdown"), "ui-auth-required", "B2 service.shutdown");
        await AssertRejectsAsync(() => unauthClient.CallAsync<ManifestGateDecideResult>("manifest.gate.decide",
            new ManifestGateDecideRequest(created.ManifestPath, withCanvas.Canvases[0].CanvasId, withCanvas.Canvases[0].Revision, Guid.NewGuid(), Guid.NewGuid(), "G1", "approved", "forged", Source: "ui")),
            "agent-project-unauthorized", "B2 manifest.gate.decide fail-closed");

        // B3: Mismatched key2 MUST fail immediately at ConnectAsync handshake with ui-auth-mismatch
        await AssertRejectsAsync(
            () => BackendClient.ConnectAsync(dataDir1, () => { }, uiAuthKey: key2),
            "ui-auth-mismatch",
            "B3 mismatched key ConnectAsync");
    }
    finally
    {
        hostCts1.Cancel();
        await hostTask1;
    }

    // B4: Legacy service with no UI key MUST fail immediately at ConnectAsync with ui-auth-unavailable
    string dataDirLegacy = Path.Combine(work, "data-legacy");
    Directory.CreateDirectory(dataDirLegacy);
    using var hostCtsLegacy = new CancellationTokenSource();
    Task hostTaskLegacy = BackendHost.RunAsync(dataDirLegacy, hostCtsLegacy.Token, uiAuthKey: null);
    await Task.Delay(300);
    try
    {
        await AssertRejectsAsync(
            () => BackendClient.ConnectAsync(dataDirLegacy, () => { }, uiAuthKey: key1),
            "ui-auth-unavailable",
            "B4 legacy service ConnectAsync");
    }
    finally
    {
        hostCtsLegacy.Cancel();
        await hostTaskLegacy;
    }

    // B5: Real Apeiform.exe --service --ui-auth-stdin --bind-parent-stdin exits cleanly when parent stdin closes (no orphan service)
    string dataDirBind = Path.Combine(work, "data-bind");
    string projDirBind = Path.Combine(work, "proj-bind");
    Directory.CreateDirectory(dataDirBind);
    Directory.CreateDirectory(projDirBind);
    byte[] keyBind = RandomNumberGenerator.GetBytes(32);

    var psi = new ProcessStartInfo(desktopExe)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        StandardInputEncoding = Encoding.ASCII,
    };
    psi.ArgumentList.Add("--service");
    psi.ArgumentList.Add("--data-dir");
    psi.ArgumentList.Add(dataDirBind);
    psi.ArgumentList.Add("--ui-auth-stdin");
    psi.ArgumentList.Add("--bind-parent-stdin");

    using var svcProc = Process.Start(psi) ?? throw new Exception("Failed to launch real --service");
    try
    {
        svcProc.StandardInput.WriteLine(Convert.ToBase64String(keyBind));
        svcProc.StandardInput.Flush();
        // Keep stdin open while testing authenticated calls
        await Task.Delay(500);
        await using (var bindClient = await BackendClient.ConnectAsync(dataDirBind, () => { }, uiAuthKey: keyBind))
        {
            var st = await bindClient.CallAsync<ServiceStatus>("service.status");
            if (!st.UiAuthenticated)
                Fail("B5 failed: real --service did not authenticate keyBind.");
            var p = await bindClient.CallAsync<ProjectSnapshot>("projects.create", new CreateProjectRequest(projDirBind, "BindProj"));
            if (!File.Exists(p.ManifestPath))
                Fail("B5 failed: real --service projects.create failed.");
        }

        // Now close parent stdin (simulating parent UI crash/exit) -> --service MUST exit automatically
        svcProc.StandardInput.Close();
        if (!svcProc.WaitForExit(5000))
            Fail("B5 failed: --service with --bind-parent-stdin stayed orphaned after parent stdin closed!");
        if (svcProc.ExitCode != 0)
            Fail($"B5 failed: --service exited with unexpected code {svcProc.ExitCode}");
    }
    finally
    {
        if (!svcProc.HasExited)
            try { svcProc.Kill(true); } catch { }
    }

    // B6: Real dual-launch single-instance enforcement (second Apeiform.exe activates primary and exits 0; killing primary cleans up --service)
    string dataDirSingle = Path.Combine(work, "data-single");
    Directory.CreateDirectory(dataDirSingle);
    var uiPsi = new ProcessStartInfo(desktopExe) { UseShellExecute = false };
    uiPsi.ArgumentList.Add("--data-dir");
    uiPsi.ArgumentList.Add(dataDirSingle);
    using var ui1 = Process.Start(uiPsi) ?? throw new Exception("Failed to start UI1");
    try
    {
        // Wait for UI1 to start its --service pipe
        bool pipeReady = false;
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            try
            {
                await using var probe = await BackendClient.ConnectAsync(dataDirSingle, () => { }, uiAuthKey: null);
                var s = await probe.CallAsync<ServiceStatus>("service.status");
                if (s.UiAuthenticationAvailable) { pipeReady = true; break; }
            }
            catch (BackendException) { }
        }
        if (!pipeReady)
            Fail("B6 failed: UI1 did not bring up authenticated --service within 10s.");

        // Launch second UI against the SAME dataDir -> MUST activate UI1 and exit 0 quickly without spawning a duplicate window
        using var ui2 = Process.Start(uiPsi) ?? throw new Exception("Failed to start UI2");
        if (!ui2.WaitForExit(6000))
        {
            try { ui2.Kill(true); } catch { }
            Fail("B6 failed: second Apeiform.exe instance did not hand off and exit!");
        }
        if (ui2.ExitCode != 0)
            Fail($"B6 failed: second Apeiform.exe exited with code {ui2.ExitCode}");
        if (ui1.HasExited)
            Fail("B6 failed: primary Apeiform.exe unexpectedly exited when second instance launched.");

        // Kill UI1 (simulating crash / Task Manager kill) -> child --service MUST self-terminate so pipe closes!
        ui1.Kill(entireProcessTree: false);
        ui1.WaitForExit(3000);

        bool serviceExited = false;
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(250);
            try
            {
                await using var probe = await BackendClient.ConnectAsync(dataDirSingle, () => { }, uiAuthKey: null);
                await probe.CallAsync<ServiceStatus>("service.status");
            }
            catch (BackendException ex) when (ex.Code is "service-unavailable" or "service-disconnected")
            {
                serviceExited = true;
                break;
            }
        }
        if (!serviceExited)
            Fail("B6 failed: child --service stayed alive as an orphan after UI1 was killed!");
    }
    finally
    {
        if (!ui1.HasExited)
            try { ui1.Kill(true); } catch { }
    }

    Console.WriteLine("BEHAVIORAL_V075_AUTH_OK");
}
finally
{
    try { Directory.Delete(work, recursive: true); } catch { }
}
`;

  await writeFile(join(tempHarness, 'VerifyV075Beh.csproj'), csproj, 'utf8');
  await writeFile(join(tempHarness, 'Program.cs'), harnessCs, 'utf8');
  const behOutDir = join(tempHarness, 'out');
  execFileSync('dotnet', ['build', join(tempHarness, 'VerifyV075Beh.csproj'), '-c', 'Release', '-m:1', '--output', behOutDir], {
    cwd: tempHarness,
    encoding: 'utf8',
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
  assert.equal(sqliteCopied, true, 'sqlite3.dll must exist in Release desktop output for behavioral auth test');
  const behOut = execFileSync('dotnet', [join(behOutDir, 'VerifyV075Beh.dll'), desktopExe], {
    cwd: behOutDir,
    encoding: 'utf8',
    timeout: 60000,
  });
  assert.match(behOut, /BEHAVIORAL_V075_AUTH_OK/);
} finally {
  await rm(tempHarness, { recursive: true, force: true }).catch(() => {});
}

console.log('verify-v075.mjs: all v0.7.5 static + behavioral desktop-auth, fail-closed, parent-lifetime, and single-instance assertions passed.');
