$ErrorActionPreference = 'Stop'
$installRoot = (Get-Item -LiteralPath $PSScriptRoot).FullName
$manifestPath = Join-Path $installRoot '.apeiform-install.sha256'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw 'The Apeiform installation manifest could not be found.'
}

function Assert-LocalPath($absolutePath) {
    for ($item = Get-Item -LiteralPath $absolutePath -Force; $null -ne $item; $item = $item.PSParentPath | ForEach-Object { if ($_) { Get-Item -LiteralPath $_ -Force } }) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The installation includes a Windows link or junction.'
        }
    }
}

Assert-LocalPath $manifestPath
$prefix = $installRoot + [IO.Path]::DirectorySeparatorChar
$files = @()
foreach ($line in Get-Content -LiteralPath $manifestPath) {
    if ($line -notmatch '^([A-Fa-f0-9]{64})\t([^:]+)$') { throw 'The installation manifest is invalid.' }
    $hash = $Matches[1]
    $relativePath = $Matches[2]
    $path = [IO.Path]::GetFullPath((Join-Path $installRoot $relativePath))
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or $path.Substring($prefix.Length) -cne $relativePath) {
        throw 'The installation manifest contains an invalid file path.'
    }
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        Assert-LocalPath $path
        $files += [pscustomobject]@{ Path = $path; Hash = $hash }
    }
}

$directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($file in $files) {
    if ((Get-FileHash -LiteralPath $file.Path -Algorithm SHA256).Hash -ne $file.Hash) {
        Write-Warning "Kept modified file $($file.Path)"
        continue
    }
    Assert-LocalPath $file.Path
    Remove-Item -LiteralPath $file.Path -Force
    for ($directory = Split-Path -Parent $file.Path; $directory -ne $installRoot; $directory = Split-Path -Parent $directory) {
        [void]$directories.Add($directory)
    }
}

Remove-Item -LiteralPath $manifestPath -Force
foreach ($directory in $directories | Sort-Object Length -Descending) {
    if ((Test-Path -LiteralPath $directory -PathType Container) -and -not (Get-ChildItem -LiteralPath $directory -Force)) {
        Assert-LocalPath $directory
        Remove-Item -LiteralPath $directory -Force
    }
}
Write-Output 'Apeiform application files have been removed. Projects and application settings are stored separately.'
