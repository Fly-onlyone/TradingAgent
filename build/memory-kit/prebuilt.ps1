#requires -Version 7
# Dot-sourced by bundle.ps1 and setup-dev.ps1: puts the pinned, checked native module of
# better-sqlite3 into a node_modules folder.
#
# better-sqlite3 is the only package of the kit with an install script, and that script is never run
# (npm ci --ignore-scripts): it would download the module without a check. Instead the module is
# downloaded here and refused unless its SHA-256 is pinned in better-sqlite3-win-x64.sha256. Each
# line of that file is "<SHA-256>  <asset name>"; the asset name holds the package version and the
# Node module ABI (node-v127 is Node 22). A Node, or a better-sqlite3 version, without a pinned line
# is refused.

function Install-BetterSqlitePrebuilt {
    param(
        [Parameter(Mandatory)][string]$ModulesDirectory,
        [Parameter(Mandatory)][string]$Node,
        [Parameter(Mandatory)][string]$WorkDirectory
    )
    $abi = (& $Node -p 'process.versions.modules').Trim()
    $nodeVersion = (& $Node --version).Trim()
    $lock = Get-Content (Join-Path $PSScriptRoot 'package-lock.json') -Raw | ConvertFrom-Json -AsHashtable
    $version = $lock.packages['node_modules/better-sqlite3'].version
    $asset = "better-sqlite3-v$version-node-v$abi-win32-x64.tar.gz"

    $pins = @{}
    foreach ($line in Get-Content (Join-Path $PSScriptRoot 'better-sqlite3-win-x64.sha256')) {
        if ($line.Trim() -eq '') { continue }
        if ($line.Trim() -notmatch '^([0-9a-f]{64})\s+(\S+\.tar\.gz)$') { throw "better-sqlite3-win-x64.sha256 holds a line that is not '<SHA-256>  <asset name>': '$line'" }
        $pins[$Matches[2]] = $Matches[1]
    }
    if (-not $pins.ContainsKey($asset)) {
        throw "Node $nodeVersion (module ABI $abi) has no pinned better-sqlite3 $version build in better-sqlite3-win-x64.sha256. Use Node 22, or download $asset, check it, and add its SHA-256 to that file."
    }
    $expected = $pins[$asset]

    $download = Join-Path $WorkDirectory $asset
    Invoke-WebRequest -Uri "https://github.com/WiseLibs/better-sqlite3/releases/download/v$version/$asset" -OutFile $download
    $actual = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { throw "The better-sqlite3 download does not match the pinned SHA-256. Expected $expected, got $actual." }
    $unpacked = Join-Path $WorkDirectory 'prebuilt'
    New-Item -ItemType Directory -Force -Path $unpacked | Out-Null
    # Windows' own tar: a tar of Git for Windows earlier in PATH reads "C:" as a remote host.
    & (Join-Path $env:SystemRoot 'System32\tar.exe') -xzf $download -C $unpacked
    if ($LASTEXITCODE -ne 0) { throw 'The better-sqlite3 download could not be unpacked.' }
    $binary = Join-Path $unpacked 'build\Release\better_sqlite3.node'
    if (-not (Test-Path $binary)) { throw 'The better-sqlite3 download holds no build\Release\better_sqlite3.node.' }
    # Where the package's loader (bindings) looks first.
    $release = Join-Path $ModulesDirectory 'better-sqlite3\build\Release'
    New-Item -ItemType Directory -Force -Path $release | Out-Null
    Copy-Item $binary $release -Force
    return $version
}
