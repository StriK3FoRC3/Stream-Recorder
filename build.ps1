# Publishes Stream Recorder to dist\StreamRecorder (Windows PowerShell 5.1 compatible).
# Never touches data\, logs\ or Recordings\ inside the target folder.
# Every run is one app update: the dev number in Directory.Build.props goes up by one ("V0.1.0-dev V3").
# -Final builds the version to publish, without the dev label (the number stays as it is).
param([switch]$Final)
$ErrorActionPreference = 'Stop'

$root    = $PSScriptRoot
$staging = Join-Path $root 'obj\publish-staging'
$target  = Join-Path $root 'dist\StreamRecorder'

$props     = Join-Path $root 'Directory.Build.props'
$propsText = [IO.File]::ReadAllText($props)
$devLine   = [regex]'<DevBuild>(\d+)</DevBuild>'
$devMatch  = $devLine.Match($propsText)
if (-not $devMatch.Success) { throw 'Directory.Build.props has no <DevBuild> number' }
$dev = if ($Final) { 0 } else { [int]$devMatch.Groups[1].Value + 1 }

if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }

dotnet publish (Join-Path $root 'src\StreamRecorder.App') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=embedded -p:DevBuild=$dev -o $staging
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

New-Item -ItemType Directory -Force -Path $target | Out-Null

# Binaries: only files from the staging folder, so user data next to them stays.
Get-ChildItem $staging -File | Where-Object { $_.Extension -ne '.pdb' } |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $target $_.Name) -Force }

# The new binaries are in place: keep the number. A failed build does not use one up.
if (-not $Final) { [IO.File]::WriteAllText($props, $devLine.Replace($propsText, "<DevBuild>$dev</DevBuild>")) }

# Tools (about 500 MB): copy only files that are new or different.
$toolsSrc = Join-Path $root 'tools'
$toolsDst = Join-Path $target 'tools'
$copied = 0
Get-ChildItem $toolsSrc -Recurse -File | ForEach-Object {
    $dst = Join-Path $toolsDst $_.FullName.Substring($toolsSrc.Length).TrimStart('\')
    $same = $false
    if (Test-Path -LiteralPath $dst) {
        $d = Get-Item -LiteralPath $dst
        $same = ($d.Length -eq $_.Length) -and ($d.LastWriteTimeUtc -eq $_.LastWriteTimeUtc)
    }
    if (-not $same) {
        New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
        Copy-Item -LiteralPath $_.FullName -Destination $dst -Force
        $copied++
    }
}

Remove-Item $staging -Recurse -Force
Write-Host "Done: $target, $(if ($Final) { 'final build' } else { "dev V$dev" }) ($copied tool files copied)"
