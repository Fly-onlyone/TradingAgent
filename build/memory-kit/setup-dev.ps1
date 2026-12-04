#requires -Version 7
<#
.SYNOPSIS
Installs the memory kit in place, for a Debug build of the app and for its tests.

.DESCRIPTION
A Debug build runs build\memory-kit\server.mjs with the "node" on PATH once build\memory-kit\node_modules
exists. This script makes that folder the checked way:
- npm ci --ignore-scripts, from package-lock.json; the install script of better-sqlite3 is not run;
- the native module of better-sqlite3 for the module ABI of the Node on PATH, downloaded and checked
  against better-sqlite3-win-x64.sha256 (prebuilt.ps1). A Node without a pinned hash (today anything
  but Node 22) is refused with a sentence that says so;
- the smoke test (test\smoke.mjs): a better-sqlite3 round trip, then server.mjs against a fake
  embedding server.
Nothing is pruned. Run the tests afterwards with "npm test" in this folder.
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'prebuilt.ps1')

$command = Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $command) { throw 'No "node" on PATH. Install Node 22 or put it on PATH first.' }
$node = $command.Source

Push-Location $PSScriptRoot
try {
    npm ci --ignore-scripts --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
}
finally {
    Pop-Location
}

$work = Join-Path ([IO.Path]::GetTempPath()) "memory-kit-dev-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    $version = Install-BetterSqlitePrebuilt -ModulesDirectory (Join-Path $PSScriptRoot 'node_modules') -Node $node -WorkDirectory $work
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

& $node (Join-Path $PSScriptRoot 'test\smoke.mjs') $PSScriptRoot
if ($LASTEXITCODE -ne 0) { throw 'The smoke test of the memory kit failed.' }
Write-Host "Memory kit installed in $PSScriptRoot with better-sqlite3 $version for Node $(& $node --version)."
