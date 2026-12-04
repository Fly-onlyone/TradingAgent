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
  one pin of the installer and of this script). A .node that reports that version already is kept;
- npm ci --ignore-scripts, from package-lock.json, run by that Node's own npm; the install script of
  better-sqlite3 is not run;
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
$work = Join-Path ([IO.Path]::GetTempPath()) "memory-kit-dev-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    $reported = if (Test-Path $node) { (& $node --version).Trim() } else { $null }
    if ($reported -ne $nodeVersion) {
        $archive = "node-$nodeVersion-win-x64.zip"
        $download = Join-Path $work $archive
        Invoke-WebRequest -Uri "https://nodejs.org/dist/$nodeVersion/$archive" -OutFile $download
        $actual = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $nodeHash) { throw "The Node download does not match the pinned SHA-256. Expected $nodeHash, got $actual." }
        $unpacked = Join-Path $work 'node'
        Expand-Archive -Path $download -DestinationPath $unpacked -Force
        if (Test-Path $nodeFolder) { Remove-Item -Recurse -Force $nodeFolder }
        # The whole distribution, npm with it, so that nothing of the Node on PATH is used.
        Move-Item (Join-Path $unpacked "node-$nodeVersion-win-x64") $nodeFolder
        $reported = (& $node --version).Trim()
        if ($reported -ne $nodeVersion) { throw "The Node in .node reports '$reported', not '$nodeVersion'." }
    }

    Push-Location $PSScriptRoot
    try {
        & (Join-Path $nodeFolder 'npm.cmd') ci --ignore-scripts --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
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
