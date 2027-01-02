[CmdletBinding()]
param(
    [string] $PackageSource,
    [string] $SqliteArchive,
    [string] $FfmpegArchive,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
[xml]$properties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
$version = $properties.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Set a valid release version in Directory.Build.props.' }

$workspacePrefix = $root + [IO.Path]::DirectorySeparatorChar
function Assert-WorkspacePath([string]$path) {
    $full = [IO.Path]::GetFullPath($path)
    if (-not $full.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "The build output must remain in the source workspace: $full"
    }
    for ($current = $full; $current.Length -ge $root.Length; $current = Split-Path -Parent $current) {
        if (Test-Path -LiteralPath $current) {
            $entry = Get-Item -LiteralPath $current -Force
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked output path: $current" }
        }
        if ($current -eq $root) { break }
    }
    return $full
}

if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root "artifacts/v$version" }
$out = Assert-WorkspacePath $OutputDirectory
$work = Assert-WorkspacePath (Join-Path $root ('artifacts/.release-' + [Guid]::NewGuid().ToString('N')))
$payload = Join-Path $work 'payload'
New-Item -ItemType Directory -Path $work,$payload -Force | Out-Null
try {
    if (-not $SqliteArchive) {
        $SqliteArchive = Join-Path $work 'sqlite.zip'
        Invoke-WebRequest -Uri 'https://www.sqlite.org/2026/sqlite-dll-win-x64-3530400.zip' -OutFile $SqliteArchive
    }
    $sqliteHash = (Get-FileHash -LiteralPath $SqliteArchive -Algorithm SHA256).Hash
    if ($sqliteHash -ne '8B959B7EFF4A81F6A62FC3468F9273E5CFE78D4A927E62215AED231B654FB104') {
        throw 'SQLite archive SHA-256 does not match the pinned release.'
    }

    $project = Join-Path $root 'src/Apeiform.Desktop/Apeiform.Desktop.csproj'
    $restore = @('restore',$project,'--runtime','win-x64','-m:1','-p:RuntimeFrameworkVersion=10.0.15','-p:SelfContained=true')
    if ($PackageSource) { $restore += @('--source',$PackageSource) }
    & dotnet @restore
    if ($LASTEXITCODE -ne 0) { throw 'Release restore failed.' }
    & dotnet publish $project --no-restore --runtime win-x64 --self-contained true --configuration Release -m:1 `
        '-p:RuntimeFrameworkVersion=10.0.15' '-p:DebugType=None' '-p:DebugSymbols=false' `
        '-p:ContinuousIntegrationBuild=true' '-p:UseSharedCompilation=false' --output $payload
    if ($LASTEXITCODE -ne 0) { throw 'Release publish failed.' }

    $mcpProject = Join-Path $root 'src/Apeiform.Mcp/Apeiform.Mcp.csproj'
    $mcpRestore = @('restore',$mcpProject,'--runtime','win-x64','-m:1','-p:RuntimeFrameworkVersion=10.0.15','-p:SelfContained=true')
    if ($PackageSource) { $mcpRestore += @('--source',$PackageSource) }
    & dotnet @mcpRestore
    if ($LASTEXITCODE -ne 0) { throw 'MCP release restore failed.' }
    & dotnet publish $mcpProject --no-restore --runtime win-x64 --self-contained true --configuration Release -m:1 `
        '-p:RuntimeFrameworkVersion=10.0.15' '-p:DebugType=None' '-p:DebugSymbols=false' `
        '-p:ContinuousIntegrationBuild=true' '-p:UseSharedCompilation=false' --output $payload
    if ($LASTEXITCODE -ne 0) { throw 'MCP release publish failed.' }

    $sqlite = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $SqliteArchive).ProviderPath)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($sqlite.GetEntry('sqlite3.dll'),(Join-Path $payload 'sqlite3.dll')) }
    finally { $sqlite.Dispose() }

    $pinnedFfmpegName = 'ffmpeg-n8.1.4-3-gdda796fddf-win64-lgpl-shared-8.1.zip'
    $pinnedFfmpegHash = 'C23B5BC8B4DA3F48779D358EA01F670D42AB00E13905CC439209C57B62017618'
    if (-not $FfmpegArchive) {
        $cachedFfmpeg = Join-Path $root ".agent/packages/downloads/$pinnedFfmpegName"
        if (Test-Path -LiteralPath $cachedFfmpeg -PathType Leaf) {
            $FfmpegArchive = $cachedFfmpeg
        } else {
            $FfmpegArchive = Join-Path $work 'ffmpeg.zip'
            Invoke-WebRequest -Uri "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-05-12-43/$pinnedFfmpegName" -OutFile $FfmpegArchive
        }
    }
    $ffmpegHash = (Get-FileHash -LiteralPath $FfmpegArchive -Algorithm SHA256).Hash
    if ($ffmpegHash -ne $pinnedFfmpegHash) {
        throw "FFmpeg archive SHA-256 does not match the pinned LGPL release: $ffmpegHash"
    }
    $ffmpegTarget = Join-Path $payload 'tools/ffmpeg'
    New-Item -ItemType Directory -Path $ffmpegTarget -Force | Out-Null
    $ffmpegZip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $FfmpegArchive).ProviderPath)
    try {
        foreach ($entry in $ffmpegZip.Entries) {
            if ([string]::IsNullOrEmpty($entry.Name)) { continue }
            $slash = $entry.FullName.IndexOf('/')
            if ($slash -lt 0) { continue }
            $rel = $entry.FullName.Substring($slash + 1)
            if (($rel -like 'bin/*.exe' -or $rel -like 'bin/*.dll') -and $entry.Name -ne 'ffplay.exe') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $ffmpegTarget $entry.Name), $true)
            } elseif ($rel -eq 'LICENSE.txt') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $payload 'FFMPEG-LICENSE.txt'), $true)
            }
        }
    }
    finally { $ffmpegZip.Dispose() }

    foreach ($document in @('README.md','PROJECT.md','CHANGELOG.md','LICENSE','THIRD_PARTY_NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $root $document) -Destination $payload
    }
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
    $webView = Join-Path $nuget 'microsoft.web.webview2/1.0.4370.26'
    Copy-Item -LiteralPath (Join-Path $webView 'LICENSE.txt') -Destination (Join-Path $payload 'WEBVIEW2-LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $webView 'NOTICE.txt') -Destination (Join-Path $payload 'WEBVIEW2-NOTICE.txt')
    $coreRuntime = Join-Path $nuget 'microsoft.netcore.app.runtime.win-x64/10.0.15'
    $desktopRuntime = Join-Path $nuget 'microsoft.windowsdesktop.app.runtime.win-x64/10.0.15'
    Copy-Item -LiteralPath (Join-Path $coreRuntime 'LICENSE.TXT') -Destination (Join-Path $payload 'DOTNET-RUNTIME-LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $coreRuntime 'THIRD-PARTY-NOTICES.TXT') -Destination (Join-Path $payload 'DOTNET-THIRD-PARTY-NOTICES.txt')
    Copy-Item -LiteralPath (Join-Path $desktopRuntime 'LICENSE') -Destination (Join-Path $payload 'DOTNET-WINDOWSDESKTOP-LICENSE.txt')

    foreach ($required in @('Apeiform.exe','Apeiform.Mcp.exe','sqlite3.dll','hostfxr.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','FFMPEG-LICENSE.txt','tools/ffmpeg/ffmpeg.exe','tools/ffmpeg/ffprobe.exe')) {
        if (-not (Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) { throw "Missing release file: $required" }
    }
    if (-not (Get-ChildItem -LiteralPath $payload -File -Recurse -Filter 'WebView2Loader.dll')) { throw 'Missing WebView2 native loader.' }
    $unexpected = Get-ChildItem -LiteralPath $payload -Recurse -Force | Where-Object {
        $_.Name -match '^(\.agent|Design_Docs|\.git|TestResults|UserData)$|\.(pdb|log|sqlite|sqlite3|db)$' -or
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    }
    if ($unexpected) { throw "The release contains an unexpected file: $($unexpected[0].FullName)" }
    $portable = Join-Path $work "Apeiform-v$version-win-x64-portable.zip"
    $marker = Join-Path $payload 'portable.txt'
    [IO.File]::WriteAllText($marker, "Apeiform portable mode`r`nDo NOT extract the portable archive over an existing Setup installation directory (.apeiform-install.sha256); use the setup installer for in-place upgrades.`r`n")
    [IO.Compression.ZipFile]::CreateFromDirectory($payload,$portable,[IO.Compression.CompressionLevel]::Optimal,$false)
    Remove-Item -LiteralPath $marker

    Copy-Item -LiteralPath (Join-Path $root 'packaging/Uninstall-Apeiform.ps1'),(Join-Path $root 'packaging/Uninstall-Apeiform.cmd') -Destination $payload
    $setupZip = Join-Path $work 'setup-payload.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($payload,$setupZip,[IO.Compression.CompressionLevel]::Optimal,$false)
    $setup = Join-Path $work "Apeiform-v$version-win-x64-setup.exe"
    $framework = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319'
    $setupCode = @('Setup.cs','SetupInstall.cs','SetupWizard.cs' | ForEach-Object { Join-Path $root ('packaging/' + $_) })
    $setupIcon = Join-Path $root 'src/Apeiform.Desktop/Assets/apeiform.ico'
    & (Join-Path $framework 'csc.exe') /nologo /target:winexe /platform:x64 /optimize+ `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll `
        "/win32icon:$setupIcon" "/resource:$setupZip,Apeiform.Payload" "/out:$setup" @setupCode
    if ($LASTEXITCODE -ne 0) { throw 'Setup compilation failed.' }

    $sums = Join-Path $work 'SHA256SUMS.txt'
    $checksums = foreach ($file in @($portable,$setup)) {
        '{0}  {1}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant(),[IO.Path]::GetFileName($file)
    }
    [IO.File]::WriteAllLines($sums,$checksums)
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    foreach ($file in @($portable,$setup,$sums)) {
        $destination = Assert-WorkspacePath (Join-Path $out ([IO.Path]::GetFileName($file)))
        Move-Item -LiteralPath $file -Destination $destination -Force
        Get-Item -LiteralPath $destination | Select-Object Name,Length,FullName
    }
}
finally {
    if ((Test-Path -LiteralPath $work -PathType Container) -and
        (Split-Path -Parent $work) -eq (Join-Path $root 'artifacts') -and
        (Split-Path -Leaf $work).StartsWith('.release-', [StringComparison]::Ordinal)) {
        $verifiedWork = Assert-WorkspacePath $work
        Remove-Item -LiteralPath $verifiedWork -Recurse -Force
    }
}
