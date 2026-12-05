#requires -Version 7
<#
.SYNOPSIS
Installs the memory kit in place, for a Debug build of the app and for its tests.

.DESCRIPTION
A Debug build runs build\memory-kit\server.mjs once build\memory-kit\node_modules exists, with the
Node in build\memory-kit\.node when that folder holds one. This script makes both folders the checked
way, whatever Node is on PATH:
- the Node runtime the installer ships, put in .node: the version in build\trade-kit\node-version.txt,
  downloaded from nodejs.org and refused unless it matches build\trade-kit\node-win-x64.sha256 (the
  one pin of the installer and of this script). The checked zip is kept in .node as
  pinned-node.zip. A .node is kept only when that zip still matches the pin and its node.exe matches
  the one in .node; a .node that cannot be checked so (no zip kept, as after an older run of this
  script) is downloaded again;
- npm ci --ignore-scripts, from package-lock.json, run by that Node's own npm; the install script of
  better-sqlite3 is not run. npm audit signatures then checks each package's registry signature, as
  bundle.ps1 does;
- the native module of better-sqlite3 for that Node's module ABI, downloaded and checked against
  better-sqlite3-win-x64.sha256 (prebuilt.ps1);
- the smoke test (test\smoke.mjs): a better-sqlite3 round trip, then server.mjs against a fake
  embedding server.
Nothing is pruned. Run the tests afterwards with ".node\node.exe --test --test-concurrency=1
test/kit.test.mjs" in this folder.
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'prebuilt.ps1')

$tradeKit = Join-Path $PSScriptRoot '..\trade-kit'
$nodeVersion = (Get-Content (Join-Path $tradeKit 'node-version.txt')).Trim()
if ($nodeVersion -notmatch '^v\d+\.\d+\.\d+$') { throw "Not a Node version: '$nodeVersion'" }
$nodeHash = (Get-Content (Join-Path $tradeKit 'node-win-x64.sha256')).Trim()
if ($nodeHash -notmatch '^[0-9a-f]{64}$') { throw 'node-win-x64.sha256 does not hold a SHA-256.' }

$nodeFolder = Join-Path $PSScriptRoot '.node'
$node = Join-Path $nodeFolder 'node.exe'
$archive = "node-$nodeVersion-win-x64.zip"
# The checked download, kept so that a later run can check the .node it unpacked.
$keptZip = Join-Path $nodeFolder 'pinned-node.zip'

<#
.SYNOPSIS
True when .node can be shown to be the pinned download: the kept zip matches the pinned SHA-256, and
the node.exe in .node is the one in that zip. A version number alone proves nothing: any node.exe can
report it.
#>
function Test-KeptNode {
    if (-not (Test-Path $node) -or -not (Test-Path $keptZip)) { return $false }
    if ((Get-FileHash $keptZip -Algorithm SHA256).Hash.ToLowerInvariant() -ne $nodeHash) { return $false }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($keptZip)
    try {
        $entry = $zip.GetEntry("node-$nodeVersion-win-x64/node.exe")
        if ($null -eq $entry) { return $false }
        $stream = $entry.Open()
        try {
            $packed = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $zip.Dispose()
    }
    return $packed -eq (Get-FileHash $node -Algorithm SHA256).Hash
}

$work = Join-Path ([IO.Path]::GetTempPath()) "memory-kit-dev-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    if (-not (Test-KeptNode)) {
        $download = Join-Path $work $archive
        Invoke-WebRequest -Uri "https://nodejs.org/dist/$nodeVersion/$archive" -OutFile $download
        $actual = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $nodeHash) { throw "The Node download does not match the pinned SHA-256. Expected $nodeHash, got $actual." }
        $unpacked = Join-Path $work 'node'
        Expand-Archive -Path $download -DestinationPath $unpacked -Force
        if (Test-Path $nodeFolder) { Remove-Item -Recurse -Force $nodeFolder }
        # The whole distribution, npm with it, so that nothing of the Node on PATH is used.
        Move-Item (Join-Path $unpacked "node-$nodeVersion-win-x64") $nodeFolder
        Move-Item $download $keptZip
    }
    $reported = (& $node --version).Trim()
    if ($reported -ne $nodeVersion) { throw "The Node in .node reports '$reported', not '$nodeVersion'." }

    Push-Location $PSScriptRoot
    try {
        & (Join-Path $nodeFolder 'npm.cmd') ci --ignore-scripts --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
        & (Join-Path $nodeFolder 'npm.cmd') audit signatures
        if ($LASTEXITCODE -ne 0) { throw 'A package of the memory kit failed its registry signature check.' }
    }
    finally {
        Pop-Location
    }

    $version = Install-BetterSqlitePrebuilt -ModulesDirectory (Join-Path $PSScriptRoot 'node_modules') -Node $node -WorkDirectory $work
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

& $node (Join-Path $PSScriptRoot 'test\smoke.mjs') $PSScriptRoot
if ($LASTEXITCODE -ne 0) { throw 'The smoke test of the memory kit failed.' }
Write-Host "Memory kit installed in $PSScriptRoot with better-sqlite3 $version for Node $nodeVersion in $nodeFolder."
