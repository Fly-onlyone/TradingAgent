#requires -Version 7
<#
.SYNOPSIS
Puts the memory kit (server.mjs and Mem0 open source) next to a published build of the app.

.DESCRIPTION
The output folder holds server.mjs, package.json and node_modules. The app runs server.mjs with the
Node runtime the trade kit bundle ships ("atk\node\node.exe"); there is no second Node and no
launcher.

What is bundled is pinned and checked:
- Mem0 and everything it depends on, by package-lock.json; npm checks each package's registry
  signature;
- the native module of better-sqlite3, the only package with an install script. The script is not
  run (--ignore-scripts): it would download the module at install time without a check. prebuilt.ps1
  downloads the prebuilt module instead and refuses it unless its SHA-256 is pinned in
  better-sqlite3-win-x64.sha256 for this package version and this Node's module ABI;
- the Node runtime, by the trade kit's node-version.txt and node-win-x64.sha256 (one pin for both
  kits).

What the kit does not need at run time (C sources, install-time packages, type files, source maps,
Mem0's CommonJS and cloud builds) is removed; licence files stay. A smoke test then runs the bundled
kit with the bundled Node (test\smoke.mjs).

.PARAMETER OutputDirectory
The folder to write, for example "publish\memory-kit". It is replaced when it exists.

.PARAMETER NodeExe
The node.exe that runs the smoke test, normally the trade kit's bundled one
("publish\atk\node\node.exe"). It must report the pinned version. Without it the pinned Node is
downloaded and checked against the trade kit's SHA-256.
#>
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$NodeExe
)
$ErrorActionPreference = 'Stop'

$tradeKit = Join-Path $PSScriptRoot '..\trade-kit'
$nodeVersion = (Get-Content (Join-Path $tradeKit 'node-version.txt')).Trim()
if ($nodeVersion -notmatch '^v\d+\.\d+\.\d+$') { throw "Not a Node version: '$nodeVersion'" }
$nodeHash = (Get-Content (Join-Path $tradeKit 'node-win-x64.sha256')).Trim()
if ($nodeHash -notmatch '^[0-9a-f]{64}$') { throw 'node-win-x64.sha256 does not hold a SHA-256.' }
. (Join-Path $PSScriptRoot 'prebuilt.ps1')

$work = Join-Path ([IO.Path]::GetTempPath()) "memory-kit-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    Copy-Item (Join-Path $PSScriptRoot 'package.json'), (Join-Path $PSScriptRoot 'package-lock.json') $work
    Push-Location $work
    try {
        npm ci --ignore-scripts --omit=dev --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
        npm audit signatures
        if ($LASTEXITCODE -ne 0) { throw 'A package of the memory kit failed its registry signature check.' }
    }
    finally {
        Pop-Location
    }
    $modules = Join-Path $work 'node_modules'
    $entry = Join-Path $modules 'mem0ai\dist\oss\index.mjs'
    if (-not (Test-Path $entry)) { throw "Mem0's entry file is not where it is expected: $entry" }

    # The Node that runs the smoke test: the trade kit's bundled one, or the pinned download.
    if ($NodeExe) {
        $node = (Resolve-Path $NodeExe).Path
    }
    else {
        $archive = "node-$nodeVersion-win-x64.zip"
        $download = Join-Path $work $archive
        Invoke-WebRequest -Uri "https://nodejs.org/dist/$nodeVersion/$archive" -OutFile $download
        $actual = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $nodeHash) { throw "The Node download does not match the pinned SHA-256. Expected $nodeHash, got $actual." }
        Expand-Archive -Path $download -DestinationPath (Join-Path $work 'node') -Force
        $node = Join-Path $work "node\node-$nodeVersion-win-x64\node.exe"
    }
    $reported = & $node --version
    if ($reported -ne $nodeVersion) { throw "The Node for the memory kit reports '$reported', not '$nodeVersion'." }

    # The native module of better-sqlite3, for exactly this package version and this Node.
    $sqliteVersion = Install-BetterSqlitePrebuilt -ModulesDirectory $modules -Node $node -WorkDirectory $work
    $lock = Get-Content (Join-Path $PSScriptRoot 'package-lock.json') -Raw | ConvertFrom-Json -AsHashtable

    # Not needed at run time with this configuration (openai driver, memory vector store, no history).
    $remove = @(
        # type-only packages
        '@cloudflare', '@types',
        # better-sqlite3: C sources and build inputs; the prebuilt module stays in build\Release
        'better-sqlite3\deps', 'better-sqlite3\src', 'better-sqlite3\binding.gyp',
        # install-time only: prebuild-install and what only it uses
        'prebuild-install', 'node-abi', 'semver', 'detect-libc', 'expand-template', 'github-from-package', 'minimist',
        'mkdirp-classic', 'napi-build-utils', 'pump', 'end-of-stream', 'once', 'wrappy', 'rc', 'deep-extend', 'ini',
        'strip-json-comments', 'simple-get', 'simple-concat', 'decompress-response', 'mimic-response', 'tar-fs', 'tar-stream',
        'bl', 'buffer', 'base64-js', 'ieee754', 'chownr', 'fs-constants', 'readable-stream', 'string_decoder', 'safe-buffer',
        'util-deprecate', 'inherits', 'tunnel-agent', '.bin',
        # compromise: Mem0's ESM build cannot require() it and falls back to a regular expression
        'compromise', 'efrt', 'grad-school', 'suffix-thumb',
        # mem0ai: the CommonJS build and the cloud client; server.mjs imports mem0ai/oss as ESM
        'mem0ai\dist\index.js', 'mem0ai\dist\index.mjs', 'mem0ai\dist\oss\index.js'
    )
    foreach ($relative in $remove) {
        $target = Join-Path $modules $relative
        if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    }
    Get-ChildItem $modules -Recurse -File -Include *.map, *.d.ts, *.d.mts, *.d.cts, *.md |
        Where-Object { $_.Name -notmatch '^(LICEN[CS]E|NOTICE|COPYING)' } |
        Remove-Item -Force

    # The app runs "<OutputDirectory>\server.mjs" with the trade kit's "atk\node\node.exe" itself, so
    # there is no launcher. package.json goes along: server.mjs reads the kit's version from it.
    if (Test-Path $OutputDirectory) { Remove-Item -Recurse -Force $OutputDirectory }
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'server.mjs'), (Join-Path $PSScriptRoot 'package.json') $OutputDirectory
    Copy-Item -Recurse $modules $OutputDirectory

    & $node (Join-Path $PSScriptRoot 'test\smoke.mjs') $OutputDirectory
    if ($LASTEXITCODE -ne 0) {
        Remove-Item -Recurse -Force $OutputDirectory -ErrorAction SilentlyContinue
        throw 'The smoke test of the bundled memory kit failed.'
    }

    $files = Get-ChildItem $OutputDirectory -Recurse -File
    $size = ($files | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ("Memory kit bundled in {0}: mem0ai {1}, better-sqlite3 {2}, {3} files, {4:N1} MB." -f $OutputDirectory, $lock.packages['node_modules/mem0ai'].version, $sqliteVersion, $files.Count, $size)
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
